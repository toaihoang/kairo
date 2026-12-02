namespace Kairo.Storage;

/// <summary>
/// What happens to a continuation when its parent finishes. Storage providers use these rules,
/// and these history reasons, so that every provider behaves the same.
/// </summary>
public static class ContinuationRules
{
    /// <summary>True when a continuation with <paramref name="continueWhen"/> runs after a parent that ended in <paramref name="parentState"/>.</summary>
    public static bool ShouldRun(ContinueWhen continueWhen, JobState parentState)
    {
        if (!parentState.IsTerminal())
        {
            throw new ArgumentException($"A parent job in {parentState} has not finished.", nameof(parentState));
        }

        switch (continueWhen)
        {
            case ContinueWhen.Succeeded:
                return parentState == JobState.Succeeded;
            case ContinueWhen.DeadLettered:
                return parentState == JobState.DeadLettered;
            case ContinueWhen.Finished:
                return true;
            default:
                throw new ArgumentOutOfRangeException(nameof(continueWhen), continueWhen, "Unknown ContinueWhen value.");
        }
    }

    /// <summary>How the parent finished, as words: "succeeded", "was dead-lettered" or "was cancelled".</summary>
    public static string DescribeOutcome(JobState parentState)
    {
        switch (parentState)
        {
            case JobState.Succeeded:
                return "succeeded";
            case JobState.DeadLettered:
                return "was dead-lettered";
            case JobState.Cancelled:
                return "was cancelled";
            default:
                throw new ArgumentException($"A parent job in {parentState} has not finished.", nameof(parentState));
        }
    }

    /// <summary>The history reason of a continuation that is enqueued because its parent finished.</summary>
    public static string ReleasedReason(string parentJobId, JobState parentState)
    {
        return $"Parent job {parentJobId} {DescribeOutcome(parentState)}.";
    }

    /// <summary>The history reason of a continuation that is cancelled because its parent finished the wrong way.</summary>
    public static string CancelledReason(string parentJobId, JobState parentState)
    {
        return $"Cancelled: parent job {parentJobId} {DescribeOutcome(parentState)}.";
    }

    /// <summary>
    /// Checks a new job: a continuation is <see cref="JobState.Awaiting"/> with one parent, a job or a batch, and
    /// any other new job is <see cref="JobState.Scheduled"/> or <see cref="JobState.Enqueued"/> without one.
    /// The jobs of a batch are stored with <see cref="IJobStorage.CreateBatchAsync"/> only (see
    /// <see cref="BatchRules.ValidateNewBatch"/>), so a job here has no <see cref="JobRecord.BatchId"/>.
    /// </summary>
    public static void ValidateNewJob(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);

        if (job.BatchId is not null)
        {
            throw new ArgumentException("A job of a batch is created with its batch, by CreateBatchAsync.", nameof(job));
        }

        bool hasParentJob = !string.IsNullOrEmpty(job.ParentJobId);
        bool hasParentBatch = !string.IsNullOrEmpty(job.ParentBatchId);
        if (job.State == JobState.Awaiting)
        {
            if (hasParentJob == hasParentBatch)
            {
                throw new ArgumentException("An Awaiting job needs either a ParentJobId or a ParentBatchId.", nameof(job));
            }

            return;
        }

        if (!job.State.IsWaiting())
        {
            throw new ArgumentException($"A new job must be Scheduled, Enqueued or Awaiting, not {job.State}.", nameof(job));
        }

        if (job.ParentJobId is not null || job.ParentBatchId is not null)
        {
            throw new ArgumentException("A job with a parent must be created in the Awaiting state.", nameof(job));
        }
    }

    /// <summary>
    /// Resolves a continuation whose parent ended in <paramref name="parentState"/>: enqueued and due at
    /// <paramref name="now"/> when it should run, otherwise cancelled at <paramref name="now"/>.
    /// Returns the changed job and the history reason.
    /// </summary>
    public static ResolvedContinuation Resolve(JobRecord continuation, JobState parentState, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        string parentJobId = continuation.ParentJobId!;

        if (ShouldRun(continuation.ContinueWhen, parentState))
        {
            JobRecord released = continuation with { State = JobState.Enqueued, DueAt = now };
            return new ResolvedContinuation(released, ReleasedReason(parentJobId, parentState));
        }

        JobRecord cancelled = continuation with { State = JobState.Cancelled, CompletedAt = now };
        return new ResolvedContinuation(cancelled, CancelledReason(parentJobId, parentState));
    }
}

/// <summary>The result of <see cref="ContinuationRules.Resolve"/>.</summary>
/// <param name="Job">The continuation, enqueued or cancelled.</param>
/// <param name="Reason">The history reason to store with the change.</param>
public sealed record ResolvedContinuation(JobRecord Job, string Reason);
