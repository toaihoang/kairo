namespace Kairo.Storage.SqlServer;

/// <summary>
/// The T-SQL of every storage operation, with the schema name filled in once. It uses nothing newer than
/// SQL Server 2014. Commands with more than one statement run inside a transaction opened by the caller.
/// </summary>
/// <remarks>
/// Job states are numbers: 0 = Scheduled, 1 = Enqueued, 2 = Processing, 3 = Succeeded, 4 = DeadLettered,
/// 5 = Cancelled, 6 = Awaiting. continue_when: 0 = Succeeded, 1 = DeadLettered, 2 = Finished.
/// Locking: UPDLOCK + READPAST lets workers skip the rows that others are taking (like SKIP LOCKED).
/// READCOMMITTEDLOCK makes those reads lock even when the database has READ_COMMITTED_SNAPSHOT on (the
/// Azure SQL default): a snapshot read would see a job that another worker has just taken, and run it twice.
/// UPDLOCK + HOLDLOCK on a read makes "check, then write" atomic until the transaction ends.
/// Rows are always found by seeks: candidates through their filtered index (an INDEX hint, since on small
/// tables the optimizer prefers a scan), then changed through the primary key (FORCESEEK). An update that
/// scans the table locks every row it reads, and two such updates deadlock each other.
/// The commands that run for every job (create, acquire, transition) use no table variable or table-valued
/// parameter: each of those is created in tempdb, and at a few hundred jobs per second the latch on tempdb's
/// metadata became the bottleneck. They write history with OUTPUT ... INTO job_history instead.
/// </remarks>
internal sealed class SqlServerCommands
{
    private const string Binary = "collate Latin1_General_100_BIN2";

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

    private const string ServerColumns = "id, name, application_name, queues, worker_count, started_at, heartbeat_at";

    // True when a continuation runs after a parent that ended in @parent_state.
    private const string ContinuationRuns = """
        (continue_when = 2 or (continue_when = 0 and @parent_state = 3) or (continue_when = 1 and @parent_state = 4))
        """;

