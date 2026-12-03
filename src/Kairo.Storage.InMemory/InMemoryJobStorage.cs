namespace Kairo.Storage.InMemory;

/// <summary>
/// Keeps jobs in process memory. Fast and needs no setup, but jobs are lost when the process
/// stops and cannot be shared between processes. Use it for development, tests and small apps
/// where losing queued work is acceptable.
/// </summary>
/// <remarks>
/// One lock guards all state, which makes every operation atomic. Methods whose names end in
/// "WhileLocked" must only be called while holding that lock. Waiting jobs are indexed per queue,
/// sorted by due time, so acquiring does not scan the finished jobs.
/// Every change to the stored records (jobs, history, batches, recurring jobs, locks and servers) goes through
/// one of the Put/Remove methods, which also report it to the change log, if there is one: that is how
/// the JSON file storage keeps a durable copy. The indexes are not reported; they follow from the jobs.
/// </remarks>
public sealed class InMemoryJobStorage : IJobStorage, IUserStorage
{
    private readonly Lock _lock = new Lock();
    private readonly IInMemoryChangeLog? _changeLog;
    private readonly Dictionary<string, JobRecord> _jobs = new Dictionary<string, JobRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, List<JobHistoryEntry>> _history = new Dictionary<string, List<JobHistoryEntry>>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _jobIdsByIdempotencyKey = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<WaitingJob>> _waitingJobsByQueue = new Dictionary<string, SortedSet<WaitingJob>>(StringComparer.Ordinal);
    private readonly HashSet<string> _processingJobIds = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _awaitingJobIdsByParent = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _awaitingJobIdsByParentBatch = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    private readonly Dictionary<string, BatchRecord> _batches = new Dictionary<string, BatchRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, UserRecord> _users = new Dictionary<string, UserRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, RecurringJobRecord> _recurringJobs = new Dictionary<string, RecurringJobRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, HeldLock> _locks = new Dictionary<string, HeldLock>(StringComparer.Ordinal);
    private readonly Dictionary<string, ServerRecord> _servers = new Dictionary<string, ServerRecord>(StringComparer.Ordinal);

    // Increases with every waiting job, so jobs with the same due time keep their insertion order.
    private long _waitingSequence;

    /// <summary>Creates an empty storage.</summary>
    public InMemoryJobStorage()
    {
    }

    /// <summary>Creates an empty storage that reports every change to <paramref name="changeLog"/>, while it holds its lock.</summary>
    internal InMemoryJobStorage(IInMemoryChangeLog changeLog)
    {
        _changeLog = changeLog;
    }

    /// <inheritdoc/>
    public Task<string> CreateAsync(JobRecord job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        lock (_lock)
        {
            string jobId = CreateJobWhileLocked(job);
            return Task.FromResult(jobId);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobRecord>> AcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxCount, 1);

        List<JobRecord> acquired = new List<JobRecord>();
        lock (_lock)
        {
            // Jobs whose lease expired are the most overdue, so they go first.
            foreach (string jobId in FindExpiredLeasesWhileLocked(request))
            {
                if (acquired.Count == request.MaxCount)
                {
                    break;
                }

                acquired.Add(TakeJobWhileLocked(_jobs[jobId], request, "The previous lease expired."));
            }

            while (acquired.Count < request.MaxCount)
            {
                string? jobId = TakeNextDueJobIdWhileLocked(request);
                if (jobId is null)
                {
                    break;
                }

                acquired.Add(TakeJobWhileLocked(_jobs[jobId], request, reason: null));
            }
        }

        return Task.FromResult<IReadOnlyList<JobRecord>>(acquired);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyCollection<string>> RenewLeasesAsync(
        string owner,
        IReadOnlyCollection<string> jobIds,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobIds);

        List<string> renewedJobIds = new List<string>();
        lock (_lock)
        {
            foreach (string jobId in jobIds)
            {
                if (!_jobs.TryGetValue(jobId, out JobRecord? job))
                {
                    continue;
                }

                if (!IsOwnedBy(job, owner))
                {
                    continue;
                }

                PutJobWhileLocked(job with { LeaseExpiresAt = leaseExpiresAt });
                renewedJobIds.Add(jobId);
            }
        }

        return Task.FromResult<IReadOnlyCollection<string>>(renewedJobIds);
    }

