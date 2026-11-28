namespace Kairo.Storage.PostgreSql;

/// <summary>
/// The SQL text of every storage operation, with the schema name filled in once.
/// Job states are numbers: 0 = Scheduled, 1 = Enqueued, 2 = Processing, 3 = Succeeded,
/// 4 = DeadLettered, 5 = Cancelled, 6 = Awaiting. continue_when: 0 = Succeeded, 1 = DeadLettered, 2 = Finished.
/// </summary>
internal sealed class PostgreSqlCommands
{
    private const string JobColumns = """
        id, name, queue, payload, state, created_at, due_at, attempt, max_attempts,
        idempotency_key, recurring_job_name, lease_owner, lease_expires_at, completed_at,
        last_error_type, last_error_message, last_error_details, parent_job_id, continue_when,
        trace_parent, trace_state
        """;

    private const string RecurringJobColumns = """
        name, job_name, cron, time_zone_id, queue, payload, misfire, prevent_overlap,
        is_paused, next_run_at, last_job_id, updated_at
        """;

    // True when a continuation runs after a parent that ended in @parent_state.
    private const string ContinuationRuns = """
        (job.continue_when = 2
         or (job.continue_when = 0 and @parent_state = 3)
         or (job.continue_when = 1 and @parent_state = 4))
        """;

    private const string ServerColumns = "id, name, application_name, queues, worker_count, started_at, heartbeat_at";

