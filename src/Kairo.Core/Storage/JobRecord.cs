namespace Kairo.Storage;

/// <summary>
/// A stored job. Immutable: storage providers return new instances for every change.
/// </summary>
public sealed record JobRecord
{
    /// <summary>The unique id of the job.</summary>
    public required string Id { get; init; }

    /// <summary>The registered job name, used to find the job type when it runs.</summary>
    public required string Name { get; init; }

    /// <summary>The queue the job waits in.</summary>
    public required string Queue { get; init; }

    /// <summary>The payload as JSON, or <see langword="null"/> for jobs without a payload.</summary>
    public string? Payload { get; init; }

    /// <summary>Where the job is in its life cycle.</summary>
    public required JobState State { get; init; }

    /// <summary>When the job was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The earliest time the job may run.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>The number of attempts started so far.</summary>
    public int Attempt { get; init; }

    /// <summary>The number of attempts before the job is dead-lettered.</summary>
    public required int MaxAttempts { get; init; }

    /// <summary>The key that keeps a second job from being created; see <see cref="EnqueueOptions.IdempotencyKey"/>.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The recurring job that created this job, or <see langword="null"/>.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>The worker that owns the job while it is processing.</summary>
    public string? LeaseOwner { get; init; }

    /// <summary>When the owner's lease ends, unless it is renewed.</summary>
    public DateTimeOffset? LeaseExpiresAt { get; init; }

    /// <summary>When the job succeeded, was dead-lettered or was cancelled.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>The error of the latest failed attempt.</summary>
    public JobError? LastError { get; init; }

    /// <summary>
    /// For a continuation of a job, the job it waits for. A job created in <see cref="JobState.Awaiting"/> has
    /// exactly one of this and <see cref="ParentBatchId"/>.
    /// </summary>
    public string? ParentJobId { get; init; }

    /// <summary>For a continuation, how the parent job or batch must finish for this job to run.</summary>
    public ContinueWhen ContinueWhen { get; init; }

    /// <summary>The batch this job belongs to; set only by <see cref="IJobStorage.CreateBatchAsync"/>.</summary>
    public string? BatchId { get; init; }

    /// <summary>For a continuation of a batch, the batch it waits for (see <see cref="ParentJobId"/>).</summary>
    public string? ParentBatchId { get; init; }

    /// <summary>
    /// The W3C traceparent of the code that created the job, so every run continues that trace.
    /// <see langword="null"/> when the job was created outside a trace.
    /// </summary>
    public string? TraceParent { get; init; }

    /// <summary>The W3C tracestate that goes with <see cref="TraceParent"/>.</summary>
    public string? TraceState { get; init; }
}
