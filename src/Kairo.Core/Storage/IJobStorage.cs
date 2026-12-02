namespace Kairo.Storage;

/// <summary>
/// Persists jobs and recurring jobs. Every storage provider implements this contract,
/// and every method must be atomic.
/// </summary>
/// <remarks>
/// Ownership of a job is a lease: <see cref="AcquireAsync"/> gives a worker a job until
/// <see cref="JobRecord.LeaseExpiresAt"/>. The worker extends the lease with <see cref="RenewLeasesAsync"/>.
/// When the lease expires (the worker crashed or hung), the job can be acquired again by any worker.
/// </remarks>
public interface IJobStorage
{
    /// <summary>
    /// Stores a new job in the <see cref="JobState.Scheduled"/> or <see cref="JobState.Enqueued"/> state,
    /// or a continuation in the <see cref="JobState.Awaiting"/> state with <see cref="JobRecord.ParentJobId"/>
    /// or <see cref="JobRecord.ParentBatchId"/>.
    /// When <see cref="JobRecord.IdempotencyKey"/> matches an existing job, nothing is stored
    /// and the existing job's id is returned.
    /// </summary>
    /// <remarks>
    /// A continuation whose parent has already finished is resolved at once with
    /// <see cref="ContinuationRules.Resolve"/> (at <see cref="JobRecord.CreatedAt"/>). Checking the parent and
    /// storing the continuation must be atomic with the parent's <see cref="TransitionAsync"/>, so that a
    /// continuation is never left awaiting a parent that has finished.
    /// A continuation of a batch that has completed is resolved at once with <see cref="BatchRules.ResolveContinuation"/>,
    /// atomically with the transition that completes the batch in the same way.
    /// Throws <see cref="ArgumentException"/> when the parent job or batch does not exist.
    /// </remarks>
    Task<string> CreateAsync(JobRecord job, CancellationToken cancellationToken);

