namespace Kairo.Storage;

/// <summary>
/// A batch of jobs (see <see cref="IJobClient.StartBatchAsync"/>) and how many of them have finished. The storage
/// updates the counts in the same atomic operation that finishes a job of the batch.
/// </summary>
public sealed record BatchRecord
{
    /// <summary>The unique id of the batch.</summary>
    public required string Id { get; init; }

    /// <summary>When the batch was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The number of jobs in the batch, from 1 to <see cref="BatchRules.MaxJobCount"/>.</summary>
    public required int JobCount { get; init; }

    /// <summary>The jobs of the batch that succeeded.</summary>
    public int SucceededCount { get; init; }

    /// <summary>The jobs of the batch that finished without succeeding: dead-lettered or cancelled.</summary>
    public int FailedCount { get; init; }

    /// <summary>When the last job of the batch finished; <see langword="null"/> while jobs are left.</summary>
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>
/// Parameters of <see cref="IJobStorage.ListBatchesAsync"/>. The batches come newest first
/// (by <see cref="BatchRecord.CreatedAt"/>, then by id, both descending).
/// </summary>
public sealed record BatchQuery
{
    /// <summary>The largest <see cref="Limit"/> a query can ask for.</summary>
    public const int MaxLimit = 500;

    /// <summary>The number of batches to skip.</summary>
    public int Offset { get; init; }

    /// <summary>The maximum number of batches to return, from 1 to <see cref="MaxLimit"/>.</summary>
    public int Limit { get; init; } = 50;

    /// <summary>Throws when <see cref="Offset"/> or <see cref="Limit"/> is out of range.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Limit, MaxLimit);
    }
}
