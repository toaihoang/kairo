namespace Kairo.Storage;

/// <summary>
/// Parameters of <see cref="IJobStorage.ListJobsAsync"/>. Every filter that is set must match;
/// the jobs come newest first (by <see cref="JobRecord.CreatedAt"/>, then by id, both descending).
/// </summary>
public sealed record JobQuery
{
    /// <summary>The largest <see cref="Limit"/> a query can ask for.</summary>
    public const int MaxLimit = 500;

    /// <summary>Only the jobs in this state.</summary>
    public JobState? State { get; init; }

    /// <summary>Only the jobs in this queue.</summary>
    public string? Queue { get; init; }

    /// <summary>Only the continuations of this job.</summary>
    public string? ParentJobId { get; init; }

    /// <summary>Only the jobs of this batch, without its continuations.</summary>
    public string? BatchId { get; init; }

    /// <summary>The number of matching jobs to skip.</summary>
    public int Offset { get; init; }

    /// <summary>The maximum number of jobs to return, from 1 to <see cref="MaxLimit"/>.</summary>
    public int Limit { get; init; } = 50;

    /// <summary>Throws when <see cref="Offset"/> or <see cref="Limit"/> is out of range.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Limit, MaxLimit);
    }
}

/// <summary>The number of jobs in one queue and state, from <see cref="IJobStorage.CountJobsAsync"/>.</summary>
public sealed record JobCount(string Queue, JobState State, long Count);
