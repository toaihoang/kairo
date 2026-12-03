using System.Globalization;
using Kairo.Storage.Redis.Internal;
using StackExchange.Redis;

namespace Kairo.Storage.Redis;

/// <summary>
/// Stores jobs in Redis. Every operation is one Lua script, which Redis runs alone, so it is atomic and safe
/// to share between many servers. Every key carries the same hash tag, so it also works on Redis Cluster
/// (all of Kairo's keys then live on one node).
/// </summary>
/// <remarks>
/// Redis must keep the data: turn on persistence (AOF, with appendfsync everysec or always) and use the
/// noeviction memory policy, or jobs are lost when Redis restarts or runs out of memory.
/// </remarks>
public sealed class RedisJobStorage : IJobStorage, IUserStorage, IDisposable
{
    private const string DuplicateIdError = "KAIRO_DUPLICATE_ID";
    private const string ParentNotFoundError = "KAIRO_PARENT_NOT_FOUND";
    private const string BatchNotFoundError = "KAIRO_BATCH_NOT_FOUND";
    private const string DuplicateBatchError = "KAIRO_DUPLICATE_BATCH";

    private readonly IConnectionMultiplexer _multiplexer;
    private readonly bool _ownsMultiplexer;
    private readonly IDatabase _database;
    private readonly RedisKey[] _routingKeys;
    private readonly RedisValue[] _commonArguments;
    private bool _disposed;

    /// <summary>Creates the storage. With a connection string it connects in the background and reconnects by itself.</summary>
    public RedisJobStorage(RedisStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        if (options.Multiplexer is not null)
        {
            _multiplexer = options.Multiplexer;
        }
        else
        {
            ConfigurationOptions configuration = ConfigurationOptions.Parse(options.ConnectionString!);

            // The app starts even while Redis is down; operations fail until it is back.
            configuration.AbortOnConnectFail = false;
            _multiplexer = ConnectionMultiplexer.Connect(configuration);
            _ownsMultiplexer = true;
        }

        _database = _multiplexer.GetDatabase(options.Database);
        Prefix = "{" + options.Prefix + "}:";
        _routingKeys = new RedisKey[] { Prefix + "routing" };
        _commonArguments = new RedisValue[]
        {
            Prefix,
            ContinuationRules.DescribeOutcome(JobState.Succeeded),
            ContinuationRules.DescribeOutcome(JobState.DeadLettered),
            ContinuationRules.DescribeOutcome(JobState.Cancelled),
        };
    }

    /// <summary>The start of every key, such as "{kairo}:".</summary>
    internal string Prefix { get; }

    internal IConnectionMultiplexer Multiplexer => _multiplexer;

    /// <inheritdoc/>
    public async Task<string> CreateAsync(JobRecord job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ContinuationRules.ValidateNewJob(job);

        List<RedisValue> arguments = new List<RedisValue>();
        RedisRecords.AddJobFields(arguments, job);
        RedisResult result = await RunAsync(RedisScripts.Create, arguments).ConfigureAwait(false);
        return result.ToString();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobRecord>> AcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxCount, 1);

        List<RedisValue> arguments = new List<RedisValue>
        {
            RedisRecords.ToMicroseconds(request.Now),
            request.MaxCount,
            request.Owner,
            RedisRecords.ToMicroseconds(request.Now + request.LeaseDuration),
        };
        foreach (string queue in request.Queues)
        {
            arguments.Add(queue);
        }

        RedisResult result = await RunAsync(RedisScripts.Acquire, arguments).ConfigureAwait(false);
        List<JobRecord> jobs = new List<JobRecord>();
        foreach (RedisResult fields in (RedisResult[])result!)
        {
            jobs.Add(RedisRecords.ReadJob((RedisValue[])fields!));
        }

        return jobs;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyCollection<string>> RenewLeasesAsync(string owner, IReadOnlyCollection<string> jobIds, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        if (jobIds.Count == 0)
        {
            return Array.Empty<string>();
        }

        List<RedisValue> arguments = new List<RedisValue> { owner, RedisRecords.ToMicroseconds(leaseExpiresAt) };
        foreach (string jobId in jobIds)
        {
            arguments.Add(jobId);
        }

        RedisResult result = await RunAsync(RedisScripts.RenewLeases, arguments).ConfigureAwait(false);
        return ToStrings(result);
    }

