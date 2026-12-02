using Kairo.Storage;
using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kairo.Core.Tests;

public class ConcurrencyLimitTests
{
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_waitTimeout = TimeSpan.FromSeconds(15);

    private readonly JobProbe _probe = new JobProbe();

    [Fact]
    public async Task JobWhoseSlotIsTaken_WaitsWithoutUsingAnAttempt_ThenRunsWhenTheSlotIsFree()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("report", options => options.LimitConcurrency(1)));
        DateTimeOffset now = host.Time.GetUtcNow();
        string slot = KairoLocks.ConcurrencySlot("report", string.Empty, 0);
        await host.Storage.TryAcquireLockAsync(slot, "another-run", now, now.AddHours(1), CancellationToken.None);

        string jobId = await host.Client.EnqueueAsync<RecordingJob>();
        Assert.Equal(1, await host.RunDueJobsAsync());

        JobRecord waiting = await host.GetJobAsync(jobId);
        Assert.Equal(JobState.Scheduled, waiting.State);
        Assert.Equal(0, waiting.Attempt);
        Assert.Equal(now + s_retryDelay, waiting.DueAt);
        Assert.Empty(_probe.Runs);

        IReadOnlyList<JobHistoryEntry> history = await host.Storage.GetHistoryAsync(jobId, CancellationToken.None);
        Assert.Contains("concurrency limit of 1 is reached", history[history.Count - 1].Reason, StringComparison.Ordinal);

        await host.Storage.ReleaseLockAsync(slot, "another-run", CancellationToken.None);
        Assert.Equal(1, await host.AdvanceAsync(s_retryDelay));

        JobRecord done = await host.GetJobAsync(jobId);
        Assert.Equal(JobState.Succeeded, done.State);
        Assert.Equal(1, done.Attempt);
        Assert.Single(_probe.Runs);
    }

    [Fact]
    public async Task PerKeyLimit_OnlyHoldsBackJobsWithTheSameKey()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo
            .AddJob<GreetingJob, Greeting>("greet", options => options.LimitConcurrency<Greeting>(greeting => greeting.Name, 1)));
        DateTimeOffset now = host.Time.GetUtcNow();
        await host.Storage.TryAcquireLockAsync(KairoLocks.ConcurrencySlot("greet", "alice", 0), "another-run", now, now.AddHours(1), CancellationToken.None);

        string aliceJob = await host.Client.EnqueueAsync<GreetingJob, Greeting>(new Greeting("alice"));
        string bobJob = await host.Client.EnqueueAsync<GreetingJob, Greeting>(new Greeting("bob"));
        await host.RunDueJobsAsync();

        Assert.Equal(JobState.Scheduled, (await host.GetJobAsync(aliceJob)).State);
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(bobJob)).State);
        Assert.Equal(new[] { new Greeting("bob") }, _probe.Payloads);
    }

    [Fact]
    public async Task LimitOfTwo_LetsASecondJobRun_WhileOneSlotIsTaken()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("report", options => options.LimitConcurrency(2)));
        DateTimeOffset now = host.Time.GetUtcNow();
        await host.Storage.TryAcquireLockAsync(KairoLocks.ConcurrencySlot("report", string.Empty, 0), "another-run", now, now.AddHours(1), CancellationToken.None);

        string jobId = await host.Client.EnqueueAsync<RecordingJob>();
        await host.RunDueJobsAsync();

        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(jobId)).State);
    }

    [Fact]
    public async Task SlotOfACrashedWorker_FreesItselfWhenItExpires()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>("report", options => options.LimitConcurrency(1)));
        DateTimeOffset now = host.Time.GetUtcNow();

        // A worker took the slot and crashed: nobody releases it, it only expires.
        await host.Storage.TryAcquireLockAsync(KairoLocks.ConcurrencySlot("report", string.Empty, 0), "crashed-run", now, now.AddSeconds(30), CancellationToken.None);

        string jobId = await host.Client.EnqueueAsync<RecordingJob>();
        await host.RunDueJobsAsync();
        await host.AdvanceAsync(s_retryDelay);
        Assert.Equal(JobState.Scheduled, (await host.GetJobAsync(jobId)).State);

        await host.AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(jobId)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Slot_IsReleased_WhenTheJobEnds(bool fails)
    {
        _probe.FailUntilAttempt = 0;
        if (fails)
        {
            _probe.FailUntilAttempt = int.MaxValue;
        }

        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<FailingJob>("report", options =>
        {
            options.LimitConcurrency(1);
            options.MaxAttempts = 1;
        }));

        await host.Client.EnqueueAsync<FailingJob>();
        await host.RunDueJobsAsync();

        string? owner = await host.Storage.GetLockOwnerAsync(KairoLocks.ConcurrencySlot("report", string.Empty, 0), host.Time.GetUtcNow(), CancellationToken.None);
        Assert.Null(owner);
    }

    [Fact]
    public async Task Mutex_RunsOneJobAtATime_OnARealServer()
    {
        _probe.SlowJobDuration = TimeSpan.FromMilliseconds(100);
        using IHost host = BuildHost(kairo => kairo.AddJob<SlowJob>("slow", options =>
        {
            options.LimitConcurrency(1);
            options.ConcurrencyRetryDelay = TimeSpan.FromMilliseconds(50);
        }));
        await host.StartAsync();

        IJobClient client = host.Services.GetRequiredService<IJobClient>();
        for (int i = 0; i < 4; i++)
        {
            await client.EnqueueAsync<SlowJob>();
        }

        await _probe.WaitForRunsAsync(4, s_waitTimeout);
        await host.StopAsync();

        Assert.Equal(1, _probe.MaxRunning);
    }

    [Fact]
    public async Task PerKeyLimit_RunsDifferentKeysInParallel_AndOneJobPerKey_OnARealServer()
    {
        KeyedRunTracker tracker = new KeyedRunTracker();
        using IHost host = BuildHost(
            kairo => kairo.AddJob<KeyedSlowJob, Greeting>("keyed", options =>
            {
                options.LimitConcurrency<Greeting>(greeting => greeting.Name, 1);
                options.ConcurrencyRetryDelay = TimeSpan.FromMilliseconds(50);
            }),
            services => services.AddSingleton(tracker));
        await host.StartAsync();

        IJobClient client = host.Services.GetRequiredService<IJobClient>();
        foreach (string name in new[] { "alice", "alice", "alice", "bob", "bob", "bob" })
        {
            await client.EnqueueAsync<KeyedSlowJob, Greeting>(new Greeting(name));
        }

        await tracker.WaitForRunsAsync(6, s_waitTimeout);
        await host.StopAsync();

        Assert.Equal(1, tracker.MaxRunningPerKey);
        Assert.Equal(2, tracker.MaxRunningInTotal);
    }

    [Fact]
    public void InvalidLimits_FailAtRegistration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateHost(kairo => kairo.AddJob<RecordingJob>(configure: options => options.LimitConcurrency(0))));
        Assert.Throws<ArgumentException>(() => CreateHost(kairo => kairo.AddJob<RecordingJob>(configure: options => options.LimitConcurrency<Greeting>(greeting => greeting.Name))));
        Assert.Throws<ArgumentException>(() => CreateHost(kairo => kairo.AddJob<GreetingJob, Greeting>(configure: options => options.LimitConcurrency<string>(text => text))));
        Assert.Throws<ArgumentException>(() => CreateHost(kairo => kairo.AddJob<RecordingJob>(configure: options =>
        {
            options.LimitConcurrency(1);
            options.ConcurrencyRetryDelay = TimeSpan.Zero;
        })));
    }

    [Fact]
    public void SlotName_OfALongKey_FitsTheStorages_AndIsStable()
    {
        string longKey = new string('x', 1000);

        string name = KairoLocks.ConcurrencySlot("import", longKey, 3);

        Assert.True(name.Length <= 300, $"The name has {name.Length} characters.");
        Assert.Equal(name, KairoLocks.ConcurrencySlot("import", longKey, 3));
        Assert.NotEqual(name, KairoLocks.ConcurrencySlot("import", longKey + "y", 3));
        Assert.Equal("concurrency:import:customer-42:0", KairoLocks.ConcurrencySlot("import", "customer-42", 0));
    }

    private KairoTestHost CreateHost(Action<KairoBuilder> configure)
    {
        return KairoTestHost.Create(configure, services => services.AddSingleton(_probe));
    }

    private IHost BuildHost(Action<KairoBuilder> configure, Action<IServiceCollection>? configureServices = null)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_probe);
        if (configureServices is not null)
        {
            configureServices(builder.Services);
        }

        builder.Services.AddKairo(kairo =>
        {
            kairo.UseInMemoryStorage();
            kairo.Configure(options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(20);
                options.Queues[KairoOptions.DefaultQueue].WorkerCount = 6;
            });
            configure(kairo);
        });
        return builder.Build();
    }
}

