using Kairo.Internal;
using Kairo.Storage;
using Kairo.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kairo.Core.Tests;

/// <summary>
/// Heartbeats, leader election and dead server cleanup, with several servers on one storage
/// and a fake clock. Each heartbeat is called by hand.
/// </summary>
public sealed class ServerCoordinatorTests : IDisposable
{
    private static readonly TimeSpan s_heartbeatInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_serverTimeout = TimeSpan.FromMinutes(1);

    private readonly InMemoryJobStorage _storage = new InMemoryJobStorage();
    private readonly FakeTimeProvider _time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly List<ServiceProvider> _providers = new List<ServiceProvider>();

    [Fact]
    public async Task FirstServer_BecomesTheLeader_AndBothAreRegistered()
    {
        TestServer a = CreateServer("a");
        TestServer b = CreateServer("b");

        await a.Coordinator.BeatAsync(CancellationToken.None);
        await b.Coordinator.BeatAsync(CancellationToken.None);

        Assert.True(a.Coordinator.IsLeader);
        Assert.False(b.Coordinator.IsLeader);
        Assert.True(a.Coordinator.FirstBeat.IsCompleted);

        IReadOnlyList<ServerRecord> servers = await _storage.GetServersAsync(CancellationToken.None);
        Assert.Equal(2, servers.Count);
        ServerRecord recordOfA = Assert.Single(servers, server => server.Id == a.Context.Owner);
        Assert.Equal("a", recordOfA.Name);
        Assert.Equal("shop", recordOfA.ApplicationName);
        Assert.Equal(new[] { KairoOptions.DefaultQueue }, recordOfA.Queues);
        Assert.Equal(10, recordOfA.WorkerCount);
    }

    [Fact]
    public async Task Leader_KeepsLeading_WhileItBeats()
    {
        TestServer a = CreateServer("a");
        TestServer b = CreateServer("b");
        await a.Coordinator.BeatAsync(CancellationToken.None);

        for (int i = 0; i < 10; i++)
        {
            _time.Advance(s_heartbeatInterval);
            await a.Coordinator.BeatAsync(CancellationToken.None);
            await b.Coordinator.BeatAsync(CancellationToken.None);
        }

        Assert.True(a.Coordinator.IsLeader);
        Assert.False(b.Coordinator.IsLeader);
    }

    [Fact]
    public async Task DeadLeader_IsReplaced_AfterTheServerTimeout()
    {
        TestServer a = CreateServer("a");
        TestServer b = CreateServer("b");
        await a.Coordinator.BeatAsync(CancellationToken.None);

        // A stops beating. Its leadership holds until the server timeout.
        _time.Advance(s_serverTimeout - TimeSpan.FromSeconds(1));
        await b.Coordinator.BeatAsync(CancellationToken.None);
        Assert.False(b.Coordinator.IsLeader);

        _time.Advance(TimeSpan.FromSeconds(1));
        await b.Coordinator.BeatAsync(CancellationToken.None);
        Assert.True(b.Coordinator.IsLeader);

        // A comes back and finds that it lost the leadership.
        await a.Coordinator.BeatAsync(CancellationToken.None);
        Assert.False(a.Coordinator.IsLeader);
    }

    [Fact]
    public async Task Leader_RemovesADeadServer_AndItsJobsCanRunElsewhereAtOnce()
    {
        TestServer a = CreateServer("a");
        TestServer b = CreateServer("b");
        await a.Coordinator.BeatAsync(CancellationToken.None);
        await b.Coordinator.BeatAsync(CancellationToken.None);

        // B takes a job with a 5-minute lease, then dies.
        await _storage.CreateAsync(NewJob("job"), CancellationToken.None);
        await _storage.AcquireAsync(Request(b.Context.Owner, TimeSpan.FromMinutes(5)), CancellationToken.None);

        _time.Advance(s_serverTimeout + TimeSpan.FromSeconds(1));
        await a.Coordinator.BeatAsync(CancellationToken.None);

        ServerRecord remaining = Assert.Single(await _storage.GetServersAsync(CancellationToken.None));
        Assert.Equal(a.Context.Owner, remaining.Id);

        // Long before B's lease would have expired.
        JobRecord rescued = Assert.Single(await _storage.AcquireAsync(Request(a.Context.Owner, TimeSpan.FromMinutes(5)), CancellationToken.None));
        Assert.Equal("job", rescued.Id);
        Assert.Equal(2, rescued.Attempt);
    }

