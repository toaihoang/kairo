using Kairo.Storage;
using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Core.Tests;

/// <summary>Rate limits (<see cref="JobOptions.LimitRate(int, TimeSpan, int)"/>), run with the test host's fake clock.</summary>
public class RateLimitTests
{
    private readonly JobProbe _probe = new JobProbe();

    [Fact]
    public async Task RateLimit_StartsOneJobPerSpacing_AndTheOthersWaitWithoutUsingAnAttempt()
    {
        // 2 per minute: one start every 30 seconds.
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("report", options => options.LimitRate(2, TimeSpan.FromMinutes(1))));
        DateTimeOffset now = host.Time.GetUtcNow();
        List<string> jobIds = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            jobIds.Add(await host.Client.EnqueueAsync<RecordingJob>());
        }

        await host.RunDueJobsAsync();

        Assert.Single(_probe.Runs);
        List<JobRecord> waiting = new List<JobRecord>();
        foreach (string jobId in jobIds)
        {
            JobRecord job = await host.GetJobAsync(jobId);
            if (job.State == JobState.Scheduled)
            {
                waiting.Add(job);
            }
        }

        Assert.Equal(2, waiting.Count);
        foreach (JobRecord job in waiting)
        {
            Assert.Equal(0, job.Attempt);
            Assert.InRange(job.DueAt, now.AddSeconds(30), now.AddSeconds(60));
            IReadOnlyList<JobHistoryEntry> history = await host.Storage.GetHistoryAsync(job.Id, CancellationToken.None);
            Assert.Contains("rate limit of 2 per 00:01:00 is reached", history[history.Count - 1].Reason, StringComparison.Ordinal);
        }

        // Each minute lets one more start: the permit lasts 30 seconds, and a waiting job comes back within 60.
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, _probe.Runs.Count);
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(3, _probe.Runs.Count);
        Assert.All(_probe.Runs, run => Assert.Equal(1, run.Attempt));
    }

    [Fact]
    public async Task Burst_LetsThatManyStartAtOnce()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("report", options => options.LimitRate(10, TimeSpan.FromMinutes(1), burst: 5)));
        for (int i = 0; i < 7; i++)
        {
            await host.Client.EnqueueAsync<RecordingJob>();
        }

        await host.RunDueJobsAsync();

        Assert.Equal(5, _probe.Runs.Count);
    }

    [Fact]
    public async Task PerKeyLimit_OnlyHoldsBackJobsWithTheSameKey()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo
            .AddJob<GreetingJob, Greeting>("greet", options => options.LimitRate<Greeting>(greeting => greeting.Name, 1, TimeSpan.FromMinutes(1))));

        await host.Client.EnqueueAsync<GreetingJob, Greeting>(new Greeting("alice"));
        await host.Client.EnqueueAsync<GreetingJob, Greeting>(new Greeting("alice"));
        await host.Client.EnqueueAsync<GreetingJob, Greeting>(new Greeting("bob"));
        await host.RunDueJobsAsync();

        Assert.Equal(new[] { new Greeting("alice"), new Greeting("bob") }, _probe.Payloads.OrderBy(greeting => greeting.Name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task JobWaitingForItsRate_GivesItsConcurrencySlotBack()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("report", options => options
            .LimitConcurrency(1)
            .LimitRate(1, TimeSpan.FromMinutes(1))));
        await host.Client.EnqueueAsync<RecordingJob>();
        string second = await host.Client.EnqueueAsync<RecordingJob>();

        await host.RunDueJobsAsync();

        Assert.Single(_probe.Runs);
        Assert.Equal(JobState.Scheduled, (await host.GetJobAsync(second)).State);
        string slot = KairoLocks.ConcurrencySlot("report", string.Empty, 0);
        Assert.Null(await host.Storage.GetLockOwnerAsync(slot, host.Time.GetUtcNow(), CancellationToken.None));
    }

    [Fact]
    public void LimitRate_OutOfRange_Throws()
    {
        JobOptions options = new JobOptions();

        Assert.Throws<ArgumentOutOfRangeException>(() => options.LimitRate(0, TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.LimitRate(10, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.LimitRate(10, TimeSpan.FromMinutes(1), burst: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.LimitRate(10, TimeSpan.FromMinutes(1), burst: 11));
    }

    [Fact]
    public void PerKeyLimit_OnAJobWithoutThatPayload_Throws()
    {
        ArgumentException withoutPayload = Assert.Throws<ArgumentException>(() => KairoTestHost.Create(kairo => kairo
            .AddJob<RecordingJob>("report", options => options.LimitRate<Greeting>(greeting => greeting.Name, 1, TimeSpan.FromMinutes(1)))));
        Assert.Contains("rate limit cannot have a key", withoutPayload.Message, StringComparison.Ordinal);

        ArgumentException otherPayload = Assert.Throws<ArgumentException>(() => KairoTestHost.Create(kairo => kairo
            .AddJob<GreetingJob, Greeting>("greet", options => options.LimitRate<string>(name => name, 1, TimeSpan.FromMinutes(1)))));
        Assert.Contains("rate limit key reads 'String'", otherPayload.Message, StringComparison.Ordinal);
    }

    private KairoTestHost CreateHost(Action<KairoBuilder> configure) =>
        KairoTestHost.Create(configure, services => services.AddSingleton(_probe));
}
