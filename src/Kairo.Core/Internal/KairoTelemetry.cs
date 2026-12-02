using System.Diagnostics;
using System.Diagnostics.Metrics;
using Kairo.Storage;

namespace Kairo.Internal;

/// <summary>
/// Kairo's traces and metrics. Spans follow the OpenTelemetry messaging conventions where they fit
/// (messaging.system, messaging.operation.type, messaging.destination.name, messaging.message.id).
/// </summary>
internal sealed class KairoTelemetry : IDisposable
{
    public const string OutcomeSucceeded = "succeeded";
    public const string OutcomeRetried = "retried";
    public const string OutcomeDeadLettered = "dead_lettered";
    public const string OutcomeReleased = "released";
    public const string OutcomeLeaseLost = "lease_lost";
    public const string OutcomeThrottled = "throttled";

    private const string JobNameTag = "kairo.job.name";
    private const string QueueTag = "kairo.job.queue";
    private const string OutcomeTag = "kairo.job.outcome";
    private const string BatchIdTag = "kairo.batch.id";
    private const string BatchParentIdTag = "kairo.job.parent_batch_id";

    // From 5 milliseconds to 10 minutes: jobs run far longer than typical request handlers.
    private static readonly double[] s_durationBuckets = new double[] { 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600 };

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _created;
    private readonly Counter<long> _processed;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _waitTime;
    private readonly UpDownCounter<long> _active;
    private readonly Counter<long> _deleted;

    // The meter factory is missing when Kairo runs without metrics set up, for example in KairoTestHost.
    public KairoTelemetry(IMeterFactory? meterFactory = null)
    {
        if (meterFactory is not null)
        {
            _meter = meterFactory.Create(KairoDiagnostics.MeterName);
        }
        else
        {
            _meter = new Meter(KairoDiagnostics.MeterName);
            _ownsMeter = true;
        }

        InstrumentAdvice<double> secondsAdvice = new InstrumentAdvice<double> { HistogramBucketBoundaries = s_durationBuckets };
        _created = _meter.CreateCounter<long>("kairo.job.created", "{job}", "Jobs created through IJobClient.");
        _processed = _meter.CreateCounter<long>("kairo.job.processed", "{run}", "Finished job runs, by outcome.");
        _duration = _meter.CreateHistogram("kairo.job.duration", "s", "How long job runs took.", tags: null, secondsAdvice);
        _waitTime = _meter.CreateHistogram("kairo.job.wait_time", "s", "Time from a job's due time to the start of its run.", tags: null, secondsAdvice);
        _active = _meter.CreateUpDownCounter<long>("kairo.job.active", "{run}", "Job runs in progress.");
        _deleted = _meter.CreateCounter<long>("kairo.job.deleted", "{job}", "Finished jobs deleted after their retention.");
    }

    public static ActivitySource ActivitySource { get; } = new ActivitySource(KairoDiagnostics.ActivitySourceName);

    public Meter Meter => _meter;

    /// <summary>
    /// Starts the producer span of a new job and returns it, or null when nobody listens. The job keeps
    /// the context of the span, or of the caller's span when nobody listens to Kairo, so its runs join the trace.
    /// </summary>
    public static Activity? StartCreate(ref JobRecord job)
    {
        Activity? activity = ActivitySource.StartActivity("enqueue " + job.Name, ActivityKind.Producer);
        if (activity is not null)
        {
            activity.SetTag("messaging.system", "kairo");
            activity.SetTag("messaging.operation.type", "send");
            activity.SetTag("messaging.destination.name", job.Queue);
            activity.SetTag(JobNameTag, job.Name);
            if (job.ParentJobId is not null)
            {
                activity.SetTag("kairo.job.parent_id", job.ParentJobId);
            }

            if (job.ParentBatchId is not null)
            {
                activity.SetTag(BatchParentIdTag, job.ParentBatchId);
            }
        }

        Activity? context = activity ?? Activity.Current;
        if (context is not null && context.IdFormat == ActivityIdFormat.W3C)
        {
            job = job with { TraceParent = context.Id, TraceState = context.TraceStateString };
        }

        return activity;
    }