    /// <inheritdoc/>
    public async Task<bool> TransitionAsync(JobTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (!JobTransition.IsValidNewState(transition.NewState))
        {
            throw new ArgumentException($"A processing job cannot move to {transition.NewState}.", nameof(transition));
        }

        if (transition.NewState == JobState.Scheduled && !transition.DueAt.HasValue)
        {
            throw new ArgumentException("A transition to Scheduled needs a DueAt.", nameof(transition));
        }

        string completedAt = string.Empty;
        if (transition.NewState.IsTerminal())
        {
            completedAt = RedisRecords.ToMicroseconds(transition.Now);
        }

        JobError? error = transition.Error;
        List<RedisValue> arguments = new List<RedisValue>
        {
            transition.JobId,
            transition.Owner,
            RedisRecords.Number((int)transition.NewState),
            RedisRecords.ToMicroseconds(transition.Now),
            RedisRecords.ToMicroseconds(transition.DueAt),
            RedisRecords.Flag(transition.UndoAttempt),
            completedAt,
            transition.Reason ?? string.Empty,
            RedisRecords.Flag(error is not null),
            error?.Type ?? string.Empty,
            error?.Message ?? string.Empty,
            RedisRecords.Flag(error?.Details is not null),
            error?.Details ?? string.Empty,
        };

        RedisResult result = await RunAsync(RedisScripts.Transition, arguments).ConfigureAwait(false);
        return (int)result == 1;
    }

    /// <inheritdoc/>
    public async Task<JobRecord?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        HashEntry[] entries = await _database.HashGetAllAsync(Prefix + "job:" + jobId).ConfigureAwait(false);
        if (entries.Length == 0)
        {
            return null;
        }

        return RedisRecords.ReadJob(Flatten(entries));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(string jobId, CancellationToken cancellationToken)
    {
        RedisValue[] lines = await _database.ListRangeAsync(Prefix + "history:" + jobId).ConfigureAwait(false);
        List<JobHistoryEntry> history = new List<JobHistoryEntry>();
        foreach (RedisValue line in lines)
        {
            history.Add(RedisRecords.ReadHistoryEntry(line.ToString()));
        }

        return history;
    }

    /// <inheritdoc/>
    public async Task<RecurringJobRecord?> GetRecurringAsync(string name, CancellationToken cancellationToken)
    {
        HashEntry[] entries = await _database.HashGetAllAsync(Prefix + "recurring:" + name).ConfigureAwait(false);
        if (entries.Length == 0)
        {
            return null;
        }

        return RedisRecords.ReadRecurringJob(entries);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken cancellationToken)
    {
        RedisValue[] names = await _database.SetMembersAsync(Prefix + "recurring").ConfigureAwait(false);
        List<RecurringJobRecord> records = new List<RecurringJobRecord>();
        foreach (RedisValue name in names)
        {
            RecurringJobRecord? record = await GetRecurringAsync(name.ToString(), cancellationToken).ConfigureAwait(false);
            if (record is not null)
            {
                records.Add(record);
            }
        }

        records.Sort((first, second) => string.CompareOrdinal(first.Name, second.Name));
        return records;
    }