    public SqlServerCommands(string schema)
    {
        Schema = schema;
        string s = "[" + schema + "]";
        string insertedJobColumns = string.Join(", ", JobColumns.Split(',').Select(column => "inserted." + column.Trim()));

        // The existing job of the idempotency key wins. UPDLOCK + HOLDLOCK locks the key, even when no job has it
        // yet, so two transactions with the same key cannot both insert.
        // TRY/CATCH with THROW stops the batch at the first error (a duplicate id), so the history insert never
        // runs for a job that was not inserted. XACT_ABORT would do the same, but it stays set on pooled connections.
        CreateJob = $"""
            set nocount on;
            if @idempotency_key is not null
            begin
                declare @existing_id nvarchar(64);
                select @existing_id = id from {s}.jobs with (updlock, holdlock) where idempotency_key = @idempotency_key;
                if @existing_id is not null
                begin
                    select @existing_id;
                    return;
                end
            end

            begin try
                insert into {s}.jobs ({JobColumns})
                values (@id, @name, @queue, @payload, @state, @created_at, @due_at, @attempt, @max_attempts,
                        @idempotency_key, @recurring_job_name, null, null, @completed_at, null, null, null,
                        @parent_job_id, @continue_when, @trace_parent, @trace_state, @batch_id, @parent_batch_id);

                insert into {s}.job_history (job_id, at, state, reason)
                values (@id, @created_at, @state, @reason);
            end try
            begin catch
                throw;
            end catch

            select @id;
            """;

        // Locks the parent of a new continuation until the transaction ends. The parent's transition waits for
        // this lock, so it sees the continuation once it is committed.
        LockParentJob = $"select state from {s}.jobs with (updlock, holdlock, rowlock) where id = @id";

        // The same for a continuation of a batch: the update that completes the batch waits for this lock.
        LockParentBatch = $"select {BatchColumns} from {s}.batches with (updlock, holdlock, rowlock) where id = @id";

        // The batch and its jobs, with the jobs' first history entries through OUTPUT ... INTO. TRY/CATCH with
        // THROW stops at the first error (an id that exists), as in CreateJob.
        CreateBatch = $"""
            set nocount on;
            begin try
                insert into {s}.batches ({BatchColumns})
                values (@id, @created_at, @job_count, 0, 0, null);

                insert into {s}.jobs ({JobColumns})
                output inserted.id, inserted.created_at, inserted.state into {s}.job_history (job_id, at, state)
                select id, name, queue, payload, state, created_at, due_at, attempt, max_attempts,
                       null, recurring_job_name, null, null, completed_at, null, null, null,
                       null, continue_when, trace_parent, trace_state, @id, null
                from @jobs;
            end try
            begin catch
                throw;
            end catch
            """;

        GetBatch = $"select {BatchColumns} from {s}.batches where id = @id";

        GetUser = $"select {UserColumns} from {s}.users where normalized_user_name = @normalized_user_name";

        ListUsers = $"select {UserColumns} from {s}.users order by normalized_user_name";

        // UPDLOCK + HOLDLOCK keeps the name locked, even while no account has it, so two creators wait for each other
        // and only the first inserts. Returns 1 when the account was created.
        CreateUser = $"""
            set nocount on;
            if exists (select 1 from {s}.users with (updlock, holdlock) where normalized_user_name = @normalized_user_name)
            begin
                select 0;
                return;
            end

            insert into {s}.users ({UserColumns})
            values (@normalized_user_name, @user_name, @password_hash, @role, @is_disabled, @failed_sign_in_count,
                    @locked_until, @security_stamp, @created_at, @last_sign_in_at);
            select 1;
            """;

        SaveUser = $"""
            set nocount on;
            update {s}.users
            set user_name = @user_name, password_hash = @password_hash, role = @role, is_disabled = @is_disabled,
                failed_sign_in_count = @failed_sign_in_count, locked_until = @locked_until, security_stamp = @security_stamp,
                created_at = @created_at, last_sign_in_at = @last_sign_in_at
            where normalized_user_name = @normalized_user_name;
            select @@rowcount;
            """;

        DeleteUser = $"""
            set nocount on;
            delete from {s}.users where normalized_user_name = @normalized_user_name;
            select @@rowcount;
            """;

        ListBatches = $"""
            select {BatchColumns}
            from {s}.batches
            order by created_at desc, id desc
            offset @offset rows fetch next @limit rows only
            """;

        // READPAST: two cleaners at once delete different batches instead of waiting for each other.
        DeleteFinishedBatches = $"""
            set nocount on;
            declare @expired table (id nvarchar(64) {Binary} not null primary key);

            insert into @expired (id)
            select top (@max_count) id
            from {s}.batches with (updlock, readpast, rowlock, readcommittedlock)
            where completed_at is not null and completed_at < @completed_before
            order by completed_at, id;

            delete batch
            from {s}.batches as batch with (forceseek)
            inner join @expired as expired on expired.id = batch.id;

            select @@rowcount;
            """;

        // Counts a finished job of a batch (BatchRules.RecordFinishedJob). The row lock makes jobs that finish at
        // once count one after the other; the right-hand sides read the counts before this update, so the job that
        // brings the total to job_count completes the batch. A completed batch is not changed and returns no row.
        CountFinishedBatchJob = $"""
            set nocount on;
            update {s}.batches with (rowlock)
            set succeeded_count = succeeded_count + @succeeded,
                failed_count = failed_count + @failed,
                completed_at = case when succeeded_count + failed_count + 1 >= job_count then @now else null end
            output inserted.id, inserted.created_at, inserted.job_count, inserted.succeeded_count,
                   inserted.failed_count, inserted.completed_at
            where id = @id and completed_at is null;
            """;

        // Enqueues or cancels the awaiting continuations of a batch that completed as @parent_state
        // (BatchRules.GetOutcome), and returns them, so the cancelled ones can resolve their own continuations.
        // It runs once per batch, so the table variables cost little.
        ResolveBatchContinuations = $"""
            set nocount on;
            declare @children table (id nvarchar(64) {Binary} not null primary key);
            declare @resolved table (id nvarchar(64) {Binary} not null, state smallint not null);

            insert into @children (id)
            select id
            from {s}.jobs with (index(ix_jobs_awaiting_batch), updlock, rowlock)
            where parent_batch_id = @batch_id and state = 6;

            update job
            set state = case when {ContinuationRuns} then 1 else 5 end,
                due_at = case when {ContinuationRuns} then @now else job.due_at end,
                completed_at = case when {ContinuationRuns} then null else @now end
            output inserted.id, inserted.state into @resolved (id, state)
            from {s}.jobs as job with (forceseek)
            inner join @children as child on child.id = job.id;

            insert into {s}.job_history (job_id, at, state, reason)
            select id, @now, state, case when state = 1 then @released_reason else @cancelled_reason end
            from @resolved;

            select id, state from @resolved;
            """;

        // Takes the expired leases first, then the due jobs, each through its filtered index, in one statement.
        // UPDLOCK + READPAST in the inner reads skip the rows that other workers are taking. The history goes to
        // job_history with OUTPUT ... INTO, and the taken jobs come back with the second OUTPUT.
        AcquireFromQueue = Acquire(s, "queue = @queue", insertedJobColumns);
        AcquireFromQueues = Acquire(s, "queue in (select value from @queues)", insertedJobColumns);

        RenewLeases = $"""
            set nocount on;
            update job
            set lease_expires_at = @lease_expires_at
            output inserted.id
            from {s}.jobs as job with (forceseek)
            inner join @ids as renewed on renewed.value = job.id
            where job.state = 2 and job.lease_owner = @owner;
            """;

        // Only the current lease owner may move a processing job; otherwise the queue comes back as null.
        // An error replaces the stored one; no error keeps it. The second column says whether the job has awaiting
        // continuations: it is read in a statement after the update, which waited for the lock of any continuation
        // being created, so it sees that continuation. The third is the job's batch.
        TransitionJob = $"""
            set nocount on;
            declare @queue nvarchar(100);
            declare @batch_id nvarchar(64);

            update {s}.jobs
            set @queue = queue,
                @batch_id = batch_id,
                state = @new_state,
                due_at = coalesce(@due_at, due_at),
                attempt = case when @undo_attempt = 1 then attempt - 1 else attempt end,
                lease_owner = null,
                lease_expires_at = null,
                completed_at = @completed_at,
                last_error_type = case when @has_error = 1 then @error_type else last_error_type end,
                last_error_message = case when @has_error = 1 then @error_message else last_error_message end,
                last_error_details = case when @has_error = 1 then @error_details else last_error_details end
            output inserted.id, @now, @new_state, @owner, @reason, @error_type, @error_message, @error_details
              into {s}.job_history (job_id, at, state, owner, reason, error_type, error_message, error_details)
            where id = @id and state = 2 and lease_owner = @owner;

            select @queue,
                   case when @queue is not null and exists (
                       select 1 from {s}.jobs with (index(ix_jobs_awaiting)) where parent_job_id = @id and state = 6)
                   then 1 else 0 end,
                   @batch_id;
            """;

        // Enqueues or cancels the awaiting continuations of parents that ended in @parent_state, and returns
        // them, so the cancelled ones can resolve their own continuations.
        ResolveContinuations = $"""
            set nocount on;
            declare @children table (id nvarchar(64) {Binary} not null primary key);
            declare @resolved table (
                id nvarchar(64) {Binary} not null,
                state smallint not null,
                parent_job_id nvarchar(64) {Binary} not null);

            insert into @children (id)
            select id
            from {s}.jobs with (index(ix_jobs_awaiting), updlock, rowlock)
            where parent_job_id in (select value from @parent_ids) and state = 6;

            update job
            set state = case when {ContinuationRuns} then 1 else 5 end,
                due_at = case when {ContinuationRuns} then @now else job.due_at end,
                completed_at = case when {ContinuationRuns} then null else @now end
            output inserted.id, inserted.state, inserted.parent_job_id into @resolved (id, state, parent_job_id)
            from {s}.jobs as job with (forceseek)
            inner join @children as child on child.id = job.id;

            insert into {s}.job_history (job_id, at, state, reason)
            select id, @now, state,
                   case when state = 1 then N'Parent job ' + parent_job_id + N' ' + @outcome + N'.'
                        else N'Cancelled: parent job ' + parent_job_id + N' ' + @outcome + N'.' end
            from @resolved;

            select id, state from @resolved;
            """;

        GetJob = $"select {JobColumns} from {s}.jobs where id = @id";

        GetHistory = $"""
            select at, state, owner, reason, error_type, error_message, error_details
            from {s}.job_history
            where job_id = @job_id
            order by id
            """;

        GetRecurringJob = $"select {RecurringJobColumns} from {s}.recurring_jobs where name = @name";

        GetRecurringJobs = $"select {RecurringJobColumns} from {s}.recurring_jobs order by name";

        // Update, or insert when missing: UPDLOCK + SERIALIZABLE keeps a second writer out in between.
        SaveRecurringJob = $"""
            set nocount on;
            update {s}.recurring_jobs with (updlock, serializable)
            set job_name = @job_name, cron = @cron, time_zone_id = @time_zone_id, queue = @queue, payload = @payload,
                misfire = @misfire, prevent_overlap = @prevent_overlap, is_paused = @is_paused,
                next_run_at = @next_run_at, last_job_id = @last_job_id, updated_at = @updated_at
            where name = @name;

            if @@rowcount = 0
                insert into {s}.recurring_jobs ({RecurringJobColumns})
                values (@name, @job_name, @cron, @time_zone_id, @queue, @payload, @misfire, @prevent_overlap,
                        @is_paused, @next_run_at, @last_job_id, @updated_at);
            """;

        // Locks the recurring job row until the transaction ends, so two schedulers advance it one after the other.
        LockRecurringJob = $"select next_run_at from {s}.recurring_jobs with (updlock, holdlock, rowlock) where name = @name";

        // A tick without new jobs (all skipped) keeps the previous last_job_id.
        AdvanceRecurringJob = $"""
            update {s}.recurring_jobs
            set next_run_at = @next_run_at,
                last_job_id = coalesce(@last_job_id, last_job_id),
                updated_at = @updated_at
            where name = @name
            """;

        // Extends the caller's own lock or takes over an expired one; inserts a missing one. UPDLOCK + SERIALIZABLE
        // makes concurrent callers wait for each other, so exactly one of them gets the lock.
        TryAcquireLock = $"""
            set nocount on;
            declare @acquired bit = 0;

            update {s}.locks with (updlock, serializable)
            set owner = @owner, expires_at = @expires_at
            where name = @name and (owner = @owner or expires_at <= @now);

            if @@rowcount > 0
                set @acquired = 1;
            else if not exists (select 1 from {s}.locks with (updlock, serializable) where name = @name)
            begin
                insert into {s}.locks (name, owner, expires_at) values (@name, @owner, @expires_at);
                set @acquired = 1;
            end

            select @acquired;
            """;

        ReleaseLock = $"delete from {s}.locks where name = @name and owner = @owner";

        GetLockOwner = $"select owner from {s}.locks where name = @name and expires_at > @now";

        Heartbeat = $"""
            set nocount on;
            update {s}.servers with (updlock, serializable)
            set name = @name, application_name = @application_name, queues = @queues, worker_count = @worker_count,
                started_at = @started_at, heartbeat_at = @heartbeat_at
            where id = @id;

            if @@rowcount = 0
                insert into {s}.servers ({ServerColumns})
                values (@id, @name, @application_name, @queues, @worker_count, @started_at, @heartbeat_at);
            """;

        GetServers = $"select {ServerColumns} from {s}.servers order by id";

        RemoveServer = $"delete from {s}.servers where id = @id";

        // Removes the dead servers and ends the unexpired leases of their jobs together, so a server is
        // never removed while its jobs stay locked. Returns the removed ids, then the released job count.
        RemoveDeadServers = $"""
            set nocount on;
            declare @dead table (id nvarchar(300) {Binary} not null primary key);
            declare @orphans table (id nvarchar(64) {Binary} not null primary key);
            declare @released table (id nvarchar(64) {Binary} not null);

            delete from {s}.servers
            output deleted.id into @dead (id)
            where heartbeat_at < @heartbeat_before;

            insert into @orphans (id)
            select id
            from {s}.jobs with (index(ix_jobs_lease_owner), updlock, rowlock)
            where state = 2 and lease_owner in (select id from @dead);

            update job
            set lease_expires_at = @now
            output inserted.id into @released (id)
            from {s}.jobs as job with (forceseek)
            inner join @orphans as orphan on orphan.id = job.id
            where job.state = 2 and job.lease_expires_at > @now;

            select id from @dead order by id;
            select count(*) from @released;
            """;

        CountJobs = $"select queue, state, count_big(*) from {s}.jobs group by queue, state order by queue, state";

        // OPTION (RECOMPILE): each mix of filters gets its own plan, instead of the first one's plan for all.
        ListJobs = $"""
            select {JobColumns}
            from {s}.jobs
            where (@state is null or state = @state)
              and (@queue is null or queue = @queue)
              and (@parent_job_id is null or parent_job_id = @parent_job_id)
              and (@batch_id is null or batch_id = @batch_id)
            order by created_at desc, id desc
            offset @offset rows fetch next @limit rows only
            option (recompile)
            """;

        // READPAST: two cleaners at once delete different jobs instead of waiting for each other.
        // job_history rows go with their job (on delete cascade).
        DeleteFinishedJobs = $"""
            set nocount on;
            declare @expired table (id nvarchar(64) {Binary} not null primary key);

            -- "state in (3, 4, 5)" lets the optimizer use the filtered index for any @state.
            insert into @expired (id)
            select top (@max_count) id
            from {s}.jobs with (index(ix_jobs_finished), updlock, readpast, rowlock, readcommittedlock)
            where state = @state and state in (3, 4, 5) and completed_at < @completed_before
            order by completed_at, id;

            -- The history has no foreign key to cascade over (see the migration 0002).
            delete history
            from {s}.job_history as history
            inner join @expired as expired on expired.id = history.job_id;

            delete job
            from {s}.jobs as job with (forceseek)
            inner join @expired as expired on expired.id = job.id;

            select @@rowcount;
            """;

        // Only dead-lettered (4) and cancelled (5) jobs; any other state changes nothing and returns 0. A job of a
        // batch that has not completed is uncounted, so the batch waits for its new run (BatchRules.RecordRequeuedJob).
        RequeueJob = $"""
            set nocount on;
            declare @batch_id nvarchar(64);

            update {s}.jobs
            set @batch_id = batch_id, state = 1, due_at = @now, attempt = 0, completed_at = null
            where id = @id and state in (4, 5);

            if @@rowcount = 0
            begin
                select 0;
                return;
            end

            insert into {s}.job_history (job_id, at, state, reason) values (@id, @now, 1, @reason);

            if @batch_id is not null
                update {s}.batches
                set failed_count = failed_count - 1
                where id = @batch_id and completed_at is null;

            select 1;
            """;

        SetRecurringPaused = $"""
            set nocount on;
            update {s}.recurring_jobs set is_paused = @is_paused, updated_at = @updated_at where name = @name;
            select @@rowcount;
            """;
    }