    public PostgreSqlCommands(string schema)
    {
        Schema = schema;

        GetLockOwner = $"select owner from {schema}.locks where name = @name and expires_at > @now";

        // SKIP LOCKED: two cleaners at once delete different jobs instead of waiting for each other.
        // job_history rows go with their job (on delete cascade).
        DeleteFinishedJobs = $"""
            with expired as (
                select id
                from {schema}.jobs
                where state = @state and completed_at < @completed_before
                order by completed_at, id
                limit @max_count
                for update skip locked
            )
            delete from {schema}.jobs as job
            using expired
            where job.id = expired.id
            """;

        // Only dead-lettered (4) and cancelled (5) jobs; any other state returns no row.
        RequeueJob = $"""
            with requeued as (
                update {schema}.jobs
                set state = 1,
                    due_at = @now,
                    attempt = 0,
                    completed_at = null
                where id = @id and state in (4, 5)
                returning id, queue
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, reason)
                select id, @now, 1, @reason from requeued
            )
            select queue from requeued
            """;

        SetRecurringPaused = $"update {schema}.recurring_jobs set is_paused = @is_paused, updated_at = @updated_at where name = @name";

        CountJobs = $"select queue, state, count(*) from {schema}.jobs group by queue, state order by queue, state";

        // A null filter matches every job; the parameters are typed, so "is null" works for them.
        ListJobs = $"""
            select {JobColumns}
            from {schema}.jobs
            where (@state is null or state = @state)
              and (@queue is null or queue = @queue)
              and (@parent_job_id is null or parent_job_id = @parent_job_id)
            order by created_at desc, id desc
            offset @offset
            limit @limit
            """;
        NotificationChannel = "kairo_" + schema;

        // Inserts the job and its first history entry in one statement.
        // A job whose idempotency key exists is skipped, and no row comes back.
        CreateJob = $"""
            with inserted as (
                insert into {schema}.jobs ({JobColumns})
                values (@id, @name, @queue, @payload, @state, @created_at, @due_at, @attempt, @max_attempts,
                        @idempotency_key, @recurring_job_name, null, null, @completed_at, null, null, null,
                        @parent_job_id, @continue_when, @trace_parent, @trace_state)
                on conflict (idempotency_key) where idempotency_key is not null do nothing
                returning id, state, created_at
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, reason)
                select id, created_at, state, @reason from inserted
            )
            select id from inserted
            """;

        // Locks the parent of a new continuation until the transaction ends. The parent's
        // transition waits for this lock, so it sees the continuation once it is committed.
        LockParentJob = $"select state from {schema}.jobs where id = @id for update";

        // Enqueues or cancels the awaiting continuations of parents that ended in @parent_state.
        // Returns the changed jobs, so cancelled ones can resolve their own continuations.
        ResolveContinuations = $"""
            with resolved as (
                update {schema}.jobs as job
                set state = case when {ContinuationRuns} then 1 else 5 end,
                    due_at = case when {ContinuationRuns} then @now else job.due_at end,
                    completed_at = case when {ContinuationRuns} then null else @now end
                where job.parent_job_id = any(@parent_ids) and job.state = 6
                returning job.id, job.state, job.queue, job.parent_job_id
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, reason)
                select id, @now, state,
                       case when state = 1 then 'Parent job ' || parent_job_id || ' ' || @outcome || '.'
                            else 'Cancelled: parent job ' || parent_job_id || ' ' || @outcome || '.' end
                from resolved
            )
            select id, state, queue from resolved
            """;

        FindJobIdByIdempotencyKey = $"select id from {schema}.jobs where idempotency_key = @idempotency_key";

        // Locks the due jobs with SKIP LOCKED: rows locked by another worker are skipped, not waited for,
        // so workers never take the same job. Then gives them a lease and writes their history.
        AcquireJobs = $"""
            with picked as (
                select id, state as previous_state
                from {schema}.jobs
                where queue = any(@queues)
                  and (
                        (state in (0, 1) and due_at <= @now)
                     or (state = 2 and lease_expires_at <= @now)
                  )
                order by due_at, id
                limit @max_count
                for update skip locked
            ),
            taken as (
                update {schema}.jobs as job
                set state = 2,
                    attempt = job.attempt + 1,
                    lease_owner = @owner,
                    lease_expires_at = @lease_expires_at
                from picked
                where job.id = picked.id
                returning job.*, picked.previous_state
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, owner, reason)
                select id, @now, 2, @owner,
                       case when previous_state = 2 then 'The previous lease expired.' else null end
                from taken
            )
            select {JobColumns} from taken
            order by due_at, id
            """;

        RenewLeases = $"""
            update {schema}.jobs
            set lease_expires_at = @lease_expires_at
            where id = any(@ids) and state = 2 and lease_owner = @owner
            returning id
            """;

        // Only the current lease owner may move a processing job; otherwise no row comes back.
        // An error replaces the stored one; no error keeps it.
        TransitionJob = $"""
            with updated as (
                update {schema}.jobs
                set state = @new_state,
                    due_at = coalesce(@due_at, due_at),
                    attempt = case when @undo_attempt then attempt - 1 else attempt end,
                    lease_owner = null,
                    lease_expires_at = null,
                    completed_at = @completed_at,
                    last_error_type = case when @has_error then @error_type else last_error_type end,
                    last_error_message = case when @has_error then @error_message else last_error_message end,
                    last_error_details = case when @has_error then @error_details else last_error_details end
                where id = @id and state = 2 and lease_owner = @owner
                returning id, queue
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, owner, reason, error_type, error_message, error_details)
                select id, @now, @new_state, @owner, @reason, @error_type, @error_message, @error_details
                from updated
            )
            select queue from updated
            """;

        GetJob = $"select {JobColumns} from {schema}.jobs where id = @id";

        GetHistory = $"""
            select at, state, owner, reason, error_type, error_message, error_details
            from {schema}.job_history
            where job_id = @job_id
            order by id
            """;

        GetRecurringJob = $"select {RecurringJobColumns} from {schema}.recurring_jobs where name = @name";

        GetRecurringJobs = $"select {RecurringJobColumns} from {schema}.recurring_jobs order by name";

        SaveRecurringJob = $"""
            insert into {schema}.recurring_jobs ({RecurringJobColumns})
            values (@name, @job_name, @cron, @time_zone_id, @queue, @payload, @misfire, @prevent_overlap,
                    @is_paused, @next_run_at, @last_job_id, @updated_at)
            on conflict (name) do update
            set job_name = excluded.job_name,
                cron = excluded.cron,
                time_zone_id = excluded.time_zone_id,
                queue = excluded.queue,
                payload = excluded.payload,
                misfire = excluded.misfire,
                prevent_overlap = excluded.prevent_overlap,
                is_paused = excluded.is_paused,
                next_run_at = excluded.next_run_at,
                last_job_id = excluded.last_job_id,
                updated_at = excluded.updated_at
            """;

        // Locks the recurring job row until the transaction ends, so two schedulers advance it one after the other.
        LockRecurringJob = $"select next_run_at from {schema}.recurring_jobs where name = @name for update";

        // A tick without new jobs (all skipped) keeps the previous last_job_id.
        AdvanceRecurringJob = $"""
            update {schema}.recurring_jobs
            set next_run_at = @next_run_at,
                last_job_id = coalesce(@last_job_id, last_job_id),
                updated_at = @updated_at
            where name = @name
            """;

        // Delivered to listeners when the transaction commits, never for a rolled-back job.
        Notify = "select pg_notify(@channel, @queue)";

        // One atomic statement: inserts a free lock, or takes it over when it is the caller's own or expired.
        // A row comes back only when the caller holds the lock afterwards.
        TryAcquireLock = $"""
            insert into {schema}.locks as held (name, owner, expires_at)
            values (@name, @owner, @expires_at)
            on conflict (name) do update
            set owner = excluded.owner,
                expires_at = excluded.expires_at
            where held.owner = excluded.owner or held.expires_at <= @now
            returning name
            """;

        ReleaseLock = $"delete from {schema}.locks where name = @name and owner = @owner";

        Heartbeat = $"""
            insert into {schema}.servers ({ServerColumns})
            values (@id, @name, @application_name, @queues, @worker_count, @started_at, @heartbeat_at)
            on conflict (id) do update
            set name = excluded.name,
                application_name = excluded.application_name,
                queues = excluded.queues,
                worker_count = excluded.worker_count,
                started_at = excluded.started_at,
                heartbeat_at = excluded.heartbeat_at
            """;

        GetServers = $"select {ServerColumns} from {schema}.servers order by id";

        RemoveServer = $"delete from {schema}.servers where id = @id";

        // Removes the dead servers and ends the unexpired leases of their jobs in one statement,
        // so a server is never removed while its jobs stay locked. Returns the removed ids and,
        // for the wake-up notifications, the queues of the released jobs.
        RemoveDeadServers = $"""
            with dead as (
                delete from {schema}.servers
                where heartbeat_at < @heartbeat_before
                returning id
            ),
            released as (
                update {schema}.jobs as job
                set lease_expires_at = @now
                from dead
                where job.state = 2
                  and job.lease_owner = dead.id
                  and job.lease_expires_at > @now
                returning job.queue
            )
            select
                coalesce((select array_agg(id order by id) from dead), array[]::varchar[]),
                (select count(*) from released)::integer,
                coalesce((select array_agg(distinct queue) from released), array[]::varchar[])
            """;
    }

    public string Schema { get; }

    public string NotificationChannel { get; }

    public string CreateJob { get; }

    public string FindJobIdByIdempotencyKey { get; }

    public string LockParentJob { get; }

    public string ResolveContinuations { get; }

    public string AcquireJobs { get; }

    public string RenewLeases { get; }

    public string TransitionJob { get; }

    public string GetJob { get; }

    public string GetHistory { get; }

    public string GetRecurringJob { get; }

    public string GetRecurringJobs { get; }

    public string SaveRecurringJob { get; }

    public string LockRecurringJob { get; }

    public string AdvanceRecurringJob { get; }

    public string Notify { get; }

    public string TryAcquireLock { get; }

    public string ReleaseLock { get; }

    public string Heartbeat { get; }

    public string GetServers { get; }

    public string RemoveServer { get; }

    public string RemoveDeadServers { get; }

    public string GetLockOwner { get; }

    public string CountJobs { get; }

    public string ListJobs { get; }

    public string DeleteFinishedJobs { get; }

    public string RequeueJob { get; }

    public string SetRecurringPaused { get; }
}