    /// <inheritdoc/>
    public async Task SaveRecurringAsync(RecurringJobRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        List<RedisValue> arguments = new List<RedisValue>();
        RedisRecords.AddRecurringFields(arguments, record);
        await RunAsync(RedisScripts.SaveRecurring, arguments).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> TryAdvanceRecurringAsync(RecurringAdvance advance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(advance);

        List<RedisValue> arguments = new List<RedisValue>
        {
            advance.Name,
            RedisRecords.ToMicroseconds(advance.ExpectedNextRunAt),
            RedisRecords.ToMicroseconds(advance.NextRunAt),
            RedisRecords.ToMicroseconds(advance.Now),
            advance.Jobs.Count,
        };
        foreach (JobRecord job in advance.Jobs)
        {
            RedisRecords.AddJobFields(arguments, job);
        }

        RedisResult result = await RunAsync(RedisScripts.AdvanceRecurring, arguments).ConfigureAwait(false);
        return (int)result == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TryAcquireLockAsync(string name, string owner, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(owner);

        List<RedisValue> arguments = new List<RedisValue> { name, owner, RedisRecords.ToMicroseconds(now), RedisRecords.ToMicroseconds(expiresAt) };
        RedisResult result = await RunAsync(RedisScripts.TryAcquireLock, arguments).ConfigureAwait(false);
        return (int)result == 1;
    }

    /// <inheritdoc/>
    public async Task ReleaseLockAsync(string name, string owner, CancellationToken cancellationToken)
    {
        await RunAsync(RedisScripts.ReleaseLock, new List<RedisValue> { name, owner }).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<string?> GetLockOwnerAsync(string name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        RedisValue[] held = await _database.HashGetAsync(Prefix + "lock:" + name, new RedisValue[] { "owner", "expires" }).ConfigureAwait(false);
        if (held[0].IsNull || held[1].IsNull)
        {
            return null;
        }

        DateTimeOffset expiresAt = RedisRecords.FromMicroseconds(held[1].ToString());
        if (expiresAt <= now)
        {
            return null;
        }

        return held[0].ToString();
    }

    /// <inheritdoc/>
    public async Task HeartbeatAsync(ServerRecord server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        List<RedisValue> arguments = new List<RedisValue> { server.Id, RedisRecords.WriteServer(server), RedisRecords.ToMicroseconds(server.HeartbeatAt) };
        await RunAsync(RedisScripts.Heartbeat, arguments).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken cancellationToken)
    {
        HashEntry[] entries = await _database.HashGetAllAsync(Prefix + "servers").ConfigureAwait(false);
        List<ServerRecord> servers = new List<ServerRecord>();
        foreach (HashEntry entry in entries)
        {
            servers.Add(RedisRecords.ReadServer(entry.Value.ToString()));
        }

        servers.Sort((first, second) => string.CompareOrdinal(first.Id, second.Id));
        return servers;
    }

    /// <inheritdoc/>
    public async Task RemoveServerAsync(string serverId, CancellationToken cancellationToken)
    {
        await RunAsync(RedisScripts.RemoveServer, new List<RedisValue> { serverId }).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<DeadServerCleanup> RemoveDeadServersAsync(DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<RedisValue> arguments = new List<RedisValue> { RedisRecords.ToMicroseconds(heartbeatBefore), RedisRecords.ToMicroseconds(now) };
        RedisResult[] result = (RedisResult[])(await RunAsync(RedisScripts.RemoveDeadServers, arguments).ConfigureAwait(false))!;

        List<string> serverIds = ToStrings(result[0]);
        if (serverIds.Count == 0)
        {
            return DeadServerCleanup.None;
        }

        return new DeadServerCleanup(serverIds, (int)result[1]);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobCount>> CountJobsAsync(CancellationToken cancellationToken)
    {
        HashEntry[] entries = await _database.HashGetAllAsync(Prefix + "counts").ConfigureAwait(false);
        List<JobCount> counts = new List<JobCount>();
        foreach (HashEntry entry in entries)
        {
            long count = (long)entry.Value;
            if (count <= 0)
            {
                continue;
            }

            string field = entry.Name.ToString();
            int separator = field.LastIndexOf('\n');
            JobState state = (JobState)int.Parse(field.AsSpan(separator + 1), CultureInfo.InvariantCulture);
            counts.Add(new JobCount(field.Substring(0, separator), state, count));
        }

        counts.Sort(CompareCounts);
        return counts;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        string state = string.Empty;
        if (query.State.HasValue)
        {
            state = RedisRecords.Number((int)query.State.Value);
        }

        List<RedisValue> arguments = new List<RedisValue>
        {
            state,
            query.Queue ?? string.Empty,
            query.ParentJobId ?? string.Empty,
            query.BatchId ?? string.Empty,
            query.Offset,
            query.Limit,
        };
        RedisResult result = await RunAsync(RedisScripts.ListJobs, arguments).ConfigureAwait(false);

        // A job deleted between the two reads is left out of the page.
        List<JobRecord> jobs = new List<JobRecord>();
        foreach (string jobId in ToStrings(result))
        {
            JobRecord? job = await GetAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (job is not null)
            {
                jobs.Add(job);
            }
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

        List<RedisValue> arguments = new List<RedisValue> { RedisRecords.Number((int)state), RedisRecords.ToMicroseconds(completedBefore), maxCount };
        return (int)await RunAsync(RedisScripts.DeleteFinished, arguments).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> RequeueAsync(string jobId, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);

        List<RedisValue> arguments = new List<RedisValue> { jobId, RedisRecords.ToMicroseconds(now), reason };
        return (int)await RunAsync(RedisScripts.Requeue, arguments).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> SetRecurringPausedAsync(string name, bool isPaused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<RedisValue> arguments = new List<RedisValue> { name, RedisRecords.Flag(isPaused), RedisRecords.ToMicroseconds(now) };
        return (int)await RunAsync(RedisScripts.SetRecurringPaused, arguments).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task<UserRecord?> GetUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        HashEntry[] entries = await _database.HashGetAllAsync(Prefix + "user:" + normalizedUserName).ConfigureAwait(false);
        if (entries.Length == 0)
        {
            return null;
        }

        return RedisRecords.ReadUser(Flatten(entries));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<UserRecord>> ListUsersAsync(CancellationToken cancellationToken)
    {
        RedisValue[] names = await _database.SetMembersAsync(Prefix + "users").ConfigureAwait(false);

        // An account deleted between the two reads is left out.
        List<UserRecord> users = new List<UserRecord>();
        foreach (RedisValue name in names)
        {
            UserRecord? user = await GetUserAsync(name.ToString(), cancellationToken).ConfigureAwait(false);
            if (user is not null)
            {
                users.Add(user);
            }
        }

        users.Sort((first, second) => string.CompareOrdinal(first.NormalizedUserName, second.NormalizedUserName));
        return users;
    }

    /// <inheritdoc/>
    public Task<bool> CreateUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return SaveUserAsync("create", user);
    }

    /// <inheritdoc/>
    public Task<bool> SaveUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return SaveUserAsync("replace", user);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        List<RedisValue> arguments = new List<RedisValue> { normalizedUserName };
        return (int)await RunAsync(RedisScripts.DeleteUser, arguments).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async Task CreateBatchAsync(BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        BatchRules.ValidateNewBatch(batch, jobs);

        List<RedisValue> arguments = new List<RedisValue>
        {
            batch.Id,
            RedisRecords.ToMicroseconds(batch.CreatedAt),
            batch.JobCount,
            jobs.Count,
        };
        foreach (JobRecord job in jobs)
        {
            RedisRecords.AddJobFields(arguments, job);
        }

        await RunAsync(RedisScripts.CreateBatch, arguments).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<BatchRecord?> GetBatchAsync(string batchId, CancellationToken cancellationToken)
    {
        HashEntry[] entries = await _database.HashGetAllAsync(Prefix + "batch:" + batchId).ConfigureAwait(false);
        if (entries.Length == 0)
        {
            return null;
        }

        return RedisRecords.ReadBatch(Flatten(entries));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BatchRecord>> ListBatchesAsync(BatchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        // Newest first; batches created at the same time come by id, descending, as Redis orders equal scores.
        RedisValue[] batchIds = await _database.SortedSetRangeByRankAsync(Prefix + "batches", query.Offset, query.Offset + query.Limit - 1, Order.Descending).ConfigureAwait(false);

        // A batch deleted between the two reads is left out of the page.
        List<BatchRecord> batches = new List<BatchRecord>();
        foreach (RedisValue batchId in batchIds)
        {
            BatchRecord? batch = await GetBatchAsync(batchId.ToString(), cancellationToken).ConfigureAwait(false);
            if (batch is not null)
            {
                batches.Add(batch);
            }
        }

        return batches;
    }

    /// <inheritdoc/>
    public async Task<int> DeleteFinishedBatchesAsync(DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        List<RedisValue> arguments = new List<RedisValue> { RedisRecords.ToMicroseconds(completedBefore), maxCount };
        return (int)await RunAsync(RedisScripts.DeleteFinishedBatches, arguments).ConfigureAwait(false);
    }

    /// <summary>Closes the connection, when the storage created it.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsMultiplexer)
        {
            _multiplexer.Dispose();
        }
    }

    private async Task<bool> SaveUserAsync(string mode, UserRecord user)
    {
        List<RedisValue> arguments = new List<RedisValue> { mode };
        RedisRecords.AddUserFields(arguments, user);
        return (int)await RunAsync(RedisScripts.SaveUser, arguments).ConfigureAwait(false) == 1;
    }

    private static RedisValue[] Flatten(HashEntry[] entries)
    {
        RedisValue[] flat = new RedisValue[entries.Length * 2];
        for (int i = 0; i < entries.Length; i++)
        {
            flat[i * 2] = entries[i].Name;
            flat[(i * 2) + 1] = entries[i].Value;
        }

        return flat;
    }

    private static List<string> ToStrings(RedisResult result)
    {
        List<string> values = new List<string>();
        foreach (RedisValue value in (RedisValue[])result!)
        {
            values.Add(value.ToString());
        }

        return values;
    }

    private static int CompareCounts(JobCount first, JobCount second)
    {
        int byQueue = string.CompareOrdinal(first.Queue, second.Queue);
        if (byQueue != 0)
        {
            return byQueue;
        }

        return first.State.CompareTo(second.State);
    }

    /// <summary>Runs a script with the common arguments first, and turns the scripts' error replies into exceptions.</summary>
    private async Task<RedisResult> RunAsync(string script, List<RedisValue> arguments)
    {
        RedisValue[] values = new RedisValue[_commonArguments.Length + arguments.Count];
        _commonArguments.CopyTo(values, 0);
        arguments.CopyTo(values, _commonArguments.Length);

        try
        {
            return await _database.ScriptEvaluateAsync(script, _routingKeys, values).ConfigureAwait(false);
        }
        catch (RedisServerException ex) when (ex.Message.Contains(DuplicateIdError, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A job with this id already exists.", ex);
        }
        catch (RedisServerException ex) when (ex.Message.Contains(ParentNotFoundError, StringComparison.Ordinal))
        {
            throw new ArgumentException("The parent job was not found.", ex);
        }
        catch (RedisServerException ex) when (ex.Message.Contains(BatchNotFoundError, StringComparison.Ordinal))
        {
            throw new ArgumentException("The parent batch was not found.", ex);
        }
        catch (RedisServerException ex) when (ex.Message.Contains(DuplicateBatchError, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A batch with this id already exists.", ex);
        }
    }
}
