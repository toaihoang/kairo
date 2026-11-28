using System.Diagnostics;
using System.Diagnostics.Metrics;
using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Core.Tests;

/// <summary>
/// Traces and metrics. Listeners are process-wide, so every test uses job names of its own and
/// only looks at the spans and measurements of those names.
/// </summary>
public sealed class TelemetryTests : IDisposable
{
    // A constant, not s_callerSource.Name: creating that source already calls ShouldListenTo of earlier listeners.
    private const string CallerSourceName = "Kairo.Core.Tests.Caller";

    private static readonly ActivitySource s_callerSource = new ActivitySource(CallerSourceName);

    private readonly JobProbe _probe = new JobProbe();
    private readonly List<Activity> _activities = new List<Activity>();
    private readonly List<RecordedMeasurement> _measurements = new List<RecordedMeasurement>();
    private readonly Lock _lock = new Lock();
    private readonly ActivityListener _activityListener;
    private readonly MeterListener _meterListener;

    public TelemetryTests()
    {
        _activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == KairoDiagnostics.ActivitySourceName || source.Name == CallerSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (_lock)
                {
                    _activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(_activityListener);

        _meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == KairoDiagnostics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => Record(instrument, value, tags));
        _meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => Record(instrument, value, tags));
        _meterListener.SetMeasurementEventCallback<int>((instrument, value, tags, state) => Record(instrument, value, tags));
        _meterListener.Start();
    }

    [Fact]
    public async Task Run_ContinuesTheTraceOfTheCodeThatEnqueuedTheJob()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("traced"));

        string jobId;
        ActivityTraceId callerTraceId;
        using (Activity caller = s_callerSource.StartActivity("POST /orders")!)
        {
            callerTraceId = caller.TraceId;
            jobId = await host.Client.EnqueueAsync<RecordingJob>();
        }

        await host.RunDueJobsAsync();

        Activity enqueue = SingleActivity("enqueue traced");
        Activity process = SingleActivity("process traced");
        Assert.Equal(ActivityKind.Producer, enqueue.Kind);
        Assert.Equal(ActivityKind.Consumer, process.Kind);
        Assert.Equal(callerTraceId, enqueue.TraceId);
        Assert.Equal(callerTraceId, process.TraceId);
        Assert.Equal(enqueue.SpanId, process.ParentSpanId);

        Assert.Equal(jobId, enqueue.GetTagItem("messaging.message.id"));
        Assert.Equal(jobId, process.GetTagItem("messaging.message.id"));
        Assert.Equal("kairo", process.GetTagItem("messaging.system"));
        Assert.Equal(KairoOptions.DefaultQueue, process.GetTagItem("messaging.destination.name"));
        Assert.Equal(1, process.GetTagItem("kairo.job.attempt"));
        Assert.Equal("succeeded", process.GetTagItem("kairo.job.outcome"));
        Assert.Equal(ActivityStatusCode.Unset, process.Status);
    }

    [Fact]
    public async Task Job_KeepsTheCallersTraceContext()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("context-kept"));

        string jobId;
        string traceId;
        using (Activity caller = s_callerSource.StartActivity("POST /orders")!)
        {
            traceId = caller.TraceId.ToHexString();
            jobId = await host.Client.EnqueueAsync<RecordingJob>();
        }

        string? traceParent = (await host.GetJobAsync(jobId)).TraceParent;
        Assert.NotNull(traceParent);
        Assert.Contains(traceId, traceParent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Job_CreatedOutsideATrace_StartsATraceAtItsEnqueue()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("untraced"));

        // The enqueue span is a root of its own; the job keeps that span's context.
        string jobId = await host.Client.EnqueueAsync<RecordingJob>();
        await host.RunDueJobsAsync();

        Activity process = SingleActivity("process untraced");
        Assert.Equal(SingleActivity("enqueue untraced").TraceId, process.TraceId);
        Assert.NotNull((await host.GetJobAsync(jobId)).TraceParent);
    }

    [Fact]
    public async Task FailedRun_MarksTheSpanAsAnError_AndRecordsTheOutcome()
    {
        _probe.FailUntilAttempt = 1;
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<FailingJob>("flaky-traced", options =>
        {
            options.MaxAttempts = 2;
            options.Backoff = Backoff.Fixed(TimeSpan.Zero);
        }));

        await host.Client.EnqueueAsync<FailingJob>();
        await host.RunDueJobsAsync();

        List<Activity> runs = Activities("process flaky-traced");
        Assert.Equal(2, runs.Count);
        Assert.Equal(ActivityStatusCode.Error, runs[0].Status);
        Assert.Equal("retried", runs[0].GetTagItem("kairo.job.outcome"));
        Assert.Contains(runs[0].Events, activityEvent => activityEvent.Name == "exception");
        Assert.Equal("succeeded", runs[1].GetTagItem("kairo.job.outcome"));
        Assert.Equal(2, runs[1].GetTagItem("kairo.job.attempt"));

        // Both runs belong to the trace of the enqueue.
        Assert.Equal(runs[0].TraceId, runs[1].TraceId);
    }

    [Fact]
    public async Task Metrics_CountCreatedJobs_RunsByOutcome_AndDurations()
    {
        _probe.FailUntilAttempt = 1;
        await using KairoTestHost host = CreateHost(kairo => kairo
            .AddJob<RecordingJob>("measured")
            .AddJob<FailingJob>("measured-flaky", options =>
            {
                options.MaxAttempts = 2;
                options.Backoff = Backoff.Fixed(TimeSpan.Zero);
            }));

        await host.Client.EnqueueAsync<RecordingJob>();
        await host.Client.EnqueueAsync<RecordingJob>();
        await host.Client.EnqueueAsync<FailingJob>();
        await host.RunDueJobsAsync();

        Assert.Equal(2, Sum("kairo.job.created", "measured"));
        Assert.Equal(2, Sum("kairo.job.processed", "measured", outcome: "succeeded"));
        Assert.Equal(1, Sum("kairo.job.processed", "measured-flaky", outcome: "retried"));
        Assert.Equal(1, Sum("kairo.job.processed", "measured-flaky", outcome: "succeeded"));
        Assert.Equal(2, Measurements("kairo.job.duration", "measured").Count);
        Assert.Equal(2, Measurements("kairo.job.wait_time", "measured").Count);

        // Every run that started has finished.
        Assert.Equal(0, Sum("kairo.job.active", "measured"));
        Assert.Equal(2, Measurements("kairo.job.active", "measured").Count(measurement => measurement.Value > 0));
    }

    public void Dispose()
    {
        _activityListener.Dispose();
        _meterListener.Dispose();
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        Dictionary<string, object?> copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }

        lock (_lock)
        {
            _measurements.Add(new RecordedMeasurement(instrument.Name, value, copy));
        }
    }

    private List<RecordedMeasurement> Measurements(string instrument, string jobName, string? outcome = null)
    {
        lock (_lock)
        {
            return _measurements
                .Where(measurement => measurement.Instrument == instrument)
                .Where(measurement => Equals(measurement.Tags.GetValueOrDefault("kairo.job.name"), jobName))
                .Where(measurement => outcome is null || Equals(measurement.Tags.GetValueOrDefault("kairo.job.outcome"), outcome))
                .ToList();
        }
    }

    private double Sum(string instrument, string jobName, string? outcome = null)
    {
        return Measurements(instrument, jobName, outcome).Sum(measurement => measurement.Value);
    }

    private List<Activity> Activities(string name)
    {
        lock (_lock)
        {
            return _activities.Where(activity => activity.DisplayName == name).ToList();
        }
    }

    private Activity SingleActivity(string name)
    {
        return Assert.Single(Activities(name));
    }

    private KairoTestHost CreateHost(Action<KairoBuilder> configure) =>
        KairoTestHost.Create(configure, services => services.AddSingleton(_probe));

    private sealed record RecordedMeasurement(string Instrument, double Value, Dictionary<string, object?> Tags);
}
