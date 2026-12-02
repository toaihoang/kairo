using System.Globalization;

namespace Kairo.Storage;

/// <summary>
/// How a batch counts its finished jobs and what happens to its continuations. Storage providers use these
/// rules, and these history reasons, so that every provider behaves the same.
/// </summary>
public static class BatchRules
{
    /// <summary>The largest number of jobs in one batch.</summary>
    public const int MaxJobCount = 1000;

    /// <summary>
    /// Checks a new batch and its jobs: no finished jobs counted yet, from 1 to <see cref="MaxJobCount"/> jobs,
    /// each <see cref="JobState.Scheduled"/> or <see cref="JobState.Enqueued"/>, with this batch's id, and with no
    /// parent and no idempotency key.
    /// </summary>
    public static void ValidateNewBatch(BatchRecord batch, IReadOnlyList<JobRecord> jobs)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentException.ThrowIfNullOrEmpty(batch.Id);

        if (jobs.Count == 0)
        {
            throw new ArgumentException("A batch needs at least one job.", nameof(jobs));
        }

        if (jobs.Count > MaxJobCount)
        {
            throw new ArgumentException($"A batch has at most {MaxJobCount} jobs, not {jobs.Count}.", nameof(jobs));
        }

        if (batch.JobCount != jobs.Count)
        {
            throw new ArgumentException($"The batch counts {batch.JobCount} jobs, but {jobs.Count} were given.", nameof(batch));
        }

        if (batch.SucceededCount != 0 || batch.FailedCount != 0 || batch.CompletedAt.HasValue)
        {
            throw new ArgumentException("A new batch has no finished jobs.", nameof(batch));
        }

        foreach (JobRecord job in jobs)
        {
            ValidateNewJob(batch, job);
        }
    }

    /// <summary>
    /// Counts a job of <paramref name="batch"/> that just finished in <paramref name="jobState"/>, and completes the
    /// batch at <paramref name="now"/> when it was the last one. A completed batch does not change: a job that was
    /// requeued after its batch completed is not counted again.
    /// </summary>
    public static BatchRecord RecordFinishedJob(BatchRecord batch, JobState jobState, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (!jobState.IsTerminal())
        {
            throw new ArgumentException($"A job in {jobState} has not finished.", nameof(jobState));
        }

        if (batch.CompletedAt.HasValue)
        {
            return batch;
        }

        BatchRecord counted;
        if (jobState == JobState.Succeeded)
        {
            counted = batch with { SucceededCount = batch.SucceededCount + 1 };
        }
        else
        {
            counted = batch with { FailedCount = batch.FailedCount + 1 };
        }

        if (counted.SucceededCount + counted.FailedCount >= counted.JobCount)
        {
            counted = counted with { CompletedAt = now };
        }

        return counted;
    }

    /// <summary>
    /// Uncounts a failed job of <paramref name="batch"/> that was requeued: it will be counted again when it
    /// finishes. A completed batch does not change.
    /// </summary>
    public static BatchRecord RecordRequeuedJob(BatchRecord batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.CompletedAt.HasValue)
        {
            return batch;
        }

        return batch with { FailedCount = batch.FailedCount - 1 };
    }

    /// <summary>
    /// The parent state that a completed batch stands for in <see cref="ContinuationRules.ShouldRun"/>:
    /// <see cref="JobState.Succeeded"/> when every job succeeded, otherwise <see cref="JobState.DeadLettered"/>.
    /// </summary>
    public static JobState GetOutcome(BatchRecord batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (!batch.CompletedAt.HasValue)
        {
            throw new ArgumentException($"The batch '{batch.Id}' has not completed.", nameof(batch));
        }

        if (batch.FailedCount == 0)
        {
            return JobState.Succeeded;
        }

        return JobState.DeadLettered;
    }

    /// <summary>
    /// Resolves a continuation of a completed batch: enqueued and due at <paramref name="now"/> when it should run,
    /// otherwise cancelled at <paramref name="now"/>. Returns the changed job and the history reason.
    /// </summary>
    public static ResolvedContinuation ResolveContinuation(JobRecord continuation, BatchRecord batch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        JobState outcome = GetOutcome(batch);

        if (ContinuationRules.ShouldRun(continuation.ContinueWhen, outcome))
        {
            JobRecord released = continuation with { State = JobState.Enqueued, DueAt = now };
            return new ResolvedContinuation(released, ReleasedReason(batch));
        }

        JobRecord cancelled = continuation with { State = JobState.Cancelled, CompletedAt = now };
        return new ResolvedContinuation(cancelled, CancelledReason(batch));
    }

    /// <summary>The history reason of a continuation that is enqueued because its batch completed.</summary>
    public static string ReleasedReason(BatchRecord batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return $"Batch {batch.Id} {DescribeOutcome(batch)}.";
    }

    /// <summary>The history reason of a continuation that is cancelled because its batch completed the wrong way.</summary>
    public static string CancelledReason(BatchRecord batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return $"Cancelled: batch {batch.Id} {DescribeOutcome(batch)}.";
    }

    /// <summary>How a completed batch finished, as words: "succeeded" or "finished with 2 of 10 jobs failed".</summary>
    public static string DescribeOutcome(BatchRecord batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.FailedCount == 0)
        {
            return "succeeded";
        }

        return string.Create(CultureInfo.InvariantCulture, $"finished with {batch.FailedCount} of {batch.JobCount} jobs failed");
    }

    private static void ValidateNewJob(BatchRecord batch, JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!string.Equals(job.BatchId, batch.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException($"The job '{job.Id}' does not belong to the batch '{batch.Id}'.", nameof(job));
        }

        if (!job.State.IsWaiting())
        {
            throw new ArgumentException($"A job of a batch must be Scheduled or Enqueued, not {job.State}.", nameof(job));
        }

        if (job.ParentJobId is not null || job.ParentBatchId is not null)
        {
            throw new ArgumentException("A job of a batch cannot be a continuation.", nameof(job));
        }

        if (job.IdempotencyKey is not null)
        {
            throw new ArgumentException("A job of a batch cannot have an idempotency key.", nameof(job));
        }
    }
}