    /// <summary>
    /// Starts the producer span of a new batch, and makes it the trace context of every job in
    /// <paramref name="jobs"/>, so each run continues the trace of the code that started the batch.
    /// </summary>
    public static Activity? StartCreateBatch(string batchId, List<JobRecord> jobs)
    {
        Activity? activity = ActivitySource.StartActivity("enqueue batch", ActivityKind.Producer);
        if (activity is not null)
        {
            activity.SetTag("messaging.system", "kairo");
            activity.SetTag("messaging.operation.type", "send");
            activity.SetTag("messaging.batch.message_count", jobs.Count);
            activity.SetTag(BatchIdTag, batchId);
        }

        Activity? context = activity ?? Activity.Current;
        if (context is not null && context.IdFormat == ActivityIdFormat.W3C)
        {
            for (int index = 0; index < jobs.Count; index++)
            {
                jobs[index] = jobs[index] with { TraceParent = context.Id, TraceState = context.TraceStateString };
            }
        }

        return activity;
    }

    public void JobCreated(JobRecord job)
    {
        _created.Add(1, new KeyValuePair<string, object?>(JobNameTag, job.Name), new KeyValuePair<string, object?>(QueueTag, job.Queue));
    }

    /// <summary>Starts the consumer span of one run, as a child of the context that created the job.</summary>
    public static Activity? StartProcess(JobRecord job)
    {
        ActivityContext parent = default;
        if (job.TraceParent is not null)
        {
            // An unreadable context starts a new trace instead of failing the run.
            ActivityContext.TryParse(job.TraceParent, job.TraceState, isRemote: true, out parent);
        }

        Activity? activity = ActivitySource.StartActivity("process " + job.Name, ActivityKind.Consumer, parent);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("messaging.system", "kairo");
        activity.SetTag("messaging.operation.type", "process");
        activity.SetTag("messaging.destination.name", job.Queue);
        activity.SetTag("messaging.message.id", job.Id);
        activity.SetTag(JobNameTag, job.Name);
        activity.SetTag("kairo.job.attempt", job.Attempt);
        activity.SetTag("kairo.job.max_attempts", job.MaxAttempts);
        if (job.RecurringJobName is not null)
        {
            activity.SetTag("kairo.job.recurring_name", job.RecurringJobName);
        }

        if (job.ParentJobId is not null)
        {
            activity.SetTag("kairo.job.parent_id", job.ParentJobId);
        }

        if (job.BatchId is not null)
        {
            activity.SetTag(BatchIdTag, job.BatchId);
        }

        if (job.ParentBatchId is not null)
        {
            activity.SetTag(BatchParentIdTag, job.ParentBatchId);
        }

        return activity;
    }

    public void RunStarted(JobRecord job, TimeSpan waitTime)
    {
        _active.Add(1, new KeyValuePair<string, object?>(JobNameTag, job.Name), new KeyValuePair<string, object?>(QueueTag, job.Queue));

        // A job taken early (a clock a little behind) has not waited.
        double seconds = Math.Max(0, waitTime.TotalSeconds);
        _waitTime.Record(seconds, new KeyValuePair<string, object?>(JobNameTag, job.Name), new KeyValuePair<string, object?>(QueueTag, job.Queue));
    }

    public void RunFinished(JobRecord job, string outcome, TimeSpan elapsed, Exception? error, Activity? activity)
    {
        KeyValuePair<string, object?> name = new KeyValuePair<string, object?>(JobNameTag, job.Name);
        KeyValuePair<string, object?> queue = new KeyValuePair<string, object?>(QueueTag, job.Queue);
        KeyValuePair<string, object?> outcomeTag = new KeyValuePair<string, object?>(OutcomeTag, outcome);

        _active.Add(-1, name, queue);
        _processed.Add(1, name, queue, outcomeTag);
        _duration.Record(elapsed.TotalSeconds, name, queue, outcomeTag);

        if (activity is null)
        {
            return;
        }

        activity.SetTag(OutcomeTag, outcome);
        if (error is not null)
        {
            activity.AddException(error);
            activity.SetStatus(ActivityStatusCode.Error, error.Message);
        }
    }

    public void JobsDeleted(JobState state, int count)
    {
        _deleted.Add(count, new KeyValuePair<string, object?>("kairo.job.state", state.ToString()));
    }

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }
}
