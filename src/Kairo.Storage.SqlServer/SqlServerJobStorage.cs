using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Kairo.Storage.SqlServer;

/// <summary>
/// Stores jobs in SQL Server 2014 or later, or Azure SQL. Safe to share between many servers: workers take
/// jobs with UPDLOCK + READPAST, so they skip the rows that others are taking, and every operation runs in
/// one transaction.
/// </summary>
/// <remarks>
/// <para>
/// A transaction that SQL Server picks as a deadlock victim is rolled back as a whole, so it is run again,
/// a few times, after a short random wait. Jobs written in an enlisted app transaction are not retried:
/// the app decides what to do with its own transaction.
/// </para>
/// <para>
/// SQL Server has no LISTEN/NOTIFY, so other servers find new jobs when they poll. Microsoft.Data.SqlClient
/// needs ICU: an app with InvariantGlobalization cannot open connections.
/// </para>
/// </remarks>
public sealed class SqlServerJobStorage : IJobStorage, IUserStorage, IDisposable
{
    // SQL Server error numbers.
    private const int PrimaryKeyViolation = 2627;
    private const int DeadlockVictim = 1205;

    private const int MaxAttempts = 5;

    private readonly SqlServerStorageOptions _options;
    private readonly string _connectionString;
    private readonly SqlServerCommands _commands;
    private readonly SemaphoreSlim _migrationLock = new SemaphoreSlim(1, 1);
    private volatile bool _schemaReady;

    /// <summary>Creates the storage. It connects only when first used, and then creates or checks its tables.</summary>
    public SqlServerJobStorage(SqlServerStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _connectionString = options.ConnectionString!;
        _commands = new SqlServerCommands(options.Schema);
    }

    internal string ConnectionString => _connectionString;