    /// <inheritdoc/>
    public Task<bool> TransitionAsync(JobTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ValidateTransition(transition);

        lock (_lock)
        {
            if (!_jobs.TryGetValue(transition.JobId, out JobRecord? job))
            {
                return Task.FromResult(false);
            }

            if (!IsOwnedBy(job, transition.Owner))
            {
                return Task.FromResult(false);
            }

            JobRecord updated = ApplyTransition(job, transition);
            PutJobWhileLocked(updated);
            _processingJobIds.Remove(job.Id);

            if (!updated.State.IsTerminal())
            {
                AddWaitingJobWhileLocked(updated);
            }

            JobHistoryEntry entry = new JobHistoryEntry(transition.Now, transition.NewState, transition.Owner, transition.Reason, transition.Error);
            AddHistoryWhileLocked(job.Id, entry);

            if (updated.State.IsTerminal())
            {
                ResolveContinuationsWhileLocked(job.Id, updated.State, transition.Now);
                CountFinishedBatchJobWhileLocked(updated, transition.Now);
            }

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<JobRecord?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _jobs.TryGetValue(jobId, out JobRecord? job);
            return Task.FromResult(job);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(string jobId, CancellationToken cancellationToken)
    {
        List<JobHistoryEntry> copy = new List<JobHistoryEntry>();
        lock (_lock)
        {
            if (_history.TryGetValue(jobId, out List<JobHistoryEntry>? entries))
            {
                copy.AddRange(entries);
            }
        }

        return Task.FromResult<IReadOnlyList<JobHistoryEntry>>(copy);
    }

    /// <inheritdoc/>
    public Task<RecurringJobRecord?> GetRecurringAsync(string name, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _recurringJobs.TryGetValue(name, out RecurringJobRecord? record);
            return Task.FromResult(record);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken cancellationToken)
    {
        List<RecurringJobRecord> copy;
        lock (_lock)
        {
            copy = new List<RecurringJobRecord>(_recurringJobs.Values);
        }

        return Task.FromResult<IReadOnlyList<RecurringJobRecord>>(copy);
    }

    /// <inheritdoc/>
    public Task SaveRecurringAsync(RecurringJobRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_lock)
        {
            PutRecurringJobWhileLocked(record);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<bool> TryAdvanceRecurringAsync(RecurringAdvance advance, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(advance);

        lock (_lock)
        {
            if (!_recurringJobs.TryGetValue(advance.Name, out RecurringJobRecord? record))
            {
                return Task.FromResult(false);
            }

            // Another scheduler already handled this tick.
            if (record.NextRunAt != advance.ExpectedNextRunAt)
            {
                return Task.FromResult(false);
            }

            string? lastJobId = record.LastJobId;
            foreach (JobRecord job in advance.Jobs)
            {
                lastJobId = CreateJobWhileLocked(job);
            }

            PutRecurringJobWhileLocked(record with
            {
                NextRunAt = advance.NextRunAt,
                LastJobId = lastJobId,
                UpdatedAt = advance.Now,
            });
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> TryAcquireLockAsync(string name, string owner, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(owner);

        lock (_lock)
        {
            if (_locks.TryGetValue(name, out HeldLock? held))
            {
                bool isOwnLock = string.Equals(held.Owner, owner, StringComparison.Ordinal);
                bool isExpired = held.ExpiresAt <= now;
                if (!isOwnLock && !isExpired)
                {
                    return Task.FromResult(false);
                }
            }

            PutLockWhileLocked(name, new HeldLock(owner, expiresAt));
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task ReleaseLockAsync(string name, string owner, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_locks.TryGetValue(name, out HeldLock? held) && string.Equals(held.Owner, owner, StringComparison.Ordinal))
            {
                RemoveLockWhileLocked(name);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task HeartbeatAsync(ServerRecord server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        // A copy of the queue list, so the caller cannot change the stored record.
        ServerRecord stored = server with { Queues = server.Queues.ToArray() };
        lock (_lock)
        {
            PutServerWhileLocked(stored);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken cancellationToken)
    {
        List<ServerRecord> servers;
        lock (_lock)
        {
            servers = new List<ServerRecord>(_servers.Values);
        }

        servers.Sort((first, second) => string.CompareOrdinal(first.Id, second.Id));
        return Task.FromResult<IReadOnlyList<ServerRecord>>(servers);
    }

    /// <inheritdoc/>
    public Task RemoveServerAsync(string serverId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            RemoveServerWhileLocked(serverId);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<DeadServerCleanup> RemoveDeadServersAsync(DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            HashSet<string> deadServerIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (ServerRecord server in _servers.Values)
            {
                if (server.HeartbeatAt < heartbeatBefore)
                {
                    deadServerIds.Add(server.Id);
                }
            }

            if (deadServerIds.Count == 0)
            {
                return Task.FromResult(DeadServerCleanup.None);
            }

            foreach (string serverId in deadServerIds)
            {
                RemoveServerWhileLocked(serverId);
            }

            int releasedJobCount = ReleaseLeasesWhileLocked(deadServerIds, now);
            List<string> sortedIds = deadServerIds.Order(StringComparer.Ordinal).ToList();
            return Task.FromResult(new DeadServerCleanup(sortedIds, releasedJobCount));
        }
    }

    /// <inheritdoc/>
    public Task<string?> GetLockOwnerAsync(string name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_locks.TryGetValue(name, out HeldLock? held) && held.ExpiresAt > now)
            {
                return Task.FromResult<string?>(held.Owner);
            }

            return Task.FromResult<string?>(null);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCount>> CountJobsAsync(CancellationToken cancellationToken)
    {
        Dictionary<(string Queue, JobState State), long> counts = new Dictionary<(string Queue, JobState State), long>();
        lock (_lock)
        {
            foreach (JobRecord job in _jobs.Values)
            {
                (string Queue, JobState State) key = (job.Queue, job.State);
                counts.TryGetValue(key, out long count);
                counts[key] = count + 1;
            }
        }

        List<JobCount> result = new List<JobCount>();
        foreach (KeyValuePair<(string Queue, JobState State), long> entry in counts)
        {
            result.Add(new JobCount(entry.Key.Queue, entry.Key.State, entry.Value));
        }

        result.Sort(CompareCounts);
        return Task.FromResult<IReadOnlyList<JobCount>>(result);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        List<JobRecord> matching = new List<JobRecord>();
        lock (_lock)
        {
            foreach (JobRecord job in _jobs.Values)
            {
                if (Matches(job, query))
                {
                    matching.Add(job);
                }
            }
        }

        matching.Sort(CompareNewestFirst);
        List<JobRecord> page = matching.Skip(query.Offset).Take(query.Limit).ToList();
        return Task.FromResult<IReadOnlyList<JobRecord>>(page);
    }

    /// <inheritdoc/>
    public Task<int> DeleteFinishedJobsAsync(JobState state, DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        if (!state.IsTerminal())
        {
            throw new ArgumentException($"Only finished jobs can be deleted, not {state} ones.", nameof(state));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        lock (_lock)
        {
            List<JobRecord> expired = new List<JobRecord>();
            foreach (JobRecord job in _jobs.Values)
            {
                if (job.State == state && job.CompletedAt < completedBefore)
                {
                    expired.Add(job);
                }
            }

            expired.Sort(CompareByCompletedAt);
            int deleted = 0;
            foreach (JobRecord job in expired.Take(maxCount))
            {
                DeleteJobWhileLocked(job);
                deleted++;
            }

            return Task.FromResult(deleted);
        }
    }

    /// <inheritdoc/>
    public Task<bool> RequeueAsync(string jobId, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);

        lock (_lock)
        {
            if (!_jobs.TryGetValue(jobId, out JobRecord? job))
            {
                return Task.FromResult(false);
            }

            if (job.State != JobState.DeadLettered && job.State != JobState.Cancelled)
            {
                return Task.FromResult(false);
            }

            JobRecord requeued = job with
            {
                State = JobState.Enqueued,
                DueAt = now,
                Attempt = 0,
                CompletedAt = null,
            };
            PutJobWhileLocked(requeued);
            AddWaitingJobWhileLocked(requeued);
            AddHistoryWhileLocked(jobId, new JobHistoryEntry(now, JobState.Enqueued, Reason: reason));

            if (job.BatchId is not null && _batches.TryGetValue(job.BatchId, out BatchRecord? batch))
            {
                PutBatchWhileLocked(BatchRules.RecordRequeuedJob(batch));
            }

            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SetRecurringPausedAsync(string name, bool isPaused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_recurringJobs.TryGetValue(name, out RecurringJobRecord? record))
            {
                return Task.FromResult(false);
            }

            PutRecurringJobWhileLocked(record with { IsPaused = isPaused, UpdatedAt = now });
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task CreateBatchAsync(BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        BatchRules.ValidateNewBatch(batch, jobs);

        lock (_lock)
        {
            // Everything is checked before anything is stored, so a failure stores nothing.
            if (_batches.ContainsKey(batch.Id))
            {
                throw new InvalidOperationException($"A batch with id '{batch.Id}' already exists.");
            }

            foreach (JobRecord job in jobs)
            {
                if (_jobs.ContainsKey(job.Id))
                {
                    throw new InvalidOperationException($"A job with id '{job.Id}' already exists.");
                }
            }

            PutBatchWhileLocked(batch);
            foreach (JobRecord job in jobs)
            {
                StoreNewJobWhileLocked(job, reason: null);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<BatchRecord?> GetBatchAsync(string batchId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _batches.TryGetValue(batchId, out BatchRecord? batch);
            return Task.FromResult(batch);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<BatchRecord>> ListBatchesAsync(BatchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();

        List<BatchRecord> batches;
        lock (_lock)
        {
            batches = new List<BatchRecord>(_batches.Values);
        }

        batches.Sort(CompareBatchesNewestFirst);
        List<BatchRecord> page = batches.Skip(query.Offset).Take(query.Limit).ToList();
        return Task.FromResult<IReadOnlyList<BatchRecord>>(page);
    }

    /// <inheritdoc/>
    public Task<int> DeleteFinishedBatchesAsync(DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        lock (_lock)
        {
            List<BatchRecord> expired = new List<BatchRecord>();
            foreach (BatchRecord batch in _batches.Values)
            {
                if (batch.CompletedAt < completedBefore)
                {
                    expired.Add(batch);
                }
            }

            expired.Sort(CompareBatchesByCompletedAt);
            int deleted = 0;
            foreach (BatchRecord batch in expired.Take(maxCount))
            {
                RemoveBatchWhileLocked(batch.Id);
                deleted++;
            }

            return Task.FromResult(deleted);
        }
    }

    /// <inheritdoc/>
    public Task<UserRecord?> GetUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _users.TryGetValue(normalizedUserName, out UserRecord? user);
            return Task.FromResult(user);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<UserRecord>> ListUsersAsync(CancellationToken cancellationToken)
    {
        List<UserRecord> users;
        lock (_lock)
        {
            users = new List<UserRecord>(_users.Values);
        }

        users.Sort((first, second) => string.CompareOrdinal(first.NormalizedUserName, second.NormalizedUserName));
        return Task.FromResult<IReadOnlyList<UserRecord>>(users);
    }

    /// <inheritdoc/>
    public Task<bool> CreateUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        lock (_lock)
        {
            if (_users.ContainsKey(user.NormalizedUserName))
            {
                return Task.FromResult(false);
            }

            PutUserWhileLocked(user);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> SaveUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        lock (_lock)
        {
            if (!_users.ContainsKey(user.NormalizedUserName))
            {
                return Task.FromResult(false);
            }

            PutUserWhileLocked(user);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task<bool> DeleteUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_users.Remove(normalizedUserName))
            {
                return Task.FromResult(false);
            }

            _changeLog?.UserDeleted(normalizedUserName);
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Copies every stored record. <paramref name="whileLocked"/> runs before the lock is released, so the
    /// caller can mark which reported changes the copy already contains.
    /// </summary>
    internal InMemorySnapshot Export(Action? whileLocked = null)
    {
        lock (_lock)
        {
            Dictionary<string, IReadOnlyList<JobHistoryEntry>> history = new Dictionary<string, IReadOnlyList<JobHistoryEntry>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<JobHistoryEntry>> entries in _history)
            {
                history[entries.Key] = entries.Value.ToArray();
            }

            List<LockSnapshot> locks = new List<LockSnapshot>();
            foreach (KeyValuePair<string, HeldLock> held in _locks)
            {
                locks.Add(new LockSnapshot(held.Key, held.Value.Owner, held.Value.ExpiresAt));
            }

            InMemorySnapshot snapshot = new InMemorySnapshot(
                _jobs.Values.ToArray(),
                history,
                _recurringJobs.Values.ToArray(),
                locks,
                _servers.Values.ToArray(),
                _batches.Values.ToArray(),
                _users.Values.ToArray());

            if (whileLocked is not null)
            {
                whileLocked();
            }

            return snapshot;
        }
    }

    /// <summary>
    /// Loads records into this storage, which must be empty, and rebuilds the indexes from the jobs.
    /// Nothing is reported to the change log: the records came from it.
    /// </summary>
    internal void Import(InMemorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_lock)
        {
            if (_jobs.Count > 0 || _recurringJobs.Count > 0 || _locks.Count > 0 || _servers.Count > 0 || _batches.Count > 0 || _users.Count > 0)
            {
                throw new InvalidOperationException("Records can only be imported into an empty storage.");
            }

            // Waiting jobs with the same due time are taken in creation order, as before the restart.
            List<JobRecord> jobs = snapshot.Jobs.ToList();
            jobs.Sort(CompareByCreation);
            foreach (JobRecord job in jobs)
            {
                _jobs[job.Id] = job;
                if (job.IdempotencyKey is not null)
                {
                    _jobIdsByIdempotencyKey[job.IdempotencyKey] = job.Id;
                }

                if (job.State.IsWaiting())
                {
                    AddWaitingJobWhileLocked(job);
                }
                else if (job.State == JobState.Processing)
                {
                    _processingJobIds.Add(job.Id);
                }
                else if (job.State == JobState.Awaiting)
                {
                    AddAwaitingJobWhileLocked(job);
                }
            }

            foreach (KeyValuePair<string, IReadOnlyList<JobHistoryEntry>> entries in snapshot.History)
            {
                _history[entries.Key] = entries.Value.ToList();
            }

            foreach (RecurringJobRecord record in snapshot.RecurringJobs)
            {
                _recurringJobs[record.Name] = record;
            }

            foreach (LockSnapshot held in snapshot.Locks)
            {
                _locks[held.Name] = new HeldLock(held.Owner, held.ExpiresAt);
            }

            foreach (ServerRecord server in snapshot.Servers)
            {
                _servers[server.Id] = server;
            }

            foreach (BatchRecord batch in snapshot.Batches)
            {
                _batches[batch.Id] = batch;
            }

            foreach (UserRecord user in snapshot.Users)
            {
                _users[user.NormalizedUserName] = user;
            }
        }
    }

    private static int CompareByCreation(JobRecord first, JobRecord second)
    {
        int byCreatedAt = first.CreatedAt.CompareTo(second.CreatedAt);
        if (byCreatedAt != 0)
        {
            return byCreatedAt;
        }

        return string.CompareOrdinal(first.Id, second.Id);
    }

    /// <summary>Removes a finished job from every index; it is in neither the waiting nor the processing index.</summary>
    private void DeleteJobWhileLocked(JobRecord job)
    {
        _jobs.Remove(job.Id);
        _history.Remove(job.Id);
        _awaitingJobIdsByParent.Remove(job.Id);
        _changeLog?.JobDeleted(job.Id);

        if (job.IdempotencyKey is not null
            && _jobIdsByIdempotencyKey.TryGetValue(job.IdempotencyKey, out string? keyOwner)
            && string.Equals(keyOwner, job.Id, StringComparison.Ordinal))
        {
            _jobIdsByIdempotencyKey.Remove(job.IdempotencyKey);
        }
    }

    private static int CompareByCompletedAt(JobRecord first, JobRecord second)
    {
        int byCompletedAt = Nullable.Compare(first.CompletedAt, second.CompletedAt);
        if (byCompletedAt != 0)
        {
            return byCompletedAt;
        }

        return string.CompareOrdinal(first.Id, second.Id);
    }

    private static bool Matches(JobRecord job, JobQuery query)
    {
        if (query.State.HasValue && job.State != query.State.Value)
        {
            return false;
        }

        if (query.Queue is not null && !string.Equals(job.Queue, query.Queue, StringComparison.Ordinal))
        {
            return false;
        }

        if (query.ParentJobId is not null && !string.Equals(job.ParentJobId, query.ParentJobId, StringComparison.Ordinal))
        {
            return false;
        }

        if (query.BatchId is not null && !string.Equals(job.BatchId, query.BatchId, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static int CompareNewestFirst(JobRecord first, JobRecord second)
    {
        int byCreatedAt = second.CreatedAt.CompareTo(first.CreatedAt);
        if (byCreatedAt != 0)
        {
            return byCreatedAt;
        }

        return string.CompareOrdinal(second.Id, first.Id);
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

    /// <summary>Ends, at <paramref name="now"/>, the unexpired leases that the given owners hold.</summary>
    private int ReleaseLeasesWhileLocked(HashSet<string> owners, DateTimeOffset now)
    {
        int released = 0;
        foreach (string jobId in _processingJobIds)
        {
            JobRecord job = _jobs[jobId];
            if (job.LeaseOwner is null || !owners.Contains(job.LeaseOwner))
            {
                continue;
            }

            if (job.LeaseExpiresAt <= now)
            {
                continue;
            }

            PutJobWhileLocked(job with { LeaseExpiresAt = now });
            released++;
        }

        return released;
    }

    private static bool IsOwnedBy(JobRecord job, string owner)
    {
        if (job.State != JobState.Processing)
        {
            return false;
        }

        return string.Equals(job.LeaseOwner, owner, StringComparison.Ordinal);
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

    private static JobRecord ApplyTransition(JobRecord job, JobTransition transition)
    {
        DateTimeOffset dueAt = job.DueAt;
        if (transition.DueAt.HasValue)
        {
            dueAt = transition.DueAt.Value;
        }

        int attempt = job.Attempt;
        if (transition.UndoAttempt)
        {
            attempt = job.Attempt - 1;
        }

        DateTimeOffset? completedAt = null;
        if (transition.NewState.IsTerminal())
        {
            completedAt = transition.Now;
        }

        JobError? lastError = job.LastError;
        if (transition.Error is not null)
        {
            lastError = transition.Error;
        }

        return job with
        {
            State = transition.NewState,
            DueAt = dueAt,
            Attempt = attempt,
            LeaseOwner = null,
            LeaseExpiresAt = null,
            CompletedAt = completedAt,
            LastError = lastError,
        };
    }

    private string CreateJobWhileLocked(JobRecord job)
    {
        ContinuationRules.ValidateNewJob(job);

        if (job.IdempotencyKey is not null)
        {
            if (_jobIdsByIdempotencyKey.TryGetValue(job.IdempotencyKey, out string? existingJobId))
            {
                return existingJobId;
            }
        }

        if (_jobs.ContainsKey(job.Id))
        {
            throw new InvalidOperationException($"A job with id '{job.Id}' already exists.");
        }

        // A continuation of a finished parent is decided now; otherwise it waits for the parent.
        string? reason = null;
        if (job.State == JobState.Awaiting)
        {
            ResolvedContinuation? resolved = ResolveNewContinuationWhileLocked(job);
            if (resolved is not null)
            {
                job = resolved.Job;
                reason = resolved.Reason;
            }
        }

        StoreNewJobWhileLocked(job, reason);
        return job.Id;
    }

    /// <summary>
    /// Returns the resolved continuation when its parent job or batch has already finished, or null when it must wait.
    /// </summary>
    private ResolvedContinuation? ResolveNewContinuationWhileLocked(JobRecord continuation)
    {
        if (continuation.ParentBatchId is not null)
        {
            if (!_batches.TryGetValue(continuation.ParentBatchId, out BatchRecord? batch))
            {
                throw new ArgumentException($"The parent batch '{continuation.ParentBatchId}' was not found.", nameof(continuation));
            }

            if (!batch.CompletedAt.HasValue)
            {
                return null;
            }

            return BatchRules.ResolveContinuation(continuation, batch, continuation.CreatedAt);
        }

        if (!_jobs.TryGetValue(continuation.ParentJobId!, out JobRecord? parent))
        {
            throw new ArgumentException($"The parent job '{continuation.ParentJobId}' was not found.", nameof(continuation));
        }

        if (!parent.State.IsTerminal())
        {
            return null;
        }

        return ContinuationRules.Resolve(continuation, parent.State, continuation.CreatedAt);
    }

    /// <summary>Stores a checked new job with its indexes and its first history entry.</summary>
    private void StoreNewJobWhileLocked(JobRecord job, string? reason)
    {
        PutJobWhileLocked(job);
        if (job.IdempotencyKey is not null)
        {
            _jobIdsByIdempotencyKey.Add(job.IdempotencyKey, job.Id);
        }

        if (job.State.IsWaiting())
        {
            AddWaitingJobWhileLocked(job);
        }
        else if (job.State == JobState.Awaiting)
        {
            AddAwaitingJobWhileLocked(job);
        }

        AddHistoryWhileLocked(job.Id, new JobHistoryEntry(job.CreatedAt, job.State, Reason: reason));
    }

    private void AddAwaitingJobWhileLocked(JobRecord job)
    {
        if (job.ParentBatchId is not null)
        {
            AddToIndex(_awaitingJobIdsByParentBatch, job.ParentBatchId, job.Id);
        }
        else
        {
            AddToIndex(_awaitingJobIdsByParent, job.ParentJobId!, job.Id);
        }
    }

    private static void AddToIndex(Dictionary<string, List<string>> index, string parentId, string jobId)
    {
        if (!index.TryGetValue(parentId, out List<string>? children))
        {
            children = new List<string>();
            index.Add(parentId, children);
        }

        children.Add(jobId);
    }

    /// <summary>
    /// Counts a finished job of a batch. When it completes the batch, enqueues or cancels the batch's continuations;
    /// a cancelled continuation is a finished parent, so its own continuations are resolved too.
    /// </summary>
    private void CountFinishedBatchJobWhileLocked(JobRecord job, DateTimeOffset now)
    {
        if (job.BatchId is null || !_batches.TryGetValue(job.BatchId, out BatchRecord? batch))
        {
            return;
        }

        BatchRecord counted = BatchRules.RecordFinishedJob(batch, job.State, now);
        if (counted == batch)
        {
            return;
        }

        PutBatchWhileLocked(counted);
        if (!counted.CompletedAt.HasValue)
        {
            return;
        }

        if (!_awaitingJobIdsByParentBatch.Remove(counted.Id, out List<string>? children))
        {
            return;
        }

        foreach (string childId in children)
        {
            ResolvedContinuation resolved = BatchRules.ResolveContinuation(_jobs[childId], counted, now);
            PutJobWhileLocked(resolved.Job);
            AddHistoryWhileLocked(childId, new JobHistoryEntry(now, resolved.Job.State, Reason: resolved.Reason));

            if (resolved.Job.State == JobState.Enqueued)
            {
                AddWaitingJobWhileLocked(resolved.Job);
            }
            else
            {
                ResolveContinuationsWhileLocked(childId, resolved.Job.State, now);
            }
        }
    }

    private static int CompareBatchesNewestFirst(BatchRecord first, BatchRecord second)
    {
        int byCreatedAt = second.CreatedAt.CompareTo(first.CreatedAt);
        if (byCreatedAt != 0)
        {
            return byCreatedAt;
        }

        return string.CompareOrdinal(second.Id, first.Id);
    }

    private static int CompareBatchesByCompletedAt(BatchRecord first, BatchRecord second)
    {
        int byCompletedAt = Nullable.Compare(first.CompletedAt, second.CompletedAt);
        if (byCompletedAt != 0)
        {
            return byCompletedAt;
        }

        return string.CompareOrdinal(first.Id, second.Id);
    }

    /// <summary>
    /// Enqueues or cancels the continuations of a job that just finished. A cancelled continuation
    /// is a finished parent too, so its own continuations are resolved the same way.
    /// </summary>
    private void ResolveContinuationsWhileLocked(string parentJobId, JobState parentState, DateTimeOffset now)
    {
        Queue<FinishedJob> finishedParents = new Queue<FinishedJob>();
        finishedParents.Enqueue(new FinishedJob(parentJobId, parentState));

        while (finishedParents.Count > 0)
        {
            FinishedJob finished = finishedParents.Dequeue();
            if (!_awaitingJobIdsByParent.Remove(finished.JobId, out List<string>? children))
            {
                continue;
            }

            foreach (string childId in children)
            {
                ResolvedContinuation resolved = ContinuationRules.Resolve(_jobs[childId], finished.State, now);
                PutJobWhileLocked(resolved.Job);
                AddHistoryWhileLocked(childId, new JobHistoryEntry(now, resolved.Job.State, Reason: resolved.Reason));

                if (resolved.Job.State == JobState.Enqueued)
                {
                    AddWaitingJobWhileLocked(resolved.Job);
                }
                else
                {
                    finishedParents.Enqueue(new FinishedJob(childId, resolved.Job.State));
                }
            }
        }
    }

    private List<string> FindExpiredLeasesWhileLocked(AcquireRequest request)
    {
        List<string> expired = new List<string>();
        foreach (string jobId in _processingJobIds)
        {
            JobRecord job = _jobs[jobId];
            if (job.LeaseExpiresAt > request.Now)
            {
                continue;
            }

            if (!request.Queues.Contains(job.Queue))
            {
                continue;
            }

            expired.Add(jobId);
        }

        return expired;
    }

    /// <summary>
    /// Removes the waiting job with the earliest due time across the requested queues from the index
    /// and returns its id, or returns null when no job is due.
    /// </summary>
    private string? TakeNextDueJobIdWhileLocked(AcquireRequest request)
    {
        SortedSet<WaitingJob>? earliestQueue = null;
        WaitingJob? earliestJob = null;

        foreach (string queue in request.Queues)
        {
            if (!_waitingJobsByQueue.TryGetValue(queue, out SortedSet<WaitingJob>? waitingJobs))
            {
                continue;
            }

            if (waitingJobs.Count == 0)
            {
                continue;
            }

            WaitingJob first = waitingJobs.Min!; // Not null: the set is not empty.
            if (first.DueAt > request.Now)
            {
                continue;
            }

            if (earliestJob is null || first.CompareTo(earliestJob) < 0)
            {
                earliestQueue = waitingJobs;
                earliestJob = first;
            }
        }

        if (earliestQueue is null || earliestJob is null)
        {
            return null;
        }

        earliestQueue.Remove(earliestJob);
        return earliestJob.JobId;
    }

    private JobRecord TakeJobWhileLocked(JobRecord job, AcquireRequest request, string? reason)
    {
        JobRecord taken = job with
        {
            State = JobState.Processing,
            Attempt = job.Attempt + 1,
            LeaseOwner = request.Owner,
            LeaseExpiresAt = request.Now + request.LeaseDuration,
        };

        PutJobWhileLocked(taken);
        _processingJobIds.Add(job.Id);
        AddHistoryWhileLocked(job.Id, new JobHistoryEntry(request.Now, JobState.Processing, request.Owner, reason));
        return taken;
    }

    private void AddWaitingJobWhileLocked(JobRecord job)
    {
        if (!_waitingJobsByQueue.TryGetValue(job.Queue, out SortedSet<WaitingJob>? waitingJobs))
        {
            waitingJobs = new SortedSet<WaitingJob>();
            _waitingJobsByQueue.Add(job.Queue, waitingJobs);
        }

        _waitingSequence++;
        waitingJobs.Add(new WaitingJob(job.DueAt, _waitingSequence, job.Id));
    }

    private void AddHistoryWhileLocked(string jobId, JobHistoryEntry entry)
    {
        if (!_history.TryGetValue(jobId, out List<JobHistoryEntry>? entries))
        {
            entries = new List<JobHistoryEntry>();
            _history.Add(jobId, entries);
        }

        entries.Add(entry);
        _changeLog?.HistoryAdded(jobId, entry);
    }

    private void PutJobWhileLocked(JobRecord job)
    {
        _jobs[job.Id] = job;
        _changeLog?.JobChanged(job);
    }

    private void PutRecurringJobWhileLocked(RecurringJobRecord record)
    {
        _recurringJobs[record.Name] = record;
        _changeLog?.RecurringJobChanged(record);
    }

    private void PutLockWhileLocked(string name, HeldLock held)
    {
        _locks[name] = held;
        _changeLog?.LockChanged(new LockSnapshot(name, held.Owner, held.ExpiresAt));
    }

    private void RemoveLockWhileLocked(string name)
    {
        _locks.Remove(name);
        _changeLog?.LockRemoved(name);
    }

    private void PutServerWhileLocked(ServerRecord server)
    {
        _servers[server.Id] = server;
        _changeLog?.ServerChanged(server);
    }

    private void RemoveServerWhileLocked(string serverId)
    {
        if (_servers.Remove(serverId))
        {
            _changeLog?.ServerRemoved(serverId);
        }
    }

    private void PutBatchWhileLocked(BatchRecord batch)
    {
        _batches[batch.Id] = batch;
        _changeLog?.BatchChanged(batch);
    }

    private void RemoveBatchWhileLocked(string batchId)
    {
        _batches.Remove(batchId);
        _changeLog?.BatchDeleted(batchId);
    }

    private void PutUserWhileLocked(UserRecord user)
    {
        _users[user.NormalizedUserName] = user;
        _changeLog?.UserChanged(user);
    }

    /// <summary>A job in the waiting index, ordered by due time, then by insertion order.</summary>
    private sealed class WaitingJob : IComparable<WaitingJob>
    {
        public WaitingJob(DateTimeOffset dueAt, long sequence, string jobId)
        {
            DueAt = dueAt;
            Sequence = sequence;
            JobId = jobId;
        }

        public DateTimeOffset DueAt { get; }

        public long Sequence { get; }

        public string JobId { get; }

        public int CompareTo(WaitingJob? other)
        {
            if (other is null)
            {
                return 1;
            }

            int byDueAt = DueAt.CompareTo(other.DueAt);
            if (byDueAt != 0)
            {
                return byDueAt;
            }

            return Sequence.CompareTo(other.Sequence);
        }
    }

    /// <summary>A lock taken with <see cref="TryAcquireLockAsync"/>.</summary>
    private sealed record HeldLock(string Owner, DateTimeOffset ExpiresAt);

    /// <summary>A job that just finished, whose continuations are still to be resolved.</summary>
    private sealed record FinishedJob(string JobId, JobState State);
}
