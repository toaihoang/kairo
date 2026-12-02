using Kairo.Internal;
using Kairo.Storage;
using Kairo.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kairo.Core.Tests;

/// <summary>Retention: the leader deletes finished jobs once they are older than their state's retention.</summary>
public sealed class JobCleanerTests : IDisposable
{
    private readonly InMemoryJobStorage _storage = new InMemoryJobStorage();
    private readonly FakeTimeProvider _time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly List<ServiceProvider> _providers = new List<ServiceProvider>();

    [Fact]
    public async Task CleanUp_DeletesEachStateAfterItsOwnRetention()
    {
        ServiceProvider provider = CreateProvider();
        await BecomeLeaderAsync(provider);
        await FinishAsync("succeeded", JobState.Succeeded);
        await FinishAsync("cancelled", JobState.Cancelled);
        await FinishAsync("dead", JobState.DeadLettered);
        JobCleaner cleaner = provider.GetRequiredService<JobCleaner>();

        _time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(0, await cleaner.CleanUpAsync(CancellationToken.None));

        // Succeeded and cancelled jobs are kept for a day, dead-lettered ones for 30 days.
        _time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(2, await cleaner.CleanUpAsync(CancellationToken.None));
        Assert.Null(await _storage.GetAsync("succeeded", CancellationToken.None));
        Assert.Null(await _storage.GetAsync("cancelled", CancellationToken.None));
        Assert.NotNull(await _storage.GetAsync("dead", CancellationToken.None));

        _time.Advance(TimeSpan.FromDays(30));
        Assert.Equal(1, await cleaner.CleanUpAsync(CancellationToken.None));
        Assert.Null(await _storage.GetAsync("dead", CancellationToken.None));
    }

    [Fact]
    public async Task CleanUp_KeepsJobsForever_WhenTheRetentionIsEmpty()
    {
        ServiceProvider provider = CreateProvider(options => options.SucceededJobRetention = null);
        await BecomeLeaderAsync(provider);
        await FinishAsync("succeeded", JobState.Succeeded);

        _time.Advance(TimeSpan.FromDays(3650));

        Assert.Equal(0, await provider.GetRequiredService<JobCleaner>().CleanUpAsync(CancellationToken.None));
        Assert.NotNull(await _storage.GetAsync("succeeded", CancellationToken.None));
    }

    [Fact]
    public async Task CleanUp_DeletesABacklogLargerThanOneBatch()
    {
        ServiceProvider provider = CreateProvider();
        await BecomeLeaderAsync(provider);
        int count = JobCleaner.BatchSize + 500;
        for (int i = 0; i < count; i++)
        {
            await FinishAsync("job-" + i, JobState.Succeeded);
        }

        _time.Advance(TimeSpan.FromDays(2));

        Assert.Equal(count, await provider.GetRequiredService<JobCleaner>().CleanUpAsync(CancellationToken.None));
        Assert.Empty(await _storage.ListJobsAsync(new JobQuery(), CancellationToken.None));
    }

    [Fact]
    public async Task Run_CleansOnlyOnTheLeader()
    {
        // Another server leads, for a long time.
        DateTimeOffset now = _time.GetUtcNow();
        await _storage.TryAcquireLockAsync(KairoLocks.Leader("cleaning"), "other-server", now, now.AddYears(1), CancellationToken.None);
        ServiceProvider provider = CreateProvider();
        ServerCoordinator coordinator = provider.GetRequiredService<ServerCoordinator>();
        await coordinator.BeatAsync(CancellationToken.None);
        Assert.False(coordinator.IsLeader);

        await FinishAsync("succeeded", JobState.Succeeded);
        _time.Advance(TimeSpan.FromDays(2));

        using CancellationTokenSource stop = new CancellationTokenSource();
        Task run = Task.Run(() => provider.GetRequiredService<JobCleaner>().RunAsync(stop.Token));
        await Task.Delay(200);
        await stop.CancelAsync();
        await run;

        Assert.NotNull(await _storage.GetAsync("succeeded", CancellationToken.None));
    }

    [Fact]
    public async Task CleanUp_DeletesCompletedBatchesAfterTheirRetention_AndKeepsRunningOnes()
    {
        ServiceProvider provider = CreateProvider(options => options.SucceededJobRetention = null);
        await BecomeLeaderAsync(provider);
        DateTimeOffset now = _time.GetUtcNow();
        JobRecord runningJob = new JobRecord { Id = "running-job", Name = "test-job", Queue = "running-job", State = JobState.Enqueued, CreatedAt = now, DueAt = now, MaxAttempts = 1, BatchId = "running" };
        await _storage.CreateBatchAsync(new BatchRecord { Id = "running", CreatedAt = now, JobCount = 1 }, new[] { runningJob }, CancellationToken.None);
        await _storage.CreateBatchAsync(new BatchRecord { Id = "done", CreatedAt = now, JobCount = 1 }, new[] { runningJob with { Id = "done-job", Queue = "done-job", BatchId = "done" } }, CancellationToken.None);
        await _storage.AcquireAsync(new AcquireRequest(new[] { "done-job" }, 1, "worker", now, TimeSpan.FromMinutes(1)), CancellationToken.None);
        await _storage.TransitionAsync(new JobTransition { JobId = "done-job", Owner = "worker", NewState = JobState.Succeeded, Now = now }, CancellationToken.None);
        JobCleaner cleaner = provider.GetRequiredService<JobCleaner>();

        // Completed batches are kept for 7 days.
        _time.Advance(TimeSpan.FromDays(6));
        await cleaner.CleanUpAsync(CancellationToken.None);
        Assert.NotNull(await _storage.GetBatchAsync("done", CancellationToken.None));

        _time.Advance(TimeSpan.FromDays(2));
        await cleaner.CleanUpAsync(CancellationToken.None);
        Assert.Null(await _storage.GetBatchAsync("done", CancellationToken.None));
        Assert.NotNull(await _storage.GetBatchAsync("running", CancellationToken.None));
        Assert.NotNull(await _storage.GetAsync("done-job", CancellationToken.None));
    }

    public void Dispose()
    {
        foreach (ServiceProvider provider in _providers)
        {
            provider.Dispose();
        }
    }

    private ServiceProvider CreateProvider(Action<KairoOptions>? configure = null)
    {
        ServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddKairo(kairo => kairo
            .UseStorage(serviceProvider => _storage)
            .Configure(options =>
            {
                options.ApplicationName = "cleaning";
                if (configure is not null)
                {
                    configure(options);
                }
            }));

        ServiceProvider provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    private static async Task BecomeLeaderAsync(ServiceProvider provider)
    {
        ServerCoordinator coordinator = provider.GetRequiredService<ServerCoordinator>();
        await coordinator.BeatAsync(CancellationToken.None);
        Assert.True(coordinator.IsLeader);
    }

    /// <summary>Creates a job in a queue of its own and finishes it now.</summary>
    private async Task FinishAsync(string id, JobState state)
    {
        DateTimeOffset now = _time.GetUtcNow();
        JobRecord job = new JobRecord
        {
            Id = id,
            Name = "test-job",
            Queue = id,
            State = JobState.Enqueued,
            CreatedAt = now,
            DueAt = now,
            MaxAttempts = 1,
        };
        await _storage.CreateAsync(job, CancellationToken.None);
        await _storage.AcquireAsync(new AcquireRequest(new[] { id }, 1, "worker", now, TimeSpan.FromMinutes(1)), CancellationToken.None);
        await _storage.TransitionAsync(new JobTransition { JobId = id, Owner = "worker", NewState = state, Now = now }, CancellationToken.None);
    }
}