/// <summary>Counts how many keyed jobs run at once, per key and in total.</summary>
public sealed class KeyedRunTracker
{
    private readonly Lock _lock = new Lock();
    private readonly Dictionary<string, int> _runningPerKey = new Dictionary<string, int>(StringComparer.Ordinal);
    private int _runningInTotal;
    private int _finished;

    public int MaxRunningPerKey { get; private set; }

    public int MaxRunningInTotal { get; private set; }

    public void Enter(string key)
    {
        lock (_lock)
        {
            int running = _runningPerKey.GetValueOrDefault(key) + 1;
            _runningPerKey[key] = running;
            _runningInTotal++;
            MaxRunningPerKey = Math.Max(MaxRunningPerKey, running);
            MaxRunningInTotal = Math.Max(MaxRunningInTotal, _runningInTotal);
        }
    }

    public void Exit(string key)
    {
        lock (_lock)
        {
            _runningPerKey[key] = _runningPerKey[key] - 1;
            _runningInTotal--;
            _finished++;
        }
    }

    public async Task WaitForRunsAsync(int count, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new CancellationTokenSource(timeout);
        while (true)
        {
            lock (_lock)
            {
                if (_finished >= count)
                {
                    return;
                }
            }

            await Task.Delay(10, deadline.Token);
        }
    }
}

/// <summary>Takes 100 ms of real time and reports itself to the <see cref="KeyedRunTracker"/>.</summary>
public sealed class KeyedSlowJob : IJob<Greeting>
{
    private readonly KeyedRunTracker _tracker;

    public KeyedSlowJob(KeyedRunTracker tracker)
    {
        _tracker = tracker;
    }

    public async Task ExecuteAsync(Greeting payload, JobContext context, CancellationToken cancellationToken)
    {
        _tracker.Enter(payload.Name);
        try
        {
            await Task.Delay(100, cancellationToken);
        }
        finally
        {
            _tracker.Exit(payload.Name);
        }
    }
}
