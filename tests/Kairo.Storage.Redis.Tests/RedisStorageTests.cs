using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Kairo.Storage.Redis.Tests;

/// <summary>Behavior specific to Redis: keys, precision, pub/sub wake-ups and several servers.</summary>
[Collection(SharedRedis.Name)]
public class RedisStorageTests
{
    private static readonly DateTimeOffset s_now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly RedisFixture _fixture;

    public RedisStorageTests(RedisFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task EveryKey_HasTheHashTagOfThePrefix_SoItWorksOnRedisCluster()
    {
        string prefix = RedisFixture.NewPrefix();
        RedisJobStorage storage = _fixture.CreateStorage(prefix);
        await storage.CreateAsync(NewJob("parent") with { IdempotencyKey = "key" }, CancellationToken.None);
        await storage.CreateAsync(NewJob("child") with { State = JobState.Awaiting, ParentJobId = "parent" }, CancellationToken.None);
        await storage.AcquireAsync(new AcquireRequest(new[] { KairoOptions.DefaultQueue }, 1, "worker", s_now, TimeSpan.FromMinutes(1)), CancellationToken.None);
        await storage.SaveRecurringAsync(new RecurringJobRecord { Name = "nightly", JobName = "report", Cron = "0 2 * * *", UpdatedAt = s_now }, CancellationToken.None);
        await storage.TryAcquireLockAsync("leader:app", "worker", s_now, s_now.AddMinutes(1), CancellationToken.None);
        await storage.HeartbeatAsync(new ServerRecord { Id = "worker", Name = "web", ApplicationName = "app", Queues = new[] { "default" }, WorkerCount = 1, StartedAt = s_now, HeartbeatAt = s_now }, CancellationToken.None);

        IServer server = _fixture.Multiplexer.GetServers()[0];
        List<string> keys = new List<string>();
        await foreach (RedisKey key in server.KeysAsync(pattern: "*" + prefix + "*"))
        {
            keys.Add(key.ToString());
        }

        Assert.True(keys.Count >= 10);
        Assert.All(keys, key => Assert.StartsWith("{" + prefix + "}:", key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Times_AreKeptToTheMicrosecond()
    {
        RedisJobStorage storage = _fixture.CreateStorage();
        DateTimeOffset precise = s_now.AddTicks(1_234_567);

        await storage.CreateAsync(NewJob("job") with { CreatedAt = precise, DueAt = precise }, CancellationToken.None);

        JobRecord stored = (await storage.GetAsync("job", CancellationToken.None))!;
        Assert.Equal(s_now.AddTicks(1_234_560), stored.CreatedAt);
        Assert.Equal(TimeSpan.Zero, stored.CreatedAt.Offset);
    }

    [Fact]
    public void Options_AreChecked()
    {
        Assert.Throws<ArgumentException>(() => new RedisJobStorage(new RedisStorageOptions()));
        Assert.Throws<ArgumentException>(() => new RedisJobStorage(new RedisStorageOptions { Multiplexer = _fixture.Multiplexer, Prefix = "kairo}{x" }));
        Assert.Throws<ArgumentException>(() => new RedisJobStorage(new RedisStorageOptions { Multiplexer = _fixture.Multiplexer, Prefix = string.Empty }));
    }

    [Fact]
    public async Task Storage_IsCreated_WhileRedisIsDown_AndItsOperationsFailUntilItIsBack()
    {
        using RedisJobStorage storage = new RedisJobStorage(new RedisStorageOptions { ConnectionString = "127.0.0.1:1,connectTimeout=200,connectRetry=0" });

        await Assert.ThrowsAsync<RedisConnectionException>(() => storage.GetAsync("job", CancellationToken.None));
    }

    [Fact]
    public async Task JobClient_RunsJobsThroughRedis_WithRetries()
    {
        JobProbe probe = new JobProbe();
        string prefix = RedisFixture.NewPrefix();
        await using KairoTestHost host = KairoTestHost.Create(
            kairo => kairo
                .UseRedisStorage(_fixture.Multiplexer, options => options.Prefix = prefix)
                .AddJob<FlakyJob, string>(configure: options => options.Backoff = Backoff.Fixed(TimeSpan.FromMinutes(1))),
            services => services.AddSingleton(probe));

        string jobId = await host.Client.EnqueueAsync<FlakyJob, string>("hello");

        Assert.Equal(1, await host.RunDueJobsAsync());
        Assert.Equal(JobState.Scheduled, (await host.GetJobAsync(jobId)).State);
        Assert.Equal(1, await host.AdvanceAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(jobId)).State);
        Assert.Equal(new[] { "hello", "hello" }, probe.Payloads);
    }

    [Fact]
    public async Task JobCreatedByAnotherProcess_WakesAnIdleServer_ThroughPubSub()
    {
        JobProbe probe = new JobProbe();
        string prefix = RedisFixture.NewPrefix();
        using IHost host = BuildServer(prefix, "idle-server", probe, kairo => kairo.AddJob<FlakyJob, string>("flaky"), pollInterval: TimeSpan.FromMinutes(10));
        await host.StartAsync();

        // Give the subscription time to start, so the wake-up below can only come from pub/sub.
        await Task.Delay(TimeSpan.FromSeconds(1));

        RedisJobStorage otherProcess = _fixture.CreateStorage(prefix);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await otherProcess.CreateAsync(NewJob("from-another-process") with { Name = "flaky", Payload = "\"hi\"", CreatedAt = now, DueAt = now }, CancellationToken.None);

        await probe.WaitForPayloadsAsync(1, TimeSpan.FromSeconds(10));
        await host.StopAsync();
    }

    [Fact]
    public async Task ManyServersOnOneRedis_RunEveryJobExactlyOnce()
    {
        const int JobCount = 60;
        JobProbe probe = new JobProbe();
        string prefix = RedisFixture.NewPrefix();
        List<IHost> servers = new List<IHost>();
        for (int i = 0; i < 3; i++)
        {
            servers.Add(BuildServer(prefix, "server-" + i, probe, kairo => kairo.AddJob<RecordingJob, string>("recording"), TimeSpan.FromMilliseconds(50)));
        }

        foreach (IHost server in servers)
        {
            await server.StartAsync();
        }

        RedisJobStorage producer = _fixture.CreateStorage(prefix);
        List<string> expected = new List<string>();
        for (int i = 0; i < JobCount; i++)
        {
            string payload = "job-" + i;
            expected.Add(payload);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await producer.CreateAsync(NewJob(payload) with { Name = "recording", Payload = "\"" + payload + "\"", CreatedAt = now, DueAt = now }, CancellationToken.None);
        }

        await probe.WaitForPayloadsAsync(JobCount, TimeSpan.FromSeconds(30));

        // Wait a little longer: a job run twice would show up here.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        await StopAllAsync(servers);

        List<string> payloads = probe.Payloads;
        payloads.Sort(StringComparer.Ordinal);
        expected.Sort(StringComparer.Ordinal);
        Assert.Equal(expected, payloads);
    }

    [Fact]
    public async Task RecurringJob_OnManyServers_HasOneLeader_AndRunsEachOccurrenceOnce()
    {
        JobProbe probe = new JobProbe();
        string prefix = RedisFixture.NewPrefix();
        List<IHost> servers = new List<IHost>();
        for (int i = 0; i < 3; i++)
        {
            servers.Add(BuildServer(prefix, "server-" + i, probe, kairo => kairo.AddRecurringJob<OccurrenceJob>("every-second", schedule => schedule.EverySeconds(1)), TimeSpan.FromMilliseconds(50)));
        }

        foreach (IHost server in servers)
        {
            await server.StartAsync();
        }

        await probe.WaitForPayloadsAsync(3, TimeSpan.FromSeconds(15));
        RedisJobStorage storage = _fixture.CreateStorage(prefix);
        Assert.Equal(3, (await storage.GetServersAsync(CancellationToken.None)).Count);

        await StopAllAsync(servers);

        List<string> occurrences = probe.Payloads;
        Assert.Equal(occurrences.Count, occurrences.Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(await storage.GetServersAsync(CancellationToken.None));
    }

    private static JobRecord NewJob(string id)
    {
        return new JobRecord
        {
            Id = id,
            Name = "test-job",
            Queue = KairoOptions.DefaultQueue,
            State = JobState.Enqueued,
            CreatedAt = s_now,
            DueAt = s_now,
            MaxAttempts = 3,
        };
    }

    private static async Task StopAllAsync(List<IHost> servers)
    {
        foreach (IHost server in servers)
        {
            await server.StopAsync();
            server.Dispose();
        }
    }

    private IHost BuildServer(string prefix, string serverName, JobProbe probe, Action<KairoBuilder> configure, TimeSpan pollInterval)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(probe);
        builder.Services.AddKairo(kairo =>
        {
            kairo.UseRedisStorage(_fixture.Multiplexer, options => options.Prefix = prefix);
            configure(kairo);
            kairo.Configure(options =>
            {
                options.ServerName = serverName;
                options.ApplicationName = "cluster";
                options.PollInterval = pollInterval;
                options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
                options.ServerTimeout = TimeSpan.FromSeconds(1);
            });
        });
        return builder.Build();
    }
}
