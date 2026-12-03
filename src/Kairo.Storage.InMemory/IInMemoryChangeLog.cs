namespace Kairo.Storage.InMemory;

/// <summary>
/// Receives every change to the records of an <see cref="InMemoryJobStorage"/>, in order. The storage calls
/// it while holding its lock, so implementations must be quick and must not call back into the storage.
/// </summary>
internal interface IInMemoryChangeLog
{
    void JobChanged(JobRecord job);

    /// <summary>A finished job and its history were deleted.</summary>
    void JobDeleted(string jobId);

    void HistoryAdded(string jobId, JobHistoryEntry entry);

    void RecurringJobChanged(RecurringJobRecord record);

    void LockChanged(LockSnapshot heldLock);

    void LockRemoved(string name);

    void ServerChanged(ServerRecord server);

    void ServerRemoved(string serverId);

    void BatchChanged(BatchRecord batch);

    /// <summary>A completed batch was deleted; its jobs are kept.</summary>
    void BatchDeleted(string batchId);

    void UserChanged(UserRecord user);

    void UserDeleted(string normalizedUserName);
}

/// <summary>A lock taken with <see cref="IJobStorage.TryAcquireLockAsync"/>.</summary>
internal sealed record LockSnapshot(string Name, string Owner, DateTimeOffset ExpiresAt);

/// <summary>Every stored record of an <see cref="InMemoryJobStorage"/>; the indexes follow from the jobs.</summary>
internal sealed record InMemorySnapshot(
    IReadOnlyList<JobRecord> Jobs,
    IReadOnlyDictionary<string, IReadOnlyList<JobHistoryEntry>> History,
    IReadOnlyList<RecurringJobRecord> RecurringJobs,
    IReadOnlyList<LockSnapshot> Locks,
    IReadOnlyList<ServerRecord> Servers,
    IReadOnlyList<BatchRecord> Batches,
    IReadOnlyList<UserRecord> Users);