    public string Schema { get; }

    public string CreateJob { get; }

    public string LockParentJob { get; }

    public string LockParentBatch { get; }

    public string CreateBatch { get; }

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

    /// <summary>Acquire for one queue (@queue), the common case: no table-valued parameter.</summary>
    public string AcquireFromQueue { get; }

    /// <summary>Acquire for several queues (@queues, a table-valued parameter).</summary>
    public string AcquireFromQueues { get; }

    public string RenewLeases { get; }

    public string TransitionJob { get; }

    public string ResolveContinuations { get; }

    public string GetJob { get; }

    public string GetHistory { get; }

    public string GetRecurringJob { get; }

    public string GetRecurringJobs { get; }

    public string SaveRecurringJob { get; }

    public string LockRecurringJob { get; }

    public string AdvanceRecurringJob { get; }

    public string TryAcquireLock { get; }

    public string ReleaseLock { get; }

    public string GetLockOwner { get; }

    public string Heartbeat { get; }

    public string GetServers { get; }

    public string RemoveServer { get; }

    public string RemoveDeadServers { get; }

    private static string Acquire(string s, string queueFilter, string insertedJobColumns)
    {
        return $"""
            set nocount on;
            update job
            set state = 2,
                attempt = job.attempt + 1,
                lease_owner = @owner,
                lease_expires_at = @lease_expires_at
            output inserted.id, @now, 2, @owner,
                   case when deleted.state = 2 then N'The previous lease expired.' else null end
              into {s}.job_history (job_id, at, state, owner, reason)
            output {insertedJobColumns}
            from {s}.jobs as job with (forceseek)
            inner join (
                select top (@max_count) candidate.id
                from (
                    select expired.id, 0 as priority, expired.due_at
                    from (
                        select top (@max_count) id, due_at
                        from {s}.jobs with (index(ix_jobs_processing), updlock, readpast, rowlock, readcommittedlock)
                        where state = 2 and lease_expires_at <= @now and {queueFilter}
                        order by lease_expires_at, id
                    ) as expired
                    union all
                    select due.id, 1 as priority, due.due_at
                    from (
                        select top (@max_count) id, due_at
                        from {s}.jobs with (index(ix_jobs_waiting), updlock, readpast, rowlock, readcommittedlock)
                        where {queueFilter} and state in (0, 1) and due_at <= @now
                        order by due_at, id
                    ) as due
                ) as candidate
                order by candidate.priority, candidate.due_at, candidate.id
            ) as picked on picked.id = job.id;
            """;
    }

    public string CountJobs { get; }

    public string ListJobs { get; }

    public string DeleteFinishedJobs { get; }

    public string RequeueJob { get; }

    public string SetRecurringPaused { get; }
}