    /// <summary>
    /// Takes up to <see cref="AcquireRequest.MaxCount"/> jobs that are due (or whose lease expired),
    /// oldest due time first, and moves them to <see cref="JobState.Processing"/>, owned by
    /// <see cref="AcquireRequest.Owner"/>. Each acquired job's <see cref="JobRecord.Attempt"/> is increased by one.
    /// A job is never returned to two owners with overlapping leases.
    /// </summary>
    Task<IReadOnlyList<JobRecord>> AcquireAsync(AcquireRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Extends the lease of the given jobs that <paramref name="owner"/> still owns,
    /// and returns the ids of those jobs. A missing id means the lease was lost.
    /// </summary>
    Task<IReadOnlyCollection<string>> RenewLeasesAsync(
        string owner,
        IReadOnlyCollection<string> jobIds,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves a <see cref="JobState.Processing"/> job to its next state and clears the lease.
    /// Returns false, and changes nothing, when <see cref="JobTransition.Owner"/> no longer owns the job.
    /// </summary>
    /// <remarks>
    /// When the new state is terminal, the job's awaiting continuations are resolved in the same atomic
    /// operation with <see cref="ContinuationRules.Resolve"/> (at <see cref="JobTransition.Now"/>), and a
    /// cancelled continuation resolves its own continuations the same way, as a parent that was cancelled.
    /// When the job belongs to a batch, the same operation counts it with <see cref="BatchRules.RecordFinishedJob"/>;
    /// when that completes the batch, the batch's awaiting continuations are resolved with
    /// <see cref="BatchRules.ResolveContinuation"/>, and cancelled ones resolve their own continuations as above.
    /// </remarks>
    Task<bool> TransitionAsync(JobTransition transition, CancellationToken cancellationToken);

    /// <summary>Returns the job with this id, or <see langword="null"/> when there is none.</summary>
    Task<JobRecord?> GetAsync(string jobId, CancellationToken cancellationToken);

    /// <summary>Returns the state changes of a job, oldest first.</summary>
    Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(string jobId, CancellationToken cancellationToken);

    /// <summary>Returns the recurring job with this name, or <see langword="null"/> when there is none.</summary>
    Task<RecurringJobRecord?> GetRecurringAsync(string name, CancellationToken cancellationToken);

    /// <summary>Returns every stored recurring job, of every application on the storage.</summary>
    Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a recurring job, matched by <see cref="RecurringJobRecord.Name"/>.</summary>
    Task SaveRecurringAsync(RecurringJobRecord record, CancellationToken cancellationToken);

    /// <summary>
    /// Compare-and-set for one tick of a recurring job: when its <see cref="RecurringJobRecord.NextRunAt"/>
    /// still equals <see cref="RecurringAdvance.ExpectedNextRunAt"/>, creates the occurrence jobs
    /// (skipping any whose idempotency key exists) and moves <c>NextRunAt</c> forward.
    /// Returns false, and changes nothing, when another scheduler advanced it first.
    /// </summary>
    Task<bool> TryAdvanceRecurringAsync(RecurringAdvance advance, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the lock <paramref name="name"/> for <paramref name="owner"/> until <paramref name="expiresAt"/>,
    /// when it is free, expired (its expiry is at or before <paramref name="now"/>), or already held by
    /// <paramref name="owner"/>, which extends it. Returns false, and changes nothing, when another owner holds it.
    /// </summary>
    /// <remarks>Servers use it to elect a leader. Of many owners trying at once, exactly one succeeds.</remarks>
    Task<bool> TryAcquireLockAsync(string name, string owner, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>Frees the lock <paramref name="name"/> when <paramref name="owner"/> holds it; otherwise does nothing.</summary>
    Task ReleaseLockAsync(string name, string owner, CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a server in the registry, matched by <see cref="ServerRecord.Id"/>.</summary>
    Task HeartbeatAsync(ServerRecord server, CancellationToken cancellationToken);

    /// <summary>Returns the registered servers, ordered by id.</summary>
    Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken cancellationToken);

    /// <summary>Removes a server from the registry, for example when it stops.</summary>
    Task RemoveServerAsync(string serverId, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the servers whose <see cref="ServerRecord.HeartbeatAt"/> is before <paramref name="heartbeatBefore"/>,
    /// and ends the leases of their processing jobs at <paramref name="now"/>, so other workers can take those
    /// jobs at once instead of waiting for the leases to expire.
    /// </summary>
    Task<DeadServerCleanup> RemoveDeadServersAsync(DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Returns the owner of the lock <paramref name="name"/>, or null when it is free or expired at <paramref name="now"/>.</summary>
    Task<string?> GetLockOwnerAsync(string name, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Counts the jobs per queue and state: one entry for every queue and state that has jobs,
    /// ordered by queue, then by state.
    /// </summary>
    Task<IReadOnlyList<JobCount>> CountJobsAsync(CancellationToken cancellationToken);

    /// <summary>Returns one page of the jobs that match <paramref name="query"/>, newest first.</summary>
    Task<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes up to <paramref name="maxCount"/> jobs in the terminal <paramref name="state"/> whose
    /// <see cref="JobRecord.CompletedAt"/> is before <paramref name="completedBefore"/>, oldest first, with their
    /// history, and returns how many it deleted. The idempotency keys of deleted jobs can be used again.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="state"/> is not terminal.</exception>
    Task<int> DeleteFinishedJobsAsync(JobState state, DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a <see cref="JobState.DeadLettered"/> or <see cref="JobState.Cancelled"/> job again: moves it to
    /// <see cref="JobState.Enqueued"/>, due at <paramref name="now"/>, with no attempts used and no completion time,
    /// and records <paramref name="reason"/> in its history. The last error is kept. Returns false, and changes
    /// nothing, when the job does not exist or is in another state.
    /// </summary>
    /// <remarks>
    /// Continuations that the job already resolved stay as they are. When the job belongs to a batch, the same
    /// operation uncounts it with <see cref="BatchRules.RecordRequeuedJob"/>.
    /// </remarks>
    Task<bool> RequeueAsync(string jobId, DateTimeOffset now, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// Pauses or resumes a recurring job, changing only <see cref="RecurringJobRecord.IsPaused"/> and
    /// <see cref="RecurringJobRecord.UpdatedAt"/>. Returns false when the recurring job does not exist.
    /// </summary>
    Task<bool> SetRecurringPausedAsync(string name, bool isPaused, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a new batch with its jobs in one atomic operation: afterwards either all of them exist, or none.
    /// Checks them with <see cref="BatchRules.ValidateNewBatch"/> first.
    /// </summary>
    Task CreateBatchAsync(BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken);

    /// <summary>Returns the batch with this id, or <see langword="null"/> when there is none.</summary>
    Task<BatchRecord?> GetBatchAsync(string batchId, CancellationToken cancellationToken);

    /// <summary>Returns one page of the batches, newest first.</summary>
    Task<IReadOnlyList<BatchRecord>> ListBatchesAsync(BatchQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes up to <paramref name="maxCount"/> completed batches whose <see cref="BatchRecord.CompletedAt"/> is
    /// before <paramref name="completedBefore"/>, oldest first, and returns how many it deleted. Their jobs are kept;
    /// they are deleted by their own retention.
    /// </summary>
    Task<int> DeleteFinishedBatchesAsync(DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken);
}
