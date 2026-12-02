namespace Kairo;

/// <summary>
/// Information about the current run of a job.
/// </summary>
public sealed class JobContext
{
    /// <summary>The id of the job.</summary>
    public required string JobId { get; init; }

    /// <summary>The name the job is registered under.</summary>
    public required string JobName { get; init; }

    /// <summary>The queue the job was taken from.</summary>
    public required string Queue { get; init; }

    /// <summary>The 1-based number of this attempt.</summary>
    public required int Attempt { get; init; }

    /// <summary>The number of attempts the job gets before it is dead-lettered.</summary>
    public required int MaxAttempts { get; init; }

    /// <summary>The time this run was planned for.</summary>
    public required DateTimeOffset ScheduledAt { get; init; }

    /// <summary>The recurring job that created this job, or <see langword="null"/>.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>For a continuation, the job it continued after; otherwise <see langword="null"/>.</summary>
    public string? ParentJobId { get; init; }

    /// <summary>The batch this job belongs to (see <see cref="IJobClient.StartBatchAsync"/>), or <see langword="null"/>.</summary>
    public string? BatchId { get; init; }

    /// <summary>For a continuation of a batch, the batch it continued after; otherwise <see langword="null"/>.</summary>
    public string? ParentBatchId { get; init; }

    /// <summary>True when a failure of this attempt will not be retried.</summary>
    public bool IsLastAttempt => Attempt >= MaxAttempts;
}
