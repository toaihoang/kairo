using Kairo.Storage;
using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Core.Tests;

/// <summary>Requeuing jobs, and running, pausing and resuming recurring jobs, through <see cref="IJobClient"/>.</summary>
public class ManagementTests
{
    private static readonly DateTimeOffset s_midnight = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly JobProbe _probe = new JobProbe();

    [Fact]
    public async Task Requeue_RunsADeadLetteredJobAgain_FromItsFirstAttempt()
    {
        _probe.FailUntilAttempt = 1;
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<FailingJob>("fragile", options => options.MaxAttempts = 1));
        string jobId = await host.Client.EnqueueAsync<FailingJob>();
        await host.RunDueJobsAsync();
        Assert.Equal(JobState.DeadLettered, (await host.GetJobAsync(jobId)).State);

        // The cause is fixed; run it again.
        _probe.FailUntilAttempt = 0;
        Assert.True(await host.Client.RequeueAsync(jobId, "Requeued by Alice."));
        Assert.Equal(1, await host.RunDueJobsAsync());

        JobRecord job = await host.GetJobAsync(jobId);
        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(1, job.Attempt);
        IReadOnlyList<JobHistoryEntry> history = await host.Storage.GetHistoryAsync(jobId, CancellationToken.None);
        Assert.Contains(history, entry => entry.Reason == "Requeued by Alice.");
    }

    [Fact]
    public async Task Requeue_OfASucceededJob_ReturnsFalse()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());
        string jobId = await host.Client.EnqueueAsync<RecordingJob>();
        await host.RunDueJobsAsync();

        Assert.False(await host.Client.RequeueAsync(jobId));
        Assert.False(await host.Client.RequeueAsync("missing"));
        Assert.Equal(0, await host.RunDueJobsAsync());
    }

    [Fact]
    public async Task TriggerRecurringJob_RunsItNow_WithoutChangingItsSchedule()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddRecurringJob<RecordingJob>("tick", schedule => schedule.Hourly()));
        Assert.Equal(0, await host.RunDueJobsAsync());

        string jobId = await host.Client.TriggerRecurringJobAsync("tick");

        Assert.Equal(1, await host.RunDueJobsAsync());
        JobContext run = Assert.Single(_probe.Runs);
        Assert.Equal(jobId, run.JobId);
        Assert.Equal("tick", run.RecurringJobName);
        RecurringJobRecord? record = await host.Storage.GetRecurringAsync("tick", CancellationToken.None);
        Assert.Equal(s_midnight.AddHours(1), record!.NextRunAt);

        // Each manual run is a job of its own.
        Assert.NotEqual(jobId, await host.Client.TriggerRecurringJobAsync("tick"));
    }

    [Fact]
    public async Task TriggerRecurringJob_ThatIsUnknown_OrNotStoredYet_Throws()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddRecurringJob<RecordingJob>("tick", schedule => schedule.Hourly()));

        // Nothing has stored the definitions yet.
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client.TriggerRecurringJobAsync("tick"));

        await host.RunDueJobsAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.TriggerRecurringJobAsync("missing"));
    }

    [Fact]
    public async Task PausedRecurringJob_CreatesNoOccurrences_UntilItIsResumed()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddRecurringJob<RecordingJob>("tick", schedule => schedule.EveryMinute().OnMisfire(Misfire.FireOnce)));
        await host.RunDueJobsAsync();

        Assert.True(await host.Client.PauseRecurringJobAsync("tick"));
        Assert.Equal(0, await host.AdvanceAsync(TimeSpan.FromMinutes(5)));
        Assert.True((await host.Storage.GetRecurringAsync("tick", CancellationToken.None))!.IsPaused);

        // The missed occurrences follow the misfire policy: one run for all of them.
        Assert.True(await host.Client.ResumeRecurringJobAsync("tick"));
        Assert.Equal(1, await host.RunDueJobsAsync());
        Assert.Equal(1, await host.AdvanceAsync(TimeSpan.FromMinutes(1)));

        Assert.False(await host.Client.PauseRecurringJobAsync("missing"));
    }

    private KairoTestHost CreateHost(Action<KairoBuilder> configure)
    {
        return KairoTestHost.Create(configure, services => services.AddSingleton(_probe), s_midnight);
    }
}
