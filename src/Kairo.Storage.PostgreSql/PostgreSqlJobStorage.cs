using Npgsql;

namespace Kairo.Storage.PostgreSql;

/// <summary>
/// Stores jobs in PostgreSQL. Safe to share between many servers: jobs are fetched with
/// FOR UPDATE SKIP LOCKED, every write is one atomic statement or transaction, and
/// LISTEN/NOTIFY wakes the workers of other servers when a job is enqueued.
/// </summary>
/// <remarks>
/// Times are stored as timestamptz, which keeps microseconds; .NET's 100-nanosecond ticks are truncated.
/// </remarks>
public sealed class PostgreSqlJobStorage : IJobStorage, IUserStorage, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly PostgreSqlStorageOptions _options;
    private readonly PostgreSqlCommands _commands;
    private readonly SemaphoreSlim _migrationLock = new SemaphoreSlim(1, 1);
    private volatile bool _schemaReady;
    private bool _disposed;

    /// <summary>Creates the storage. It connects only when first used, and then creates or checks its tables.</summary>
    public PostgreSqlJobStorage(PostgreSqlStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _commands = new PostgreSqlCommands(options.Schema);

        if (options.DataSource is not null)
        {
            _dataSource = options.DataSource;
            _ownsDataSource = false;
        }
        else
        {
            _dataSource = NpgsqlDataSource.Create(options.ConnectionString!);
            _ownsDataSource = true;
        }
    }

    internal NpgsqlDataSource DataSource => _dataSource;

    internal string NotificationChannel => _commands.NotificationChannel;

    /// <inheritdoc/>
    public async Task<string> CreateAsync(JobRecord job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ValidateNewJob(job);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        // Inside KairoPostgreSql.EnlistTransaction, the job is written with the app's transaction.
        NpgsqlTransaction? enlisted = KairoPostgreSql.CurrentTransaction;
        if (enlisted is not null)
        {
            NpgsqlConnection connection = GetConnection(enlisted);
            if (job.State == JobState.Awaiting)
            {
                return await CreateContinuationAsync(connection, enlisted, job, cancellationToken).ConfigureAwait(false);
            }

            return await CreateJobAsync(connection, enlisted, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        await using NpgsqlConnection ownConnection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (job.State != JobState.Awaiting)
        {
            return await CreateJobAsync(ownConnection, transaction: null, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        await using NpgsqlTransaction transaction = await ownConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string jobId = await CreateContinuationAsync(ownConnection, transaction, job, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return jobId;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobRecord>> AcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxCount, 1);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.AcquireJobs, connection);
        PostgreSqlParameters.AddTextArray(command, "queues", request.Queues);
        PostgreSqlParameters.AddTime(command, "now", request.Now);
        PostgreSqlParameters.AddInteger(command, "max_count", request.MaxCount);
        PostgreSqlParameters.AddText(command, "owner", request.Owner);
        PostgreSqlParameters.AddTime(command, "lease_expires_at", request.Now + request.LeaseDuration);

        List<JobRecord> jobs = new List<JobRecord>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add(PostgreSqlRecordReader.ReadJob(reader));
        }

        return jobs;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyCollection<string>> RenewLeasesAsync(
        string owner,
        IReadOnlyCollection<string> jobIds,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.RenewLeases, connection);
        PostgreSqlParameters.AddTextArray(command, "ids", jobIds);
        PostgreSqlParameters.AddText(command, "owner", owner);
        PostgreSqlParameters.AddTime(command, "lease_expires_at", leaseExpiresAt);

        List<string> renewedJobIds = new List<string>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            renewedJobIds.Add(reader.GetString(0));
        }

        return renewedJobIds;
    }

    /// <inheritdoc/>
    public async Task<bool> TransitionAsync(JobTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ValidateTransition(transition);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        DateTimeOffset? completedAt = null;
        if (transition.NewState.IsTerminal())
        {
            completedAt = transition.Now;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!transition.NewState.IsTerminal())
        {
            TransitionedJob? job = await UpdateTransitionedJobAsync(connection, transaction: null, transition, completedAt, cancellationToken).ConfigureAwait(false);
            if (job is null)
            {
                // Not processing, or owned by another worker.
                return false;
            }

            // A job given back (for example on shutdown) can run on another server at once.
            if (transition.NewState == JobState.Enqueued)
            {
                await NotifyAsync(connection, transaction: null, job.Queue, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }

        // A finished job, its continuations and its batch change together. Separate statements, not one: each
        // waits for the row lock of a continuation being created, and the next, with a new snapshot, sees it.
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        TransitionedJob? finished = await UpdateTransitionedJobAsync(connection, transaction, transition, completedAt, cancellationToken).ConfigureAwait(false);
        if (finished is null)
        {
            return false;
        }

        List<string> parentIds = new List<string> { transition.JobId };
        await ResolveContinuationsAsync(connection, transaction, parentIds, transition.NewState, transition.Now, cancellationToken).ConfigureAwait(false);
        if (finished.BatchId is not null)
        {
            await CountFinishedBatchJobAsync(connection, transaction, finished.BatchId, transition.NewState, transition.Now, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task<JobRecord?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetJob, connection);
        PostgreSqlParameters.AddText(command, "id", jobId);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return PostgreSqlRecordReader.ReadJob(reader);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(string jobId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetHistory, connection);
        PostgreSqlParameters.AddText(command, "job_id", jobId);

        List<JobHistoryEntry> history = new List<JobHistoryEntry>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            history.Add(PostgreSqlRecordReader.ReadHistoryEntry(reader));
        }

        return history;
    }

    /// <inheritdoc/>
    public async Task<RecurringJobRecord?> GetRecurringAsync(string name, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetRecurringJob, connection);
        PostgreSqlParameters.AddText(command, "name", name);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return PostgreSqlRecordReader.ReadRecurringJob(reader);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetRecurringJobs, connection);

        List<RecurringJobRecord> records = new List<RecurringJobRecord>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(PostgreSqlRecordReader.ReadRecurringJob(reader));
        }

        return records;
    }

    /// <inheritdoc/>
    public async Task SaveRecurringAsync(RecurringJobRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.SaveRecurringJob, connection);
        PostgreSqlParameters.AddText(command, "name", record.Name);
        PostgreSqlParameters.AddText(command, "job_name", record.JobName);
        PostgreSqlParameters.AddText(command, "cron", record.Cron);
        PostgreSqlParameters.AddText(command, "time_zone_id", record.TimeZoneId);
        PostgreSqlParameters.AddText(command, "queue", record.Queue);
        PostgreSqlParameters.AddText(command, "payload", record.Payload);
        PostgreSqlParameters.AddSmallInt(command, "misfire", (int)record.Misfire);
        PostgreSqlParameters.AddBoolean(command, "prevent_overlap", record.PreventOverlap);
        PostgreSqlParameters.AddBoolean(command, "is_paused", record.IsPaused);
        PostgreSqlParameters.AddTime(command, "next_run_at", record.NextRunAt);
        PostgreSqlParameters.AddText(command, "last_job_id", record.LastJobId);
        PostgreSqlParameters.AddTime(command, "updated_at", record.UpdatedAt);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> TryAdvanceRecurringAsync(RecurringAdvance advance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(advance);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        RecurringRowLock rowLock = await LockRecurringJobAsync(connection, transaction, advance.Name, cancellationToken).ConfigureAwait(false);
        if (!rowLock.Exists)
        {
            return false;
        }

        // Another scheduler already handled this tick.
        if (rowLock.NextRunAt != advance.ExpectedNextRunAt)
        {
            return false;
        }

        string? lastJobId = null;
        foreach (JobRecord job in advance.Jobs)
        {
            lastJobId = await CreateJobAsync(connection, transaction, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.AdvanceRecurringJob, connection, transaction))
        {
            PostgreSqlParameters.AddText(command, "name", advance.Name);
            PostgreSqlParameters.AddTime(command, "next_run_at", advance.NextRunAt);
            PostgreSqlParameters.AddTime(command, "updated_at", advance.Now);
            PostgreSqlParameters.AddText(command, "last_job_id", lastJobId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> TryAcquireLockAsync(string name, string owner, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(owner);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.TryAcquireLock, connection);
        PostgreSqlParameters.AddText(command, "name", name);
        PostgreSqlParameters.AddText(command, "owner", owner);
        PostgreSqlParameters.AddTime(command, "now", now);
        PostgreSqlParameters.AddTime(command, "expires_at", expiresAt);

        object? acquired = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return acquired is not null;
    }

    /// <inheritdoc/>
    public async Task ReleaseLockAsync(string name, string owner, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.ReleaseLock, connection);
        PostgreSqlParameters.AddText(command, "name", name);
        PostgreSqlParameters.AddText(command, "owner", owner);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task HeartbeatAsync(ServerRecord server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.Heartbeat, connection);
        PostgreSqlParameters.AddText(command, "id", server.Id);
        PostgreSqlParameters.AddText(command, "name", server.Name);
        PostgreSqlParameters.AddText(command, "application_name", server.ApplicationName);
        PostgreSqlParameters.AddTextArray(command, "queues", server.Queues);
        PostgreSqlParameters.AddInteger(command, "worker_count", server.WorkerCount);
        PostgreSqlParameters.AddTime(command, "started_at", server.StartedAt);
        PostgreSqlParameters.AddTime(command, "heartbeat_at", server.HeartbeatAt);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetServers, connection);

        List<ServerRecord> servers = new List<ServerRecord>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            servers.Add(PostgreSqlRecordReader.ReadServer(reader));
        }

        return servers;
    }

    /// <inheritdoc/>
    public async Task RemoveServerAsync(string serverId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.RemoveServer, connection);
        PostgreSqlParameters.AddText(command, "id", serverId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<DeadServerCleanup> RemoveDeadServersAsync(DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        string[] serverIds;
        int releasedJobCount;
        string[] releasedQueues;
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.RemoveDeadServers, connection))
        {
            PostgreSqlParameters.AddTime(command, "heartbeat_before", heartbeatBefore);
            PostgreSqlParameters.AddTime(command, "now", now);

            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            serverIds = reader.GetFieldValue<string[]>(0);
            releasedJobCount = reader.GetInt32(1);
            releasedQueues = reader.GetFieldValue<string[]>(2);
        }

        if (serverIds.Length == 0)
        {
            return DeadServerCleanup.None;
        }

        // The released jobs are due now; wake the workers of the other servers.
        foreach (string queue in releasedQueues)
        {
            await NotifyAsync(connection, transaction: null, queue, cancellationToken).ConfigureAwait(false);
        }

        return new DeadServerCleanup(serverIds, releasedJobCount);
    }

    /// <inheritdoc/>
    public async Task<string?> GetLockOwnerAsync(string name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetLockOwner, connection);
        PostgreSqlParameters.AddText(command, "name", name);
        PostgreSqlParameters.AddTime(command, "now", now);

        object? owner = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return (string?)owner;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobCount>> CountJobsAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.CountJobs, connection);

        List<JobCount> counts = new List<JobCount>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts.Add(new JobCount(reader.GetString(0), (JobState)reader.GetInt16(1), reader.GetInt64(2)));
        }

        return counts;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.ListJobs, connection);
        PostgreSqlParameters.AddNullableSmallInt(command, "state", (int?)query.State);
        PostgreSqlParameters.AddText(command, "queue", query.Queue);
        PostgreSqlParameters.AddText(command, "parent_job_id", query.ParentJobId);
        PostgreSqlParameters.AddText(command, "batch_id", query.BatchId);
        PostgreSqlParameters.AddInteger(command, "offset", query.Offset);
        PostgreSqlParameters.AddInteger(command, "limit", query.Limit);

        List<JobRecord> jobs = new List<JobRecord>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add(PostgreSqlRecordReader.ReadJob(reader));
        }

        return jobs;
    }

    /// <inheritdoc/>
    public async Task<int> DeleteFinishedJobsAsync(JobState state, DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        if (!state.IsTerminal())
        {
            throw new ArgumentException($"Only finished jobs can be deleted, not {state} ones.", nameof(state));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.DeleteFinishedJobs, connection);
        PostgreSqlParameters.AddSmallInt(command, "state", (int)state);
        PostgreSqlParameters.AddTime(command, "completed_before", completedBefore);
        PostgreSqlParameters.AddInteger(command, "max_count", maxCount);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> RequeueAsync(string jobId, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        object? queue;
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.RequeueJob, connection))
        {
            PostgreSqlParameters.AddText(command, "id", jobId);
            PostgreSqlParameters.AddTime(command, "now", now);
            PostgreSqlParameters.AddText(command, "reason", reason);
            queue = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        if (queue is null)
        {
            return false;
        }

        // The job is due now; wake the workers of every server.
        await NotifyAsync(connection, transaction: null, (string)queue, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> SetRecurringPausedAsync(string name, bool isPaused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.SetRecurringPaused, connection);
        PostgreSqlParameters.AddText(command, "name", name);
        PostgreSqlParameters.AddBoolean(command, "is_paused", isPaused);
        PostgreSqlParameters.AddTime(command, "updated_at", now);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async Task<UserRecord?> GetUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetUser, connection);
        PostgreSqlParameters.AddText(command, "normalized_user_name", normalizedUserName);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return PostgreSqlRecordReader.ReadUser(reader);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<UserRecord>> ListUsersAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.ListUsers, connection);

        List<UserRecord> users = new List<UserRecord>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            users.Add(PostgreSqlRecordReader.ReadUser(reader));
        }

        return users;
    }

    /// <inheritdoc/>
    public async Task<bool> CreateUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.CreateUser, connection);
        AddUserParameters(command, user);
        object? created = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return created is not null;
    }

    /// <inheritdoc/>
    public async Task<bool> SaveUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.SaveUser, connection);
        AddUserParameters(command, user);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.DeleteUser, connection);
        PostgreSqlParameters.AddText(command, "normalized_user_name", normalizedUserName);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async Task CreateBatchAsync(BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        BatchRules.ValidateNewBatch(batch, jobs);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        // Inside KairoPostgreSql.EnlistTransaction, the batch is written with the app's transaction.
        NpgsqlTransaction? enlisted = KairoPostgreSql.CurrentTransaction;
        if (enlisted is not null)
        {
            await InsertBatchAsync(GetConnection(enlisted), enlisted, batch, jobs, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await InsertBatchAsync(connection, transaction, batch, jobs, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<BatchRecord?> GetBatchAsync(string batchId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.GetBatch, connection);
        PostgreSqlParameters.AddText(command, "id", batchId);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return PostgreSqlRecordReader.ReadBatch(reader);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BatchRecord>> ListBatchesAsync(BatchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.ListBatches, connection);
        PostgreSqlParameters.AddInteger(command, "offset", query.Offset);
        PostgreSqlParameters.AddInteger(command, "limit", query.Limit);

        List<BatchRecord> batches = new List<BatchRecord>();
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            batches.Add(PostgreSqlRecordReader.ReadBatch(reader));
        }

        return batches;
    }

    /// <inheritdoc/>
    public async Task<int> DeleteFinishedBatchesAsync(DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.DeleteFinishedBatches, connection);
        PostgreSqlParameters.AddTime(command, "completed_before", completedBefore);
        PostgreSqlParameters.AddInteger(command, "max_count", maxCount);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _migrationLock.Dispose();
        if (_ownsDataSource)
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Once per storage instance, on first use: creates or upgrades the tables, or, when
    /// AutoMigrate is off, checks that a DBA applied every migration.
    /// </summary>
    internal async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _migrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_schemaReady)
            {
                if (_options.AutoMigrate)
                {
                    await PostgreSqlMigrator.MigrateAsync(_dataSource, _options.Schema, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await VerifySchemaVersionAsync(cancellationToken).ConfigureAwait(false);
                }

                _schemaReady = true;
            }
        }
        finally
        {
            _migrationLock.Release();
        }
    }

    /// <summary>Fails early with a clear message, instead of with "relation does not exist" on the first query.</summary>
    private async Task VerifySchemaVersionAsync(CancellationToken cancellationToken)
    {
        int current = await PostgreSqlMigrator.GetCurrentVersionAsync(_dataSource, _options.Schema, cancellationToken).ConfigureAwait(false);
        int latest = PostgreSqlMigrator.LatestVersion;
        if (current < latest)
        {
            throw new InvalidOperationException(
                $"Kairo's PostgreSQL schema '{_options.Schema}' is at version {current}, but this version of Kairo needs {latest}. " +
                $"Run the script from KairoPostgreSql.GenerateMigrationScript(\"{_options.Schema}\", {current}), or turn AutoMigrate on.");
        }
    }

    private static NpgsqlConnection GetConnection(NpgsqlTransaction transaction)
    {
        NpgsqlConnection? connection = transaction.Connection;
        if (connection is null)
        {
            throw new InvalidOperationException("The enlisted transaction is already committed or rolled back.");
        }

        return connection;
    }

    private static void AddUserParameters(NpgsqlCommand command, UserRecord user)
    {
        PostgreSqlParameters.AddText(command, "normalized_user_name", user.NormalizedUserName);
        PostgreSqlParameters.AddText(command, "user_name", user.UserName);
        PostgreSqlParameters.AddText(command, "password_hash", user.PasswordHash);
        PostgreSqlParameters.AddSmallInt(command, "role", (int)user.Role);
        PostgreSqlParameters.AddBoolean(command, "is_disabled", user.IsDisabled);
        PostgreSqlParameters.AddInteger(command, "failed_sign_in_count", user.FailedSignInCount);
        PostgreSqlParameters.AddTime(command, "locked_until", user.LockedUntil);
        PostgreSqlParameters.AddText(command, "security_stamp", user.SecurityStamp);
        PostgreSqlParameters.AddTime(command, "created_at", user.CreatedAt);
        PostgreSqlParameters.AddTime(command, "last_sign_in_at", user.LastSignInAt);
    }

    private static void ValidateNewJob(JobRecord job)
    {
        ContinuationRules.ValidateNewJob(job);
    }

    /// <summary>Updates the job of a transition, and returns its queue and batch, or null when the owner no longer owns it.</summary>
    private async Task<TransitionedJob?> UpdateTransitionedJobAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        JobTransition transition,
        DateTimeOffset? completedAt,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.TransitionJob, connection, transaction);
        PostgreSqlParameters.AddText(command, "id", transition.JobId);
        PostgreSqlParameters.AddText(command, "owner", transition.Owner);
        PostgreSqlParameters.AddSmallInt(command, "new_state", (int)transition.NewState);
        PostgreSqlParameters.AddTime(command, "now", transition.Now);
        PostgreSqlParameters.AddTime(command, "due_at", transition.DueAt);
        PostgreSqlParameters.AddBoolean(command, "undo_attempt", transition.UndoAttempt);
        PostgreSqlParameters.AddTime(command, "completed_at", completedAt);
        PostgreSqlParameters.AddText(command, "reason", transition.Reason);
        AddErrorParameters(command, transition.Error);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new TransitionedJob(reader.GetString(0), PostgreSqlRecordReader.GetNullableString(reader, 1));
    }

    /// <summary>
    /// Counts a finished job of a batch. When it completes the batch, enqueues or cancels the batch's continuations,
    /// and resolves the continuations of the cancelled ones.
    /// </summary>
    private async Task CountFinishedBatchJobAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string batchId,
        JobState jobState,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        int succeeded = 0;
        int failed = 1;
        if (jobState == JobState.Succeeded)
        {
            succeeded = 1;
            failed = 0;
        }

        BatchRecord? counted = null;
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.CountFinishedBatchJob, connection, transaction))
        {
            PostgreSqlParameters.AddText(command, "id", batchId);
            PostgreSqlParameters.AddInteger(command, "succeeded", succeeded);
            PostgreSqlParameters.AddInteger(command, "failed", failed);
            PostgreSqlParameters.AddTime(command, "now", now);

            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                counted = PostgreSqlRecordReader.ReadBatch(reader);
            }
        }

        // No row: the batch was already completed (a requeued job finished again) or deleted.
        if (counted is null || !counted.CompletedAt.HasValue)
        {
            return;
        }

        List<string> cancelledIds = new List<string>();
        HashSet<string> enqueuedQueues = new HashSet<string>(StringComparer.Ordinal);
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.ResolveBatchContinuations, connection, transaction))
        {
            PostgreSqlParameters.AddText(command, "batch_id", counted.Id);
            PostgreSqlParameters.AddSmallInt(command, "parent_state", (int)BatchRules.GetOutcome(counted));
            PostgreSqlParameters.AddTime(command, "now", now);
            PostgreSqlParameters.AddText(command, "released_reason", BatchRules.ReleasedReason(counted));
            PostgreSqlParameters.AddText(command, "cancelled_reason", BatchRules.CancelledReason(counted));

            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                JobState state = (JobState)reader.GetInt16(1);
                if (state == JobState.Enqueued)
                {
                    enqueuedQueues.Add(reader.GetString(2));
                }
                else
                {
                    cancelledIds.Add(reader.GetString(0));
                }
            }
        }

        await ResolveContinuationsAsync(connection, transaction, cancelledIds, JobState.Cancelled, now, cancellationToken).ConfigureAwait(false);

        // Sent when the transaction commits.
        foreach (string queue in enqueuedQueues)
        {
            await NotifyAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Inserts a batch and its jobs inside <paramref name="transaction"/>, and wakes the workers of the due jobs' queues.</summary>
    private async Task InsertBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.CreateBatch, connection, transaction))
        {
            PostgreSqlParameters.AddText(command, "id", batch.Id);
            PostgreSqlParameters.AddTime(command, "created_at", batch.CreatedAt);
            PostgreSqlParameters.AddInteger(command, "job_count", batch.JobCount);
            await ExecuteBatchInsertAsync(command, $"A batch with id '{batch.Id}' already exists.", cancellationToken).ConfigureAwait(false);
        }

        List<string> dueQueues = new List<string>();
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.CreateBatchJobs, connection, transaction))
        {
            AddBatchJobParameters(command, batch.Id, jobs);
            try
            {
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    dueQueues.Add(reader.GetString(0));
                }
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new InvalidOperationException($"A job of the batch '{batch.Id}' has the id of an existing job.", ex);
            }
        }

        // Sent when the transaction commits.
        foreach (string queue in dueQueues)
        {
            await NotifyAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteBatchInsertAsync(NpgsqlCommand command, string duplicateMessage, CancellationToken cancellationToken)
    {
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException(duplicateMessage, ex);
        }
    }

    /// <summary>One array per column of the jobs, in the order of <paramref name="jobs"/>.</summary>
    private static void AddBatchJobParameters(NpgsqlCommand command, string batchId, IReadOnlyList<JobRecord> jobs)
    {
        int count = jobs.Count;
        string?[] ids = new string?[count];
        string?[] names = new string?[count];
        string?[] queues = new string?[count];
        string?[] payloads = new string?[count];
        short[] states = new short[count];
        DateTimeOffset?[] createdAts = new DateTimeOffset?[count];
        DateTimeOffset?[] dueAts = new DateTimeOffset?[count];
        int[] attempts = new int[count];
        int[] maxAttempts = new int[count];
        string?[] recurringJobNames = new string?[count];
        DateTimeOffset?[] completedAts = new DateTimeOffset?[count];
        short[] continueWhens = new short[count];
        string?[] traceParents = new string?[count];
        string?[] traceStates = new string?[count];

        for (int index = 0; index < count; index++)
        {
            JobRecord job = jobs[index];
            ids[index] = job.Id;
            names[index] = job.Name;
            queues[index] = job.Queue;
            payloads[index] = job.Payload;
            states[index] = (short)job.State;
            createdAts[index] = job.CreatedAt;
            dueAts[index] = job.DueAt;
            attempts[index] = job.Attempt;
            maxAttempts[index] = job.MaxAttempts;
            recurringJobNames[index] = job.RecurringJobName;
            completedAts[index] = job.CompletedAt;
            continueWhens[index] = (short)job.ContinueWhen;
            traceParents[index] = job.TraceParent;
            traceStates[index] = job.TraceState;
        }

        PostgreSqlParameters.AddText(command, "batch_id", batchId);
        PostgreSqlParameters.AddNullableTextArray(command, "ids", ids);
        PostgreSqlParameters.AddNullableTextArray(command, "names", names);
        PostgreSqlParameters.AddNullableTextArray(command, "queues", queues);
        PostgreSqlParameters.AddNullableTextArray(command, "payloads", payloads);
        PostgreSqlParameters.AddSmallIntArray(command, "states", states);
        PostgreSqlParameters.AddTimeArray(command, "created_ats", createdAts);
        PostgreSqlParameters.AddTimeArray(command, "due_ats", dueAts);
        PostgreSqlParameters.AddIntegerArray(command, "attempts", attempts);
        PostgreSqlParameters.AddIntegerArray(command, "max_attempts", maxAttempts);
        PostgreSqlParameters.AddNullableTextArray(command, "recurring_job_names", recurringJobNames);
        PostgreSqlParameters.AddTimeArray(command, "completed_ats", completedAts);
        PostgreSqlParameters.AddSmallIntArray(command, "continue_whens", continueWhens);
        PostgreSqlParameters.AddNullableTextArray(command, "trace_parents", traceParents);
        PostgreSqlParameters.AddNullableTextArray(command, "trace_states", traceStates);
    }

    /// <summary>
    /// Enqueues or cancels the continuations of a job that just finished. Cancelled continuations are
    /// finished parents too, so the loop goes on with them until no continuation is left to resolve.
    /// </summary>
    private async Task ResolveContinuationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        List<string> finishedParentIds,
        JobState parentState,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<string> parentIds = finishedParentIds;
        HashSet<string> enqueuedQueues = new HashSet<string>(StringComparer.Ordinal);

        while (parentIds.Count > 0)
        {
            List<string> cancelledIds = new List<string>();
            await using (NpgsqlCommand command = new NpgsqlCommand(_commands.ResolveContinuations, connection, transaction))
            {
                PostgreSqlParameters.AddTextArray(command, "parent_ids", parentIds);
                PostgreSqlParameters.AddSmallInt(command, "parent_state", (int)parentState);
                PostgreSqlParameters.AddTime(command, "now", now);
                PostgreSqlParameters.AddText(command, "outcome", ContinuationRules.DescribeOutcome(parentState));

                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    string jobId = reader.GetString(0);
                    JobState state = (JobState)reader.GetInt16(1);
                    if (state == JobState.Enqueued)
                    {
                        enqueuedQueues.Add(reader.GetString(2));
                    }
                    else
                    {
                        cancelledIds.Add(jobId);
                    }
                }
            }

            parentIds = cancelledIds;
            parentState = JobState.Cancelled;
        }

        // Sent when the transaction commits.
        foreach (string queue in enqueuedQueues)
        {
            await NotifyAsync(connection, transaction, queue, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stores a continuation inside <paramref name="transaction"/>, with its parent locked, so the parent
    /// cannot finish in between: a finished parent resolves the continuation now, and a running parent
    /// resolves it when it finishes.
    /// </summary>
    private async Task<string> CreateContinuationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, JobRecord job, CancellationToken cancellationToken)
    {
        if (job.ParentBatchId is not null)
        {
            return await CreateBatchContinuationAsync(connection, transaction, job, cancellationToken).ConfigureAwait(false);
        }

        object? parentState;
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.LockParentJob, connection, transaction))
        {
            PostgreSqlParameters.AddText(command, "id", job.ParentJobId);
            parentState = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        if (parentState is null)
        {
            throw new ArgumentException($"The parent job '{job.ParentJobId}' was not found.", nameof(job));
        }

        JobState state = (JobState)(short)parentState;
        if (!state.IsTerminal())
        {
            return await CreateJobAsync(connection, transaction, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        ResolvedContinuation resolved = ContinuationRules.Resolve(job, state, job.CreatedAt);
        return await CreateJobAsync(connection, transaction, resolved.Job, resolved.Reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores a continuation of a batch inside <paramref name="transaction"/>, with the batch locked, so it cannot
    /// complete in between: a completed batch resolves the continuation now, and a running one when it completes.
    /// </summary>
    private async Task<string> CreateBatchContinuationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, JobRecord job, CancellationToken cancellationToken)
    {
        BatchRecord? batch = null;
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.LockParentBatch, connection, transaction))
        {
            PostgreSqlParameters.AddText(command, "id", job.ParentBatchId);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                batch = PostgreSqlRecordReader.ReadBatch(reader);
            }
        }

        if (batch is null)
        {
            throw new ArgumentException($"The parent batch '{job.ParentBatchId}' was not found.", nameof(job));
        }

        if (!batch.CompletedAt.HasValue)
        {
            return await CreateJobAsync(connection, transaction, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        ResolvedContinuation resolved = BatchRules.ResolveContinuation(job, batch, job.CreatedAt);
        return await CreateJobAsync(connection, transaction, resolved.Job, resolved.Reason, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateTransition(JobTransition transition)
    {
        if (!JobTransition.IsValidNewState(transition.NewState))
        {
            throw new ArgumentException($"A processing job cannot move to {transition.NewState}.", nameof(transition));
        }

        if (transition.NewState == JobState.Scheduled && !transition.DueAt.HasValue)
        {
            throw new ArgumentException("A transition to Scheduled needs a DueAt.", nameof(transition));
        }
    }

    private static void AddErrorParameters(NpgsqlCommand command, JobError? error)
    {
        PostgreSqlParameters.AddBoolean(command, "has_error", error is not null);
        if (error is null)
        {
            PostgreSqlParameters.AddText(command, "error_type", null);
            PostgreSqlParameters.AddText(command, "error_message", null);
            PostgreSqlParameters.AddText(command, "error_details", null);
            return;
        }

        PostgreSqlParameters.AddText(command, "error_type", error.Type);
        PostgreSqlParameters.AddText(command, "error_message", error.Message);
        PostgreSqlParameters.AddText(command, "error_details", error.Details);
    }

    /// <summary>
    /// Inserts a job, or returns the id of the job with the same idempotency key.
    /// Notifies the workers when the new job is due now.
    /// </summary>
    private async Task<string> CreateJobAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, JobRecord job, string? reason, CancellationToken cancellationToken)
    {
        object? insertedId;
        await using (NpgsqlCommand command = new NpgsqlCommand(_commands.CreateJob, connection, transaction))
        {
            PostgreSqlParameters.AddText(command, "id", job.Id);
            PostgreSqlParameters.AddText(command, "name", job.Name);
            PostgreSqlParameters.AddText(command, "queue", job.Queue);
            PostgreSqlParameters.AddText(command, "payload", job.Payload);
            PostgreSqlParameters.AddSmallInt(command, "state", (int)job.State);
            PostgreSqlParameters.AddTime(command, "created_at", job.CreatedAt);
            PostgreSqlParameters.AddTime(command, "due_at", job.DueAt);
            PostgreSqlParameters.AddInteger(command, "attempt", job.Attempt);
            PostgreSqlParameters.AddInteger(command, "max_attempts", job.MaxAttempts);
            PostgreSqlParameters.AddText(command, "idempotency_key", job.IdempotencyKey);
            PostgreSqlParameters.AddText(command, "recurring_job_name", job.RecurringJobName);
            PostgreSqlParameters.AddTime(command, "completed_at", job.CompletedAt);
            PostgreSqlParameters.AddText(command, "parent_job_id", job.ParentJobId);
            PostgreSqlParameters.AddSmallInt(command, "continue_when", (int)job.ContinueWhen);
            PostgreSqlParameters.AddText(command, "reason", reason);
            PostgreSqlParameters.AddText(command, "trace_parent", job.TraceParent);
            PostgreSqlParameters.AddText(command, "trace_state", job.TraceState);
            PostgreSqlParameters.AddText(command, "batch_id", job.BatchId);
            PostgreSqlParameters.AddText(command, "parent_batch_id", job.ParentBatchId);

            try
            {
                insertedId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new InvalidOperationException($"A job with id '{job.Id}' already exists.", ex);
            }
        }

        if (insertedId is null)
        {
            // The idempotency key exists; the job was not inserted.
            return await FindJobIdByIdempotencyKeyAsync(connection, transaction, job.IdempotencyKey!, cancellationToken).ConfigureAwait(false);
        }

        if (job.State == JobState.Enqueued)
        {
            await NotifyAsync(connection, transaction, job.Queue, cancellationToken).ConfigureAwait(false);
        }

        return (string)insertedId;
    }

    private async Task<string> FindJobIdByIdempotencyKeyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string idempotencyKey, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.FindJobIdByIdempotencyKey, connection, transaction);
        PostgreSqlParameters.AddText(command, "idempotency_key", idempotencyKey);

        object? existingId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (existingId is null)
        {
            throw new InvalidOperationException($"The job with idempotency key '{idempotencyKey}' was not found.");
        }

        return (string)existingId;
    }

    private async Task NotifyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string queue, CancellationToken cancellationToken)
    {
        if (!_options.UseNotifications)
        {
            return;
        }

        await using NpgsqlCommand command = new NpgsqlCommand(_commands.Notify, connection, transaction);
        PostgreSqlParameters.AddText(command, "channel", _commands.NotificationChannel);
        PostgreSqlParameters.AddText(command, "queue", queue);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<RecurringRowLock> LockRecurringJobAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new NpgsqlCommand(_commands.LockRecurringJob, connection, transaction);
        PostgreSqlParameters.AddText(command, "name", name);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new RecurringRowLock(false, null);
        }

        return new RecurringRowLock(true, PostgreSqlRecordReader.GetNullableTime(reader, 0));
    }

    private sealed record RecurringRowLock(bool Exists, DateTimeOffset? NextRunAt);

    /// <summary>The queue and batch of a job that a transition changed.</summary>
    private sealed record TransitionedJob(string Queue, string? BatchId);
}