    /// <inheritdoc/>
    public async Task<string> CreateAsync(JobRecord job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ContinuationRules.ValidateNewJob(job);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        // Inside KairoSqlServer.EnlistTransaction, the job is written with the app's transaction.
        SqlTransaction? enlisted = KairoSqlServer.CurrentTransaction;
        if (enlisted is not null)
        {
            SqlConnection connection = enlisted.Connection ?? throw new InvalidOperationException("The enlisted transaction is already committed or rolled back.");
            return await CreateInTransactionAsync(connection, enlisted, job, cancellationToken).ConfigureAwait(false);
        }

        return await RunAsync((connection, transaction) => CreateInTransactionAsync(connection, transaction, job, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobRecord>> AcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxCount, 1);

        return RunAsync(
            async (connection, transaction) =>
            {
                // One queue, as every worker asks for, needs no table-valued parameter (a tempdb object).
                SqlCommand command;
                if (request.Queues.Count == 1)
                {
                    command = new SqlCommand(_commands.AcquireFromQueue, connection, transaction);
                    SqlServerParameters.AddText(command, "queue", request.Queues[0]);
                }
                else
                {
                    command = new SqlCommand(_commands.AcquireFromQueues, connection, transaction);
                    SqlServerParameters.AddTextList(command, "queues", _commands.Schema, request.Queues);
                }

                await using SqlCommand disposeCommand = command;
                SqlServerParameters.AddTime(command, "now", request.Now);
                SqlServerParameters.AddInteger(command, "max_count", request.MaxCount);
                SqlServerParameters.AddText(command, "owner", request.Owner);
                SqlServerParameters.AddTime(command, "lease_expires_at", request.Now + request.LeaseDuration);

                // OUTPUT gives the rows in no particular order: oldest due time first, as the other storages.
                List<JobRecord> jobs = (await ReadJobsAsync(command, cancellationToken).ConfigureAwait(false)).ToList();
                jobs.Sort(CompareByDueTime);
                return (IReadOnlyList<JobRecord>)jobs;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyCollection<string>> RenewLeasesAsync(
        string owner,
        IReadOnlyCollection<string> jobIds,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        if (jobIds.Count == 0)
        {
            return Array.Empty<string>();
        }

        return await RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.RenewLeases, connection, transaction);
                SqlServerParameters.AddTextList(command, "ids", _commands.Schema, jobIds);
                SqlServerParameters.AddText(command, "owner", owner);
                SqlServerParameters.AddTime(command, "lease_expires_at", leaseExpiresAt);
                return await ReadStringsAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<bool> TransitionAsync(JobTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ValidateTransition(transition);

        DateTimeOffset? completedAt = null;
        if (transition.NewState.IsTerminal())
        {
            completedAt = transition.Now;
        }

        // A finished job, its continuations and its batch change together. Separate statements: each update waits
        // for the row lock of a continuation being created, and the later statements see that continuation.
        return RunAsync(
            async (connection, transaction) =>
            {
                TransitionOutcome outcome = await UpdateTransitionedJobAsync(connection, transaction, transition, completedAt, cancellationToken).ConfigureAwait(false);
                if (!outcome.Updated || !transition.NewState.IsTerminal())
                {
                    return outcome.Updated;
                }

                if (outcome.HasAwaitingContinuations)
                {
                    List<string> parentIds = new List<string> { transition.JobId };
                    await ResolveContinuationsAsync(connection, transaction, parentIds, transition.NewState, transition.Now, cancellationToken).ConfigureAwait(false);
                }

                if (outcome.BatchId is not null)
                {
                    await CountFinishedBatchJobAsync(connection, transaction, outcome.BatchId, transition.NewState, transition.Now, cancellationToken).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<JobRecord?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        IReadOnlyList<JobRecord> jobs = await RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetJob, connection, transaction);
                SqlServerParameters.AddText(command, "id", jobId);
                return await ReadJobsAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        if (jobs.Count == 0)
        {
            return null;
        }

        return jobs[0];
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(string jobId, CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<JobHistoryEntry>>(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetHistory, connection, transaction);
                SqlServerParameters.AddText(command, "job_id", jobId);

                List<JobHistoryEntry> history = new List<JobHistoryEntry>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    history.Add(SqlServerRecordReader.ReadHistoryEntry(reader));
                }

                return history;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<RecurringJobRecord?> GetRecurringAsync(string name, CancellationToken cancellationToken)
    {
        IReadOnlyList<RecurringJobRecord> records = await RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetRecurringJob, connection, transaction);
                SqlServerParameters.AddText(command, "name", name);
                return await ReadRecurringJobsAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        if (records.Count == 0)
        {
            return null;
        }

        return records[0];
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetRecurringJobs, connection, transaction);
                return await ReadRecurringJobsAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task SaveRecurringAsync(RecurringJobRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.SaveRecurringJob, connection, transaction);
                SqlServerParameters.AddText(command, "name", record.Name);
                SqlServerParameters.AddText(command, "job_name", record.JobName);
                SqlServerParameters.AddText(command, "cron", record.Cron);
                SqlServerParameters.AddText(command, "time_zone_id", record.TimeZoneId);
                SqlServerParameters.AddText(command, "queue", record.Queue);
                SqlServerParameters.AddLongText(command, "payload", record.Payload);
                SqlServerParameters.AddSmallInt(command, "misfire", (int)record.Misfire);
                SqlServerParameters.AddBoolean(command, "prevent_overlap", record.PreventOverlap);
                SqlServerParameters.AddBoolean(command, "is_paused", record.IsPaused);
                SqlServerParameters.AddTime(command, "next_run_at", record.NextRunAt);
                SqlServerParameters.AddText(command, "last_job_id", record.LastJobId);
                SqlServerParameters.AddTime(command, "updated_at", record.UpdatedAt);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> TryAdvanceRecurringAsync(RecurringAdvance advance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(advance);

        return RunAsync(
            async (connection, transaction) =>
            {
                // Locks the row until the transaction ends, so two schedulers advance it one after the other.
                DateTimeOffset? storedNextRunAt;
                await using (SqlCommand command = new SqlCommand(_commands.LockRecurringJob, connection, transaction))
                {
                    SqlServerParameters.AddText(command, "name", advance.Name);
                    await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return false;
                    }

                    storedNextRunAt = SqlServerRecordReader.GetNullableTime(reader, 0);
                }

                // Another scheduler already handled this tick.
                if (storedNextRunAt != advance.ExpectedNextRunAt)
                {
                    return false;
                }

                string? lastJobId = null;
                foreach (JobRecord job in advance.Jobs)
                {
                    lastJobId = await InsertJobAsync(connection, transaction, job, reason: null, cancellationToken).ConfigureAwait(false);
                }

                await using (SqlCommand command = new SqlCommand(_commands.AdvanceRecurringJob, connection, transaction))
                {
                    SqlServerParameters.AddText(command, "name", advance.Name);
                    SqlServerParameters.AddTime(command, "next_run_at", advance.NextRunAt);
                    SqlServerParameters.AddTime(command, "updated_at", advance.Now);
                    SqlServerParameters.AddText(command, "last_job_id", lastJobId);
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> TryAcquireLockAsync(string name, string owner, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(owner);

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.TryAcquireLock, connection, transaction);
                SqlServerParameters.AddText(command, "name", name);
                SqlServerParameters.AddText(command, "owner", owner);
                SqlServerParameters.AddTime(command, "now", now);
                SqlServerParameters.AddTime(command, "expires_at", expiresAt);
                object? acquired = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return acquired is bool isAcquired && isAcquired;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task ReleaseLockAsync(string name, string owner, CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.ReleaseLock, connection, transaction);
                SqlServerParameters.AddText(command, "name", name);
                SqlServerParameters.AddText(command, "owner", owner);
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string?> GetLockOwnerAsync(string name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetLockOwner, connection, transaction);
                SqlServerParameters.AddText(command, "name", name);
                SqlServerParameters.AddTime(command, "now", now);
                object? owner = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return owner as string;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task HeartbeatAsync(ServerRecord server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.Heartbeat, connection, transaction);
                SqlServerParameters.AddText(command, "id", server.Id);
                SqlServerParameters.AddText(command, "name", server.Name);
                SqlServerParameters.AddText(command, "application_name", server.ApplicationName);
                SqlServerParameters.AddLongText(command, "queues", SqlServerRecordReader.WriteQueues(server.Queues));
                SqlServerParameters.AddInteger(command, "worker_count", server.WorkerCount);
                SqlServerParameters.AddTime(command, "started_at", server.StartedAt);
                SqlServerParameters.AddTime(command, "heartbeat_at", server.HeartbeatAt);
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<ServerRecord>>(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetServers, connection, transaction);

                List<ServerRecord> servers = new List<ServerRecord>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    servers.Add(SqlServerRecordReader.ReadServer(reader));
                }

                return servers;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task RemoveServerAsync(string serverId, CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.RemoveServer, connection, transaction);
                SqlServerParameters.AddText(command, "id", serverId);
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<DeadServerCleanup> RemoveDeadServersAsync(DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.RemoveDeadServers, connection, transaction);
                SqlServerParameters.AddTime(command, "heartbeat_before", heartbeatBefore);
                SqlServerParameters.AddTime(command, "now", now);

                List<string> serverIds = new List<string>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    serverIds.Add(reader.GetString(0));
                }

                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                int releasedJobCount = reader.GetInt32(0);

                if (serverIds.Count == 0)
                {
                    return DeadServerCleanup.None;
                }

                return new DeadServerCleanup(serverIds, releasedJobCount);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCount>> CountJobsAsync(CancellationToken cancellationToken)
    {
        return RunAsync<IReadOnlyList<JobCount>>(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.CountJobs, connection, transaction);

                List<JobCount> counts = new List<JobCount>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    counts.Add(new JobCount(reader.GetString(0), (JobState)reader.GetInt16(1), reader.GetInt64(2)));
                }

                return counts;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.ListJobs, connection, transaction);
                SqlServerParameters.AddSmallInt(command, "state", (int?)query.State);
                SqlServerParameters.AddText(command, "queue", query.Queue);
                SqlServerParameters.AddText(command, "parent_job_id", query.ParentJobId);
                SqlServerParameters.AddText(command, "batch_id", query.BatchId);
                SqlServerParameters.AddInteger(command, "offset", query.Offset);
                SqlServerParameters.AddInteger(command, "limit", query.Limit);
                return await ReadJobsAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteFinishedJobsAsync(JobState state, DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        if (!state.IsTerminal())
        {
            throw new ArgumentException($"Only finished jobs can be deleted, not {state} ones.", nameof(state));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.DeleteFinishedJobs, connection, transaction);
                SqlServerParameters.AddSmallInt(command, "state", (int)state);
                SqlServerParameters.AddTime(command, "completed_before", completedBefore);
                SqlServerParameters.AddInteger(command, "max_count", maxCount);
                object? deleted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return Convert.ToInt32(deleted, CultureInfo.InvariantCulture);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> RequeueAsync(string jobId, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.RequeueJob, connection, transaction);
                SqlServerParameters.AddText(command, "id", jobId);
                SqlServerParameters.AddTime(command, "now", now);
                SqlServerParameters.AddLongText(command, "reason", reason);
                object? requeued = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return Convert.ToInt32(requeued, CultureInfo.InvariantCulture) == 1;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> SetRecurringPausedAsync(string name, bool isPaused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.SetRecurringPaused, connection, transaction);
                SqlServerParameters.AddText(command, "name", name);
                SqlServerParameters.AddBoolean(command, "is_paused", isPaused);
                SqlServerParameters.AddTime(command, "updated_at", now);
                object? changed = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return Convert.ToInt32(changed, CultureInfo.InvariantCulture) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<UserRecord?> GetUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        IReadOnlyList<UserRecord> users = await RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetUser, connection, transaction);
                SqlServerParameters.AddText(command, "normalized_user_name", normalizedUserName);
                return await ReadUsersAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        if (users.Count == 0)
        {
            return null;
        }

        return users[0];
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<UserRecord>> ListUsersAsync(CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.ListUsers, connection, transaction);
                return await ReadUsersAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CreateUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return RunUserCommandAsync(_commands.CreateUser, user, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> SaveUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return RunUserCommandAsync(_commands.SaveUser, user, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> DeleteUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.DeleteUser, connection, transaction);
                SqlServerParameters.AddText(command, "normalized_user_name", normalizedUserName);
                object? deleted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return Convert.ToInt32(deleted, CultureInfo.InvariantCulture) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async Task CreateBatchAsync(BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        BatchRules.ValidateNewBatch(batch, jobs);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        // Inside KairoSqlServer.EnlistTransaction, the batch is written with the app's transaction.
        SqlTransaction? enlisted = KairoSqlServer.CurrentTransaction;
        if (enlisted is not null)
        {
            SqlConnection connection = enlisted.Connection ?? throw new InvalidOperationException("The enlisted transaction is already committed or rolled back.");
            await InsertBatchAsync(connection, enlisted, batch, jobs, cancellationToken).ConfigureAwait(false);
            return;
        }

        await RunAsync((connection, transaction) => InsertBatchAsync(connection, transaction, batch, jobs, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<BatchRecord?> GetBatchAsync(string batchId, CancellationToken cancellationToken)
    {
        IReadOnlyList<BatchRecord> batches = await RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.GetBatch, connection, transaction);
                SqlServerParameters.AddText(command, "id", batchId);
                return await ReadBatchesAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        if (batches.Count == 0)
        {
            return null;
        }

        return batches[0];
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<BatchRecord>> ListBatchesAsync(BatchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.ListBatches, connection, transaction);
                SqlServerParameters.AddInteger(command, "offset", query.Offset);
                SqlServerParameters.AddInteger(command, "limit", query.Limit);
                return await ReadBatchesAsync(command, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteFinishedBatchesAsync(DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(_commands.DeleteFinishedBatches, connection, transaction);
                SqlServerParameters.AddTime(command, "completed_before", completedBefore);
                SqlServerParameters.AddInteger(command, "max_count", maxCount);
                object? deleted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return Convert.ToInt32(deleted, CultureInfo.InvariantCulture);
            },
            cancellationToken);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _migrationLock.Dispose();
    }

    /// <summary>
    /// Once per storage instance, on first use: creates or upgrades the tables, or, when AutoMigrate is off,
    /// checks that a DBA applied every migration.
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
                    await SqlServerMigrator.MigrateAsync(_connectionString, _options.Schema, cancellationToken).ConfigureAwait(false);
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

    private static async Task<IReadOnlyList<JobRecord>> ReadJobsAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        List<JobRecord> jobs = new List<JobRecord>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add(SqlServerRecordReader.ReadJob(reader));
        }

        return jobs;
    }

    /// <summary>Runs a command that writes one account and selects 1 when it did.</summary>
    private Task<bool> RunUserCommandAsync(string commandText, UserRecord user, CancellationToken cancellationToken)
    {
        return RunAsync(
            async (connection, transaction) =>
            {
                await using SqlCommand command = new SqlCommand(commandText, connection, transaction);
                SqlServerParameters.AddText(command, "normalized_user_name", user.NormalizedUserName);
                SqlServerParameters.AddText(command, "user_name", user.UserName);
                SqlServerParameters.AddLongText(command, "password_hash", user.PasswordHash);
                SqlServerParameters.AddSmallInt(command, "role", (int)user.Role);
                SqlServerParameters.AddBoolean(command, "is_disabled", user.IsDisabled);
                SqlServerParameters.AddInteger(command, "failed_sign_in_count", user.FailedSignInCount);
                SqlServerParameters.AddTime(command, "locked_until", user.LockedUntil);
                SqlServerParameters.AddText(command, "security_stamp", user.SecurityStamp);
                SqlServerParameters.AddTime(command, "created_at", user.CreatedAt);
                SqlServerParameters.AddTime(command, "last_sign_in_at", user.LastSignInAt);

                try
                {
                    object? changed = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    return Convert.ToInt32(changed, CultureInfo.InvariantCulture) > 0;
                }
                catch (SqlException ex) when (ex.Number == PrimaryKeyViolation)
                {
                    // Another server created the same account first.
                    return false;
                }
            },
            cancellationToken);
    }

    private static async Task<IReadOnlyList<UserRecord>> ReadUsersAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        List<UserRecord> users = new List<UserRecord>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            users.Add(SqlServerRecordReader.ReadUser(reader));
        }

        return users;
    }

    private static async Task<IReadOnlyList<BatchRecord>> ReadBatchesAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        List<BatchRecord> batches = new List<BatchRecord>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            batches.Add(SqlServerRecordReader.ReadBatch(reader));
        }

        return batches;
    }

    private static async Task<IReadOnlyList<RecurringJobRecord>> ReadRecurringJobsAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        List<RecurringJobRecord> records = new List<RecurringJobRecord>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(SqlServerRecordReader.ReadRecurringJob(reader));
        }

        return records;
    }

    private static async Task<IReadOnlyCollection<string>> ReadStringsAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        List<string> values = new List<string>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static void AddErrorParameters(SqlCommand command, JobError? error)
    {
        SqlServerParameters.AddBoolean(command, "has_error", error is not null);
        SqlServerParameters.AddText(command, "error_type", error?.Type);
        SqlServerParameters.AddLongText(command, "error_message", error?.Message);
        SqlServerParameters.AddLongText(command, "error_details", error?.Details);
    }

    /// <summary>A short, random wait that grows with each attempt, so deadlocked transactions do not meet again.</summary>
    private static TimeSpan DeadlockBackoff(int attempt)
    {
        return TimeSpan.FromMilliseconds(Random.Shared.Next(10, 50) * attempt);
    }

    /// <summary>Fails early with a clear message, instead of with "Invalid object name" on the first query.</summary>
    private async Task VerifySchemaVersionAsync(CancellationToken cancellationToken)
    {
        int current = await SqlServerMigrator.GetCurrentVersionAsync(_connectionString, _options.Schema, cancellationToken).ConfigureAwait(false);
        int latest = SqlServerMigrator.LatestVersion;
        if (current < latest)
        {
            throw new InvalidOperationException(
                $"Kairo's SQL Server schema '{_options.Schema}' is at version {current}, but this version of Kairo needs {latest}. " +
                $"Run the script from KairoSqlServer.GenerateMigrationScript(\"{_options.Schema}\", {current}), or turn AutoMigrate on.");
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a new connection and transaction and commits it. A deadlock victim is
    /// rolled back by SQL Server as a whole, so the work runs again, up to <see cref="MaxAttempts"/> times.
    /// </summary>
    private async Task<T> RunAsync<T>(Func<SqlConnection, SqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using SqlConnection connection = new SqlConnection(_connectionString);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                T result = await work(connection, transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch (SqlException ex) when (ex.Number == DeadlockVictim && attempt < MaxAttempts)
            {
                await Task.Delay(DeadlockBackoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stores a job inside <paramref name="transaction"/>. A continuation's parent is locked first, so it cannot
    /// finish in between: a finished parent resolves the continuation now, a running one when it finishes.
    /// </summary>
    private async Task<string> CreateInTransactionAsync(SqlConnection connection, SqlTransaction transaction, JobRecord job, CancellationToken cancellationToken)
    {
        if (job.State != JobState.Awaiting)
        {
            return await InsertJobAsync(connection, transaction, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        if (job.ParentBatchId is not null)
        {
            return await CreateBatchContinuationAsync(connection, transaction, job, cancellationToken).ConfigureAwait(false);
        }

        object? parentState;
        await using (SqlCommand command = new SqlCommand(_commands.LockParentJob, connection, transaction))
        {
            SqlServerParameters.AddText(command, "id", job.ParentJobId);
            parentState = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        if (parentState is null)
        {
            throw new ArgumentException($"The parent job '{job.ParentJobId}' was not found.", nameof(job));
        }

        JobState state = (JobState)(short)parentState;
        if (!state.IsTerminal())
        {
            return await InsertJobAsync(connection, transaction, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        ResolvedContinuation resolved = ContinuationRules.Resolve(job, state, job.CreatedAt);
        return await InsertJobAsync(connection, transaction, resolved.Job, resolved.Reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores a continuation of a batch, with the batch locked, so it cannot complete in between: a completed batch
    /// resolves the continuation now, and a running one when it completes.
    /// </summary>
    private async Task<string> CreateBatchContinuationAsync(SqlConnection connection, SqlTransaction transaction, JobRecord job, CancellationToken cancellationToken)
    {
        IReadOnlyList<BatchRecord> batches;
        await using (SqlCommand command = new SqlCommand(_commands.LockParentBatch, connection, transaction))
        {
            SqlServerParameters.AddText(command, "id", job.ParentBatchId);
            batches = await ReadBatchesAsync(command, cancellationToken).ConfigureAwait(false);
        }

        if (batches.Count == 0)
        {
            throw new ArgumentException($"The parent batch '{job.ParentBatchId}' was not found.", nameof(job));
        }

        BatchRecord batch = batches[0];
        if (!batch.CompletedAt.HasValue)
        {
            return await InsertJobAsync(connection, transaction, job, reason: null, cancellationToken).ConfigureAwait(false);
        }

        ResolvedContinuation resolved = BatchRules.ResolveContinuation(job, batch, job.CreatedAt);
        return await InsertJobAsync(connection, transaction, resolved.Job, resolved.Reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Inserts a batch and its jobs inside <paramref name="transaction"/>.</summary>
    private async Task<bool> InsertBatchAsync(SqlConnection connection, SqlTransaction transaction, BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        await using SqlCommand command = new SqlCommand(_commands.CreateBatch, connection, transaction);
        SqlServerParameters.AddText(command, "id", batch.Id);
        SqlServerParameters.AddTime(command, "created_at", batch.CreatedAt);
        SqlServerParameters.AddInteger(command, "job_count", batch.JobCount);
        SqlServerParameters.AddBatchJobs(command, "jobs", _commands.Schema, jobs);

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number == PrimaryKeyViolation)
        {
            throw new InvalidOperationException($"The batch '{batch.Id}', or one of its jobs, has the id of an existing record.", ex);
        }

        return true;
    }

    /// <summary>
    /// Counts a finished job of a batch. When it completes the batch, enqueues or cancels the batch's continuations,
    /// and resolves the continuations of the cancelled ones.
    /// </summary>
    private async Task CountFinishedBatchJobAsync(
        SqlConnection connection,
        SqlTransaction transaction,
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

        IReadOnlyList<BatchRecord> counted;
        await using (SqlCommand command = new SqlCommand(_commands.CountFinishedBatchJob, connection, transaction))
        {
            SqlServerParameters.AddText(command, "id", batchId);
            SqlServerParameters.AddInteger(command, "succeeded", succeeded);
            SqlServerParameters.AddInteger(command, "failed", failed);
            SqlServerParameters.AddTime(command, "now", now);
            counted = await ReadBatchesAsync(command, cancellationToken).ConfigureAwait(false);
        }

        // No row: the batch was already completed (a requeued job finished again) or deleted.
        if (counted.Count == 0 || !counted[0].CompletedAt.HasValue)
        {
            return;
        }

        BatchRecord batch = counted[0];
        List<string> cancelledIds = new List<string>();
        await using (SqlCommand command = new SqlCommand(_commands.ResolveBatchContinuations, connection, transaction))
        {
            SqlServerParameters.AddText(command, "batch_id", batch.Id);
            SqlServerParameters.AddSmallInt(command, "parent_state", (int)BatchRules.GetOutcome(batch));
            SqlServerParameters.AddTime(command, "now", now);
            SqlServerParameters.AddLongText(command, "released_reason", BatchRules.ReleasedReason(batch));
            SqlServerParameters.AddLongText(command, "cancelled_reason", BatchRules.CancelledReason(batch));

            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if ((JobState)reader.GetInt16(1) != JobState.Enqueued)
                {
                    cancelledIds.Add(reader.GetString(0));
                }
            }
        }

        await ResolveContinuationsAsync(connection, transaction, cancelledIds, JobState.Cancelled, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Inserts a job with its first history entry, or returns the id of the job with the same idempotency key.</summary>
    private async Task<string> InsertJobAsync(SqlConnection connection, SqlTransaction transaction, JobRecord job, string? reason, CancellationToken cancellationToken)
    {
        await using SqlCommand command = new SqlCommand(_commands.CreateJob, connection, transaction);
        SqlServerParameters.AddText(command, "id", job.Id);
        SqlServerParameters.AddText(command, "name", job.Name);
        SqlServerParameters.AddText(command, "queue", job.Queue);
        SqlServerParameters.AddLongText(command, "payload", job.Payload);
        SqlServerParameters.AddSmallInt(command, "state", (int)job.State);
        SqlServerParameters.AddTime(command, "created_at", job.CreatedAt);
        SqlServerParameters.AddTime(command, "due_at", job.DueAt);
        SqlServerParameters.AddInteger(command, "attempt", job.Attempt);
        SqlServerParameters.AddInteger(command, "max_attempts", job.MaxAttempts);
        SqlServerParameters.AddText(command, "idempotency_key", job.IdempotencyKey);
        SqlServerParameters.AddText(command, "recurring_job_name", job.RecurringJobName);
        SqlServerParameters.AddTime(command, "completed_at", job.CompletedAt);
        SqlServerParameters.AddText(command, "parent_job_id", job.ParentJobId);
        SqlServerParameters.AddSmallInt(command, "continue_when", (int)job.ContinueWhen);
        SqlServerParameters.AddLongText(command, "trace_parent", job.TraceParent);
        SqlServerParameters.AddLongText(command, "trace_state", job.TraceState);
        SqlServerParameters.AddText(command, "batch_id", job.BatchId);
        SqlServerParameters.AddText(command, "parent_batch_id", job.ParentBatchId);
        SqlServerParameters.AddLongText(command, "reason", reason);

        try
        {
            object? id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return (string)id!;
        }
        catch (SqlException ex) when (ex.Number == PrimaryKeyViolation)
        {
            throw new InvalidOperationException($"A job with id '{job.Id}' already exists.", ex);
        }
    }

    private async Task<TransitionOutcome> UpdateTransitionedJobAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        JobTransition transition,
        DateTimeOffset? completedAt,
        CancellationToken cancellationToken)
    {
        await using SqlCommand command = new SqlCommand(_commands.TransitionJob, connection, transaction);
        SqlServerParameters.AddText(command, "id", transition.JobId);
        SqlServerParameters.AddText(command, "owner", transition.Owner);
        SqlServerParameters.AddSmallInt(command, "new_state", (int)transition.NewState);
        SqlServerParameters.AddTime(command, "now", transition.Now);
        SqlServerParameters.AddTime(command, "due_at", transition.DueAt);
        SqlServerParameters.AddBoolean(command, "undo_attempt", transition.UndoAttempt);
        SqlServerParameters.AddTime(command, "completed_at", completedAt);
        SqlServerParameters.AddLongText(command, "reason", transition.Reason);
        AddErrorParameters(command, transition.Error);

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        bool updated = !reader.IsDBNull(0);
        bool hasAwaitingContinuations = reader.GetInt32(1) == 1;
        string? batchId = SqlServerRecordReader.GetNullableString(reader, 2);
        return new TransitionOutcome(updated, hasAwaitingContinuations, batchId);
    }

    private static int CompareByDueTime(JobRecord first, JobRecord second)
    {
        int byDueAt = first.DueAt.CompareTo(second.DueAt);
        if (byDueAt != 0)
        {
            return byDueAt;
        }

        return string.CompareOrdinal(first.Id, second.Id);
    }

    /// <summary>
    /// Enqueues or cancels the continuations of a job that just finished. Cancelled continuations are finished
    /// parents too, so the loop goes on with them until no continuation is left to resolve.
    /// </summary>
    private async Task ResolveContinuationsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        List<string> finishedParentIds,
        JobState parentState,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<string> parentIds = finishedParentIds;
        while (parentIds.Count > 0)
        {
            List<string> cancelledIds = new List<string>();
            await using (SqlCommand command = new SqlCommand(_commands.ResolveContinuations, connection, transaction))
            {
                SqlServerParameters.AddTextList(command, "parent_ids", _commands.Schema, parentIds);
                SqlServerParameters.AddSmallInt(command, "parent_state", (int)parentState);
                SqlServerParameters.AddTime(command, "now", now);
                SqlServerParameters.AddLongText(command, "outcome", ContinuationRules.DescribeOutcome(parentState));

                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if ((JobState)reader.GetInt16(1) != JobState.Enqueued)
                    {
                        cancelledIds.Add(reader.GetString(0));
                    }
                }
            }

            parentIds = cancelledIds;
            parentState = JobState.Cancelled;
        }
    }

    /// <summary>Whether the transition happened, whether the job has continuations to resolve, and its batch.</summary>
    private sealed record TransitionOutcome(bool Updated, bool HasAwaitingContinuations, string? BatchId);
}
