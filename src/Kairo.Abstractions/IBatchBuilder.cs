namespace Kairo;

/// <summary>
/// Collects the jobs of a batch in <see cref="IJobClient.StartBatchAsync"/>. Nothing is stored until the
/// callback returns; then every job of the batch is stored at once, or none is.
/// </summary>
/// <remarks>
/// Jobs of a batch cannot have an idempotency key: a key that matched an existing job would leave the batch
/// one job short. A batch has at least one job and at most 1,000.
/// </remarks>
public interface IBatchBuilder
{
    /// <summary>Adds a job that runs as soon as a worker is free. Returns its id.</summary>
    string Enqueue<TJob>(EnqueueOptions? options = null)
        where TJob : IJob;

    /// <summary>Adds a job with a payload that runs as soon as a worker is free. Returns its id.</summary>
    string Enqueue<TJob, TPayload>(TPayload payload, EnqueueOptions? options = null)
        where TJob : IJob<TPayload>;

    /// <summary>Adds a job that runs at <paramref name="runAt"/>. Returns its id.</summary>
    string Schedule<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null)
        where TJob : IJob;

    /// <summary>Adds a job with a payload that runs at <paramref name="runAt"/>. Returns its id.</summary>
    string Schedule<TJob, TPayload>(TPayload payload, DateTimeOffset runAt, EnqueueOptions? options = null)
        where TJob : IJob<TPayload>;

    /// <summary>Adds a job that runs after <paramref name="delay"/>. Returns its id.</summary>
    string Schedule<TJob>(TimeSpan delay, EnqueueOptions? options = null)
        where TJob : IJob;

    /// <summary>Adds a job with a payload that runs after <paramref name="delay"/>. Returns its id.</summary>
    string Schedule<TJob, TPayload>(TPayload payload, TimeSpan delay, EnqueueOptions? options = null)
        where TJob : IJob<TPayload>;
}