    [Fact]
    public async Task NonLeader_DoesNotRemoveDeadServers()
    {
        TestServer a = CreateServer("a");
        TestServer b = CreateServer("b");
        TestServer c = CreateServer("c");
        await a.Coordinator.BeatAsync(CancellationToken.None);
        await b.Coordinator.BeatAsync(CancellationToken.None);
        await c.Coordinator.BeatAsync(CancellationToken.None);

        // C dies; A still leads but has not beaten yet, so only B beats.
        _time.Advance(s_serverTimeout - TimeSpan.FromSeconds(5));
        await a.Coordinator.BeatAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(10));
        await b.Coordinator.BeatAsync(CancellationToken.None);

        Assert.Equal(3, (await _storage.GetServersAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Resign_LetsAnotherServerLeadAtOnce_AndTheResignedServerNeverLeadsAgain()
    {
        TestServer a = CreateServer("a");
        TestServer b = CreateServer("b");
        await a.Coordinator.BeatAsync(CancellationToken.None);

        await a.Coordinator.ResignAsync(CancellationToken.None);
        Assert.False(a.Coordinator.IsLeader);

        await b.Coordinator.BeatAsync(CancellationToken.None);
        Assert.True(b.Coordinator.IsLeader);

        // Even when the lock is free again, a resigned server only beats.
        await b.Coordinator.ResignAsync(CancellationToken.None);
        await a.Coordinator.BeatAsync(CancellationToken.None);
        Assert.False(a.Coordinator.IsLeader);
    }

    [Fact]
    public async Task Leave_RemovesTheServerFromTheRegistry()
    {
        TestServer a = CreateServer("a");
        await a.Coordinator.BeatAsync(CancellationToken.None);

        await a.Coordinator.LeaveAsync(CancellationToken.None);

        Assert.Empty(await _storage.GetServersAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ServersOfAnotherApplication_ElectTheirOwnLeader()
    {
        TestServer shop = CreateServer("shop-1", applicationName: "shop");
        TestServer billing = CreateServer("billing-1", applicationName: "billing");

        await shop.Coordinator.BeatAsync(CancellationToken.None);
        await billing.Coordinator.BeatAsync(CancellationToken.None);

        Assert.True(shop.Coordinator.IsLeader);
        Assert.True(billing.Coordinator.IsLeader);
        Assert.NotEqual(shop.Coordinator.LeaderLockName, billing.Coordinator.LeaderLockName);
    }

    public void Dispose()
    {
        foreach (ServiceProvider provider in _providers)
        {
            provider.Dispose();
        }
    }

    private TestServer CreateServer(string name, string applicationName = "shop")
    {
        ServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddKairo(kairo => kairo
            .UseStorage(serviceProvider => _storage)
            .Configure(options =>
            {
                options.ServerName = name;
                options.ApplicationName = applicationName;
                options.HeartbeatInterval = s_heartbeatInterval;
                options.ServerTimeout = s_serverTimeout;
            }));

        ServiceProvider provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return new TestServer(provider.GetRequiredService<ServerCoordinator>(), provider.GetRequiredService<KairoServerContext>());
    }

    private AcquireRequest Request(string owner, TimeSpan lease)
    {
        return new AcquireRequest(new[] { KairoOptions.DefaultQueue }, 10, owner, _time.GetUtcNow(), lease);
    }

    private JobRecord NewJob(string id)
    {
        DateTimeOffset now = _time.GetUtcNow();
        return new JobRecord
        {
            Id = id,
            Name = "test-job",
            Queue = KairoOptions.DefaultQueue,
            State = JobState.Enqueued,
            CreatedAt = now,
            DueAt = now,
            MaxAttempts = 3,
        };
    }

    private sealed record TestServer(ServerCoordinator Coordinator, KairoServerContext Context);
}
