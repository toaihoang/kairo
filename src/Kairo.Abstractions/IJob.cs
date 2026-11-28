namespace Kairo;

/// <summary>
/// A background job without a payload. Kairo creates the job from dependency injection,
/// in a new scope for every run.
/// </summary>
/// <remarks>
/// Delivery is at-least-once: a job can run again after a crash or a lost lease,
/// so the work it does should be idempotent.
/// </remarks>
public interface IJob
{
    /// <summary>Runs the job once. An exception fails the attempt: the job is retried while attempts remain, then dead-lettered.</summary>
    /// <param name="context">This run: the job id, the attempt and more.</param>
    /// <param name="cancellationToken">Cancelled when the job times out, when another worker took over its lease, or when the server stops waiting for it at shutdown.</param>
    Task ExecuteAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>
/// A background job that receives a payload. The payload is stored as JSON.
/// </summary>
/// <typeparam name="TPayload">The payload type. It must be serializable with System.Text.Json.</typeparam>
public interface IJob<in TPayload>
{
    /// <summary>Runs the job once. An exception fails the attempt: the job is retried while attempts remain, then dead-lettered.</summary>
    /// <param name="payload">The payload the job was created with.</param>
    /// <param name="context">This run: the job id, the attempt and more.</param>
    /// <param name="cancellationToken">Cancelled when the job times out, when another worker took over its lease, or when the server stops waiting for it at shutdown.</param>
    Task ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken);
}
