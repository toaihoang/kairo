using System.Diagnostics;
using System.Globalization;
using Kairo.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kairo.Internal;

/// <summary>
/// Runs one acquired job and records the outcome: success, a retry, dead-letter,
/// or giving the job back when the server shuts down.
/// </summary>
internal sealed class JobExecutor
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly JobRegistry _registry;
    private readonly IJobStorage _storage;
    private readonly JobSignal _signal;
    private readonly KairoTelemetry _telemetry;
    private readonly KairoSerializer _serializer;
    private readonly ConcurrencySlots _concurrencySlots;
    private readonly RatePermits _ratePermits;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JobExecutor> _logger;

    public JobExecutor(
        IServiceScopeFactory scopeFactory,
        JobRegistry registry,
        IJobStorage storage,
        JobSignal signal,
        KairoTelemetry telemetry,
        KairoSerializer serializer,
        ConcurrencySlots concurrencySlots,
        RatePermits ratePermits,
        TimeProvider timeProvider,
        ILogger<JobExecutor> logger)
    {
        _scopeFactory = scopeFactory;
        _registry = registry;
        _storage = storage;
        _signal = signal;
        _telemetry = telemetry;
        _serializer = serializer;
        _concurrencySlots = concurrencySlots;
        _ratePermits = ratePermits;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <param name="job">A job in the Processing state, owned by <paramref name="owner"/>.</param>
    /// <param name="owner">The lease owner.</param>
    /// <param name="leaseLost">Cancelled when the lease renewer finds that another worker took the job.</param>
    /// <param name="shutdown">Cancelled when the server stops waiting for running jobs.</param>
    public async Task ExecuteAsync(JobRecord job, string owner, CancellationToken leaseLost, CancellationToken shutdown)
    {
        // The run's span is the current activity while the job runs, so the job's own spans nest under it.
        using Activity? activity = KairoTelemetry.StartProcess(job);
        long startedAt = _timeProvider.GetTimestamp();
        _telemetry.RunStarted(job, _timeProvider.GetUtcNow() - job.DueAt);

        RunResult result = new RunResult(KairoTelemetry.OutcomeDeadLettered, Error: null);
        try
        {
            result = await RunAsync(job, owner, leaseLost, shutdown).ConfigureAwait(false);
        }
        finally
        {
            _telemetry.RunFinished(job, result.Outcome, _timeProvider.GetElapsedTime(startedAt), result.Error, activity);
        }
    }

    private async Task<RunResult> RunAsync(JobRecord job, string owner, CancellationToken leaseLost, CancellationToken shutdown)
    {
        JobDescriptor? descriptor = _registry.FindJob(job.Name);
        if (descriptor is null)
        {
            string reason = $"No job is registered with the name '{job.Name}'.";
            await RejectAsync(job, owner, reason).ConfigureAwait(false);
            return new RunResult(KairoTelemetry.OutcomeDeadLettered, new InvalidOperationException(reason));
        }

        // Only possible after lease recovery: the job crashed its worker on every attempt.
        if (job.Attempt > job.MaxAttempts)
        {
            string reason = $"All {job.MaxAttempts} attempts were used up by workers that stopped while running it.";
            await RejectAsync(job, owner, reason).ConfigureAwait(false);
            return new RunResult(KairoTelemetry.OutcomeDeadLettered, new InvalidOperationException(reason));
        }

        JobOptions options = descriptor.Options;
        if (options.ConcurrencyLimit is null && options.RateLimit is null)
        {
            return await RunJobAsync(job, owner, descriptor, leaseLost, shutdown).ConfigureAwait(false);
        }

        return await RunWithinLimitsAsync(job, owner, descriptor, leaseLost, shutdown).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the job only when it can take a slot of its concurrency limit and then a permit of its rate limit;
    /// otherwise it waits and tries again later. The slot comes first, so a permit is only used by a run that starts.
    /// </summary>
    private async Task<RunResult> RunWithinLimitsAsync(
        JobRecord job,
        string owner,
        JobDescriptor descriptor,
        CancellationToken leaseLost,
        CancellationToken shutdown)
    {
        ConcurrencyLimit? concurrencyLimit = descriptor.Options.ConcurrencyLimit;
        RateLimit? rateLimit = descriptor.Options.RateLimit;

        string concurrencyKey = "";
        string rateKey = "";
        try
        {
            if (concurrencyLimit is not null)
            {
                concurrencyKey = concurrencyLimit.GetKey(job.Payload, _serializer);
            }

            if (rateLimit is not null)
            {
                rateKey = rateLimit.GetKey(job.Payload, _serializer);
            }
        }
#pragma warning disable CA1031 // The key selectors are user code; a failure is recorded like a failed run.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            string keyFailureOutcome = await FailAsync(job, owner, descriptor, ex).ConfigureAwait(false);
            return new RunResult(keyFailureOutcome, ex);
        }

        if (concurrencyLimit is not null)
        {
            bool acquired = await _concurrencySlots.TryAcquireAsync(job, concurrencyLimit, concurrencyKey, CancellationToken.None).ConfigureAwait(false);
            if (!acquired)
            {
                await WaitForSlotAsync(job, owner, descriptor, concurrencyLimit, concurrencyKey).ConfigureAwait(false);
                return new RunResult(KairoTelemetry.OutcomeThrottled, Error: null);
            }
        }

        try
        {
            if (rateLimit is not null)
            {
                bool permitted = await _ratePermits.TryAcquireAsync(job, rateLimit, rateKey, CancellationToken.None).ConfigureAwait(false);
                if (!permitted)
                {
                    await WaitForPermitAsync(job, owner, rateLimit, rateKey).ConfigureAwait(false);
                    return new RunResult(KairoTelemetry.OutcomeThrottled, Error: null);
                }
            }

            return await RunJobAsync(job, owner, descriptor, leaseLost, shutdown).ConfigureAwait(false);
        }
        finally
        {
            // Does nothing when the job holds no slot.
            await _concurrencySlots.ReleaseAsync(job.Id).ConfigureAwait(false);
        }
    }

    private async Task<RunResult> RunJobAsync(
        JobRecord job,
        string owner,
        JobDescriptor descriptor,
        CancellationToken leaseLost,
        CancellationToken shutdown)
    {
        using CancellationTokenSource? timeout = CreateTimeout(descriptor);
        CancellationToken timeoutToken = CancellationToken.None;
        if (timeout is not null)
        {
            timeoutToken = timeout.Token;
        }

        // Cancelled by whichever comes first: lost lease, shutdown or timeout.
        using CancellationTokenSource jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(leaseLost, shutdown, timeoutToken);

        long startedAt = _timeProvider.GetTimestamp();
        try
        {
            await InvokeInNewScopeAsync(descriptor, CreateContext(job), job.Payload, jobCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (leaseLost.IsCancellationRequested)
        {
            // Another worker owns the job now; it records the outcome.
            Log.JobLeaseLost(_logger, job.Id, job.Name);
            return new RunResult(KairoTelemetry.OutcomeLeaseLost, Error: null);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            await ReleaseAsync(job, owner).ConfigureAwait(false);
            return new RunResult(KairoTelemetry.OutcomeReleased, Error: null);
        }
        catch (OperationCanceledException ex) when (timeoutToken.IsCancellationRequested)
        {
            TimeoutException timeoutException = new TimeoutException($"The job ran longer than its timeout of {descriptor.Options.Timeout}.", ex);
            string timeoutOutcome = await FailAsync(job, owner, descriptor, timeoutException).ConfigureAwait(false);
            return new RunResult(timeoutOutcome, timeoutException);
        }
#pragma warning disable CA1031 // A job may throw anything; the failure is recorded, not rethrown.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            string failureOutcome = await FailAsync(job, owner, descriptor, ex).ConfigureAwait(false);
            return new RunResult(failureOutcome, ex);
        }

        await SucceedAsync(job, owner).ConfigureAwait(false);

        TimeSpan elapsed = _timeProvider.GetElapsedTime(startedAt);
        Log.JobSucceeded(_logger, job.Id, job.Name, (long)elapsed.TotalMilliseconds);
        return new RunResult(KairoTelemetry.OutcomeSucceeded, Error: null);
    }

    private static JobContext CreateContext(JobRecord job)
    {
        return new JobContext
        {
            JobId = job.Id,
            JobName = job.Name,
            Queue = job.Queue,
            Attempt = job.Attempt,
            MaxAttempts = job.MaxAttempts,
            ScheduledAt = job.DueAt,
            RecurringJobName = job.RecurringJobName,
            ParentJobId = job.ParentJobId,
            BatchId = job.BatchId,
            ParentBatchId = job.ParentBatchId,
        };
    }

    /// <summary>Returns a token source that cancels after the job's timeout, or null when the job has none.</summary>
    private CancellationTokenSource? CreateTimeout(JobDescriptor descriptor)
    {
        if (!descriptor.Options.Timeout.HasValue)
        {
            return null;
        }

        return new CancellationTokenSource(descriptor.Options.Timeout.Value, _timeProvider);
    }

    /// <summary>Runs the job in its own dependency injection scope, so scoped services are not shared between runs.</summary>
    private async Task InvokeInNewScopeAsync(JobDescriptor descriptor, JobContext context, string? payload, CancellationToken cancellationToken)
    {
        AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        try
        {
            await descriptor.Invoker(scope.ServiceProvider, context, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task SucceedAsync(JobRecord job, string owner)
    {
        await TransitionAsync(new JobTransition
        {
            JobId = job.Id,
            Owner = owner,
            NewState = JobState.Succeeded,
            Now = _timeProvider.GetUtcNow(),
        }).ConfigureAwait(false);
    }

    /// <summary>Records a failed attempt as a retry or a dead letter, and returns which one, as a telemetry outcome.</summary>
    private async Task<string> FailAsync(JobRecord job, string owner, JobDescriptor descriptor, Exception exception)
    {
        bool hasAttemptsLeft = job.Attempt < job.MaxAttempts;
        bool isRetryable = descriptor.Options.ShouldRetry(exception);

        if (hasAttemptsLeft && isRetryable)
        {
            await RetryLaterAsync(job, owner, descriptor, exception).ConfigureAwait(false);
            return KairoTelemetry.OutcomeRetried;
        }

        string reason = $"Attempt {job.Attempt} of {job.MaxAttempts} failed.";
        if (hasAttemptsLeft)
        {
            reason = "The exception is not retried.";
        }

        await TransitionAsync(new JobTransition
        {
            JobId = job.Id,
            Owner = owner,
            NewState = JobState.DeadLettered,
            Now = _timeProvider.GetUtcNow(),
            Error = JobError.FromException(exception),
            Reason = reason,
        }).ConfigureAwait(false);

        Log.JobDeadLettered(_logger, exception, job.Id, job.Name, job.Attempt, job.MaxAttempts);
        return KairoTelemetry.OutcomeDeadLettered;
    }

    private async Task RetryLaterAsync(JobRecord job, string owner, JobDescriptor descriptor, Exception exception)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset dueAt = now + descriptor.Options.Backoff.GetDelay(job.Attempt);

        await TransitionAsync(new JobTransition
        {
            JobId = job.Id,
            Owner = owner,
            NewState = JobState.Scheduled,
            Now = now,
            DueAt = dueAt,
            Error = JobError.FromException(exception),
            Reason = $"Attempt {job.Attempt} of {job.MaxAttempts} failed; retrying.",
        }).ConfigureAwait(false);

        Log.JobRetryScheduled(_logger, exception, job.Id, job.Name, job.Attempt, job.MaxAttempts, dueAt);
    }

    private async Task RejectAsync(JobRecord job, string owner, string reason)
    {
        await TransitionAsync(new JobTransition
        {
            JobId = job.Id,
            Owner = owner,
            NewState = JobState.DeadLettered,
            Now = _timeProvider.GetUtcNow(),
            Reason = reason,
        }).ConfigureAwait(false);

        Log.JobRejected(_logger, job.Id, reason);
    }

    /// <summary>
    /// All slots of the job's concurrency limit are taken: the job tries again after ConcurrencyRetryDelay,
    /// and the attempt does not count.
    /// </summary>
    private async Task WaitForSlotAsync(JobRecord job, string owner, JobDescriptor descriptor, ConcurrencyLimit limit, string key)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset dueAt = now + descriptor.Options.ConcurrencyRetryDelay;

        string reason = $"The concurrency limit of {limit.MaxConcurrent} is reached; waiting for a free slot.";
        if (key.Length > 0)
        {
            reason = $"The concurrency limit of {limit.MaxConcurrent} for key '{key}' is reached; waiting for a free slot.";
        }

        await TransitionAsync(new JobTransition
        {
            JobId = job.Id,
            Owner = owner,
            NewState = JobState.Scheduled,
            Now = now,
            DueAt = dueAt,
            UndoAttempt = true,
            Reason = reason,
        }).ConfigureAwait(false);

        Log.JobThrottled(_logger, job.Id, job.Name, dueAt);
    }

    /// <summary>
    /// The rate limit allows no start now: the job tries again once a permit has expired, plus up to one spacing at
    /// random, so that the jobs that wait do not all come back at the same moment. The attempt does not count.
    /// </summary>
    private async Task WaitForPermitAsync(JobRecord job, string owner, RateLimit limit, string key)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        TimeSpan spread = limit.Spacing * Random.Shared.NextDouble();
        DateTimeOffset dueAt = now + limit.PermitDuration + spread;

        string rate = limit.Count.ToString(CultureInfo.InvariantCulture) + " per " + limit.Per.ToString("c", CultureInfo.InvariantCulture);
        string reason = $"The rate limit of {rate} is reached; waiting for a free permit.";
        if (key.Length > 0)
        {
            reason = $"The rate limit of {rate} for key '{key}' is reached; waiting for a free permit.";
        }

        await TransitionAsync(new JobTransition
        {
            JobId = job.Id,
            Owner = owner,
            NewState = JobState.Scheduled,
            Now = now,
            DueAt = dueAt,
            UndoAttempt = true,
            Reason = reason,
        }).ConfigureAwait(false);

        Log.JobRateLimited(_logger, job.Id, job.Name, dueAt);
    }

    /// <summary>Gives the job back to its queue without counting the attempt.</summary>
    private async Task ReleaseAsync(JobRecord job, string owner)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        await TransitionAsync(new JobTransition
        {
            JobId = job.Id,
            Owner = owner,
            NewState = JobState.Enqueued,
            Now = now,
            DueAt = now,
            UndoAttempt = true,
            Reason = "Cancelled by server shutdown.",
        }).ConfigureAwait(false);

        Log.JobReleased(_logger, job.Id, job.Name);
    }

    private async Task TransitionAsync(JobTransition transition)
    {
        // Not cancellable: the outcome must be recorded even while the server shuts down.
        bool recorded = await _storage.TransitionAsync(transition, CancellationToken.None).ConfigureAwait(false);
        if (!recorded)
        {
            Log.TransitionRejected(_logger, transition.JobId);
            return;
        }

        // A finished job may have released continuations; let idle workers look for them now.
        if (transition.NewState.IsTerminal())
        {
            _signal.Notify();
        }
    }

    /// <summary>How a run ended, for telemetry: an outcome name and the exception that caused a failure.</summary>
    private sealed record RunResult(string Outcome, Exception? Error);
}
