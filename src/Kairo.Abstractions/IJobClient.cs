namespace Kairo;

/// <summary>
/// Creates jobs. Every method returns the id of the created job, or of the existing job
/// when <see cref="EnqueueOptions.IdempotencyKey"/> matches one.
/// </summary>
public interface IJobClient
{
    /// <summary>Creates a job that runs as soon as a worker is free.</summary>
    Task<string> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <summary>Creates a job with a payload that runs as soon as a worker is free.</summary>
    Task<string> EnqueueAsync<TJob, TPayload>(TPayload payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>;

    /// <summary>Creates a job that runs at <paramref name="runAt"/>. A time in the past runs it now.</summary>
    Task<string> ScheduleAsync<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <summary>Creates a job with a payload that runs at <paramref name="runAt"/>. A time in the past runs it now.</summary>
    Task<string> ScheduleAsync<TJob, TPayload>(TPayload payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>;

    /// <summary>Creates a job that runs after <paramref name="delay"/>.</summary>
    Task<string> ScheduleAsync<TJob>(TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <summary>Creates a job with a payload that runs after <paramref name="delay"/>.</summary>
    Task<string> ScheduleAsync<TJob, TPayload>(TPayload payload, TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>;

    /// <summary>
    /// Creates a continuation: a job that waits until the job <paramref name="parentJobId"/> finishes,
    /// then runs when <paramref name="continueWhen"/> matches how it finished, and is cancelled otherwise.
    /// When the parent has already finished, this is decided at once. The parent may itself be a continuation.
    /// </summary>
    /// <exception cref="ArgumentException">No job with id <paramref name="parentJobId"/> exists.</exception>
    Task<string> ContinueWithAsync<TJob>(string parentJobId, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <summary>Creates a continuation with a payload; see <see cref="ContinueWithAsync{TJob}"/>.</summary>
    /// <exception cref="ArgumentException">No job with id <paramref name="parentJobId"/> exists.</exception>
    Task<string> ContinueWithAsync<TJob, TPayload>(string parentJobId, TPayload payload, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>;

    /// <summary>
    /// Creates a batch: the jobs that <paramref name="addJobs"/> adds are stored together, all or none, and the batch
    /// finishes when every one of them has finished. Returns the batch id, for
    /// <see cref="ContinueBatchWithAsync{TJob}"/>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="addJobs"/> adds no job, more than 1,000 jobs, or a job with an idempotency key.
    /// </exception>
    Task<string> StartBatchAsync(Action<IBatchBuilder> addJobs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a continuation of a batch: a job that waits until every job of the batch <paramref name="batchId"/>
    /// has finished. <see cref="ContinueWhen.Succeeded"/> runs it when all of them succeeded,
    /// <see cref="ContinueWhen.DeadLettered"/> when at least one did not, and <see cref="ContinueWhen.Finished"/>
    /// always; otherwise it is cancelled. When the batch has already finished, this is decided at once.
    /// </summary>
    /// <exception cref="ArgumentException">No batch with id <paramref name="batchId"/> exists.</exception>
    Task<string> ContinueBatchWithAsync<TJob>(string batchId, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob;

    /// <summary>Creates a continuation of a batch with a payload; see <see cref="ContinueBatchWithAsync{TJob}"/>.</summary>
    /// <exception cref="ArgumentException">No batch with id <paramref name="batchId"/> exists.</exception>
    Task<string> ContinueBatchWithAsync<TJob, TPayload>(string batchId, TPayload payload, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>;

    /// <summary>
    /// Runs a dead-lettered or cancelled job again, from its first attempt. <paramref name="reason"/> goes into
    /// the job's history, for example who requeued it. Returns false when the job does not exist or is in another
    /// state. Continuations that the job already resolved are not run again.
    /// </summary>
    Task<bool> RequeueAsync(string jobId, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a recurring job of this application now, as an extra occurrence; its schedule does not change.
    /// Returns the id of the new job.
    /// </summary>
    /// <exception cref="ArgumentException">This application registers no recurring job named <paramref name="name"/>.</exception>
    /// <exception cref="InvalidOperationException">The recurring job is not stored yet; a running server stores it at startup.</exception>
    Task<string> TriggerRecurringJobAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops creating occurrences of a recurring job until it is resumed. The pause is kept across restarts, until
    /// the job's schedule changes. Returns false when no recurring job has this name.
    /// </summary>
    Task<bool> PauseRecurringJobAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates occurrences of a paused recurring job again; occurrences missed while it was paused follow its
    /// misfire policy. Returns false when no recurring job has this name.
    /// </summary>
    Task<bool> ResumeRecurringJobAsync(string name, CancellationToken cancellationToken = default);
}
