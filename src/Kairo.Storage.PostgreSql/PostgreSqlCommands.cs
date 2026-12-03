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
        trace_parent, trace_state, batch_id, parent_batch_id
        """;

    private const string UserColumns = """
        normalized_user_name, user_name, password_hash, role, is_disabled, failed_sign_in_count,
        locked_until, security_stamp, created_at, last_sign_in_at
        """;

    private const string BatchColumns = "id, created_at, job_count, succeeded_count, failed_count, completed_at";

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

        // Only dead-lettered (4) and cancelled (5) jobs; any other state returns no row. A job of a batch
        // that has not completed is uncounted, so the batch waits for its new run (BatchRules.RecordRequeuedJob).
        RequeueJob = $"""
            with requeued as (
                update {schema}.jobs
                set state = 1,
                    due_at = @now,
                    attempt = 0,
                    completed_at = null
                where id = @id and state in (4, 5)
                returning id, queue, batch_id
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, reason)
                select id, @now, 1, @reason from requeued
            ),
            uncounted as (
                update {schema}.batches
                set failed_count = failed_count - 1
                where id = (select batch_id from requeued) and completed_at is null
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
              and (@batch_id is null or batch_id = @batch_id)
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
                        @parent_job_id, @continue_when, @trace_parent, @trace_state, @batch_id, @parent_batch_id)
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

        // The same for a continuation of a batch. A shared lock: continuations created at once do not wait
        // for each other, but the update that completes the batch waits for them.
        LockParentBatch = $"select {BatchColumns} from {schema}.batches where id = @id for share";

        CreateBatch = $"""
            insert into {schema}.batches ({BatchColumns})
            values (@id, @created_at, @job_count, 0, 0, null)
            """;

        // Inserts every job of a new batch, with its first history entry, in one statement: one array per
        // column, read row by row with unnest. Returns the queues of the jobs that are due now.
        CreateBatchJobs = $"""
            with inserted as (
                insert into {schema}.jobs ({JobColumns})
                select job.id, job.name, job.queue, job.payload, job.state, job.created_at, job.due_at, job.attempt,
                       job.max_attempts, null, job.recurring_job_name, null, null, job.completed_at, null, null, null,
                       null, job.continue_when, job.trace_parent, job.trace_state, @batch_id, null
                from unnest(@ids, @names, @queues, @payloads, @states, @created_ats, @due_ats, @attempts,
                            @max_attempts, @recurring_job_names, @completed_ats, @continue_whens, @trace_parents, @trace_states)
                     as job(id, name, queue, payload, state, created_at, due_at, attempt,
                            max_attempts, recurring_job_name, completed_at, continue_when, trace_parent, trace_state)
                returning id, state, created_at, queue
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state)
                select id, created_at, state from inserted
            )
            select distinct queue from inserted where state = 1
            """;

        GetBatch = $"select {BatchColumns} from {schema}.batches where id = @id";

        GetUser = $"select {UserColumns} from {schema}.users where normalized_user_name = @normalized_user_name";

        // collate "C": ordinal order, as in every storage.
        ListUsers = $"select {UserColumns} from {schema}.users order by normalized_user_name collate \"C\"";

        // An account whose name exists is skipped, and no row comes back.
        CreateUser = $"""
            insert into {schema}.users ({UserColumns})
            values (@normalized_user_name, @user_name, @password_hash, @role, @is_disabled, @failed_sign_in_count,
                    @locked_until, @security_stamp, @created_at, @last_sign_in_at)
            on conflict (normalized_user_name) do nothing
            returning normalized_user_name
            """;

        SaveUser = $"""
            update {schema}.users
            set user_name = @user_name,
                password_hash = @password_hash,
                role = @role,
                is_disabled = @is_disabled,
                failed_sign_in_count = @failed_sign_in_count,
                locked_until = @locked_until,
                security_stamp = @security_stamp,
                created_at = @created_at,
                last_sign_in_at = @last_sign_in_at
            where normalized_user_name = @normalized_user_name
            """;

        DeleteUser = $"delete from {schema}.users where normalized_user_name = @normalized_user_name";

        ListBatches = $"""
            select {BatchColumns}
            from {schema}.batches
            order by created_at desc, id desc
            offset @offset
            limit @limit
            """;

        // SKIP LOCKED, as for jobs: two cleaners at once delete different batches.
        DeleteFinishedBatches = $"""
            with expired as (
                select id
                from {schema}.batches
                where completed_at < @completed_before
                order by completed_at, id
                limit @max_count
                for update skip locked
            )
            delete from {schema}.batches as batch
            using expired
            where batch.id = expired.id
            """;

        // Counts a finished job of a batch (BatchRules.RecordFinishedJob). The row lock makes jobs that finish
        // at once count one after the other; the right-hand sides read the counts before this update, so the
        // job that brings the total to job_count completes the batch. A completed batch is not changed and
        // returns no row.
        CountFinishedBatchJob = $"""
            update {schema}.batches
            set succeeded_count = succeeded_count + @succeeded,
                failed_count = failed_count + @failed,
                completed_at = case when succeeded_count + failed_count + 1 >= job_count then @now else null end
            where id = @id and completed_at is null
            returning {BatchColumns}
            """;

        // Enqueues or cancels the awaiting continuations of a batch that completed as @parent_state
        // (BatchRules.GetOutcome). Returns the changed jobs, so cancelled ones can resolve their own continuations.
        ResolveBatchContinuations = $"""
            with resolved as (
                update {schema}.jobs as job
                set state = case when {ContinuationRuns} then 1 else 5 end,
                    due_at = case when {ContinuationRuns} then @now else job.due_at end,
                    completed_at = case when {ContinuationRuns} then null else @now end
                where job.parent_batch_id = @batch_id and job.state = 6
                returning job.id, job.state, job.queue
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, reason)
                select id, @now, state,
                       case when state = 1 then @released_reason else @cancelled_reason end
                from resolved
            )
            select id, state, queue from resolved
            """;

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
                returning id, queue, batch_id
            ),
            history as (
                insert into {schema}.job_history (job_id, at, state, owner, reason, error_type, error_message, error_details)
                select id, @now, @new_state, @owner, @reason, @error_type, @error_message, @error_details
                from updated
            )
            select queue, batch_id from updated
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

    public string LockParentBatch { get; }

    public string CreateBatch { get; }

    public string CreateBatchJobs { get; }

    public string GetBatch { get; }

    public string GetUser { get; }

    public string ListUsers { get; }

    public string CreateUser { get; }

    public string SaveUser { get; }

    public string DeleteUser { get; }

    public string ListBatches { get; }

    public string DeleteFinishedBatches { get; }

    public string CountFinishedBatchJob { get; }

    public string ResolveBatchContinuations { get; }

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
