using System.Diagnostics.Metrics;
using Kairo.Internal;
using Kairo.Storage;
using Kairo.Storage.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kairo.Core.Tests;

/// <summary>Runs the real hosted server with real time, using short intervals.</summary>
public class KairoServerTests
{
    private static readonly TimeSpan s_waitTimeout = TimeSpan.FromSeconds(10);

    private readonly JobProbe _probe = new JobProbe();

    [Fact]
    public async Task Server_RunsAtMostWorkerCountJobsAtOnce()
    {
        using IHost host = BuildHost(kairo => kairo
            .AddJob<SlowJob>()
            .Configure(options => options.Queues[KairoOptions.DefaultQueue].WorkerCount = 2));
        await host.StartAsync();

        IJobClient client = host.Services.GetRequiredService<IJobClient>();
        for (int i = 0; i < 6; i++)
        {
            await client.EnqueueAsync<SlowJob>();
        }

        await _probe.WaitForRunsAsync(6, s_waitTimeout);
        await host.StopAsync();

        Assert.Equal(2, _probe.MaxRunning);
    }

    [Fact]
    public async Task EnqueuedJob_WakesAnIdleWorker_WithoutWaitingForThePoll()
    {
        using IHost host = BuildHost(kairo => kairo
            .AddJob<RecordingJob>()
            .Configure(options => options.PollInterval = TimeSpan.FromMinutes(10)));
        await host.StartAsync();

        // Let the worker find the queue empty and start waiting.
        await Task.Delay(100);
        await host.Services.GetRequiredService<IJobClient>().EnqueueAsync<RecordingJob>();

        await _probe.WaitForRunsAsync(1, s_waitTimeout);
        await host.StopAsync();
    }

    [Fact]
    public async Task Stop_WaitsForRunningJobs()
    {
        _probe.SlowJobDuration = TimeSpan.FromMilliseconds(300);
        using IHost host = BuildHost(kairo => kairo.AddJob<SlowJob>());
        await host.StartAsync();

        string jobId = await host.Services.GetRequiredService<IJobClient>().EnqueueAsync<SlowJob>();
        await WaitForStateAsync(host, jobId, JobState.Processing);
        await host.StopAsync();

        Assert.Equal(JobState.Succeeded, (await GetJobAsync(host, jobId)).State);
    }

    [Fact]
    public async Task Stop_AfterTheShutdownTimeout_CancelsTheJob_AndGivesItBack()
    {
        using IHost host = BuildHost(kairo => kairo
            .AddJob<HangingJob>()
            .Configure(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(200)));
        await host.StartAsync();

        string jobId = await host.Services.GetRequiredService<IJobClient>().EnqueueAsync<HangingJob>();
        await _probe.Started.WaitAsync(s_waitTimeout);
        await host.StopAsync();

        JobRecord job = await GetJobAsync(host, jobId);
        Assert.Equal(JobState.Enqueued, job.State);
        Assert.Equal(0, job.Attempt);
        Assert.Null(job.LeaseOwner);
    }

    [Fact]
    public async Task RecurringJobs_AreScheduledOnlyByTheLeader()
    {
        // Another server of the same application leads, for a long time.
        InMemoryJobStorage storage = new InMemoryJobStorage();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await storage.TryAcquireLockAsync("leader:gated", "other-server", now, now.AddHours(1), CancellationToken.None);

        using IHost host = BuildHost(kairo => kairo
            .UseStorage(serviceProvider => storage)
            .AddRecurringJob<RecordingJob>("every-second", schedule => schedule.EverySeconds(1))
            .Configure(options =>
            {
                options.ApplicationName = "gated";
                options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
                options.ServerTimeout = TimeSpan.FromSeconds(1);
            }));
        await host.StartAsync();

        // Every second is due, but this server does not lead.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.Empty(_probe.Runs);

        // The leader stops; this server takes over on its next heartbeat.
        await storage.ReleaseLockAsync("leader:gated", "other-server", CancellationToken.None);
        await _probe.WaitForRunsAsync(1, s_waitTimeout);
        await host.StopAsync();

        Assert.All(_probe.Runs, run => Assert.Equal("every-second", run.RecurringJobName));
    }

    [Fact]
    public async Task StoppedServer_LeavesTheRegistry_AndGivesUpLeadership()
    {
        InMemoryJobStorage storage = new InMemoryJobStorage();
        using IHost host = BuildHost(kairo => kairo
            .UseStorage(serviceProvider => storage)
            .AddJob<RecordingJob>()
            .Configure(options => options.ApplicationName = "leaving"));
        await host.StartAsync();

        using CancellationTokenSource deadline = new CancellationTokenSource(s_waitTimeout);
        while ((await storage.GetServersAsync(CancellationToken.None)).Count == 0)
        {
            await Task.Delay(10, deadline.Token);
        }

        await host.StopAsync();

        Assert.Empty(await storage.GetServersAsync(CancellationToken.None));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(await storage.TryAcquireLockAsync("leader:leaving", "next-server", now, now.AddMinutes(1), CancellationToken.None));
    }

    [Fact]
    public async Task InvalidOptions_FailStartup()
    {
        using IHost host = BuildHost(kairo => kairo
            .AddJob<RecordingJob>()
            .Configure(options => options.Queues[KairoOptions.DefaultQueue].WorkerCount = 0));

        OptionsValidationException exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("WorkerCount", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LeaderGauge_ReportsOne_WhileTheServerLeads()
    {
        List<int> values = new List<int>();
        using MeterListener listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == KairoDiagnostics.MeterName && instrument.Name == "kairo.server.leader")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, state) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "kairo.server.name" && Equals(tag.Value, "gauge-server"))
                {
                    lock (values)
                    {
                        values.Add(value);
                    }
                }
            }
        });
        listener.Start();

        using IHost host = BuildHost(kairo => kairo
            .AddJob<RecordingJob>()
            .Configure(options =>
            {
                options.ServerName = "gauge-server";
                options.ApplicationName = "gauge-app";
            }));
        await host.StartAsync();

        ServerCoordinator coordinator = host.Services.GetRequiredService<ServerCoordinator>();
        using CancellationTokenSource deadline = new CancellationTokenSource(s_waitTimeout);
        while (!coordinator.IsLeader)
        {
            await Task.Delay(10, deadline.Token);
        }

        listener.RecordObservableInstruments();
        await host.StopAsync();

        lock (values)
        {
            Assert.Equal(new[] { 1 }, values);
        }
    }

    [Fact]
    public void Retention_IsBoundFromConfiguration()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kairo:SucceededJobRetention"] = "02:00:00",
                ["Kairo:DeadLetteredJobRetention"] = "36500.00:00:00",
            })
            .Build();

        ServiceCollection services = new ServiceCollection();
        services.AddKairo(configuration.GetSection(KairoOptions.SectionName), kairo => kairo.UseInMemoryStorage());
        using ServiceProvider provider = services.BuildServiceProvider();

        KairoOptions options = provider.GetRequiredService<IOptions<KairoOptions>>().Value;
        Assert.Equal(TimeSpan.FromHours(2), options.SucceededJobRetention);
        Assert.Equal(TimeSpan.FromDays(36500), options.DeadLetteredJobRetention);
        Assert.Equal(TimeSpan.FromDays(1), options.CancelledJobRetention);
    }

    [Fact]
    public async Task ZeroRetention_FailsStartup()
    {
        using IHost host = BuildHost(kairo => kairo
            .AddJob<RecordingJob>()
            .Configure(options => options.DeadLetteredJobRetention = TimeSpan.Zero));

        OptionsValidationException exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("DeadLetteredJobRetention", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerTimeout_ShorterThanTwoHeartbeats_FailsStartup()
    {
        using IHost host = BuildHost(kairo => kairo
            .AddJob<RecordingJob>()
            .Configure(options =>
            {
                options.HeartbeatInterval = TimeSpan.FromSeconds(30);
                options.ServerTimeout = TimeSpan.FromSeconds(59);
            }));

        OptionsValidationException exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("ServerTimeout", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Options_AreBoundFromConfiguration()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kairo:PollInterval"] = "00:00:03",
                ["Kairo:Queues:emails:WorkerCount"] = "4",
            })
            .Build();

        ServiceCollection services = new ServiceCollection();
        services.AddKairo(configuration.GetSection(KairoOptions.SectionName), kairo => kairo.UseInMemoryStorage());
        using ServiceProvider provider = services.BuildServiceProvider();

        KairoOptions options = provider.GetRequiredService<IOptions<KairoOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(3), options.PollInterval);
        Assert.Equal(4, options.Queues["emails"].WorkerCount);
        Assert.Equal(10, options.Queues[KairoOptions.DefaultQueue].WorkerCount);
    }

    [Fact]
    public void AddKairo_WithoutStorage_Throws()
    {
        ServiceCollection services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddKairo(kairo => kairo.AddJob<RecordingJob>()));
    }

    private IHost BuildHost(Action<KairoBuilder> configure)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_probe);
        builder.Services.AddKairo(kairo =>
        {
            kairo.UseInMemoryStorage();
            kairo.Configure(options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(50);
                options.ShutdownTimeout = TimeSpan.FromSeconds(5);
            });
            configure(kairo);
        });
        return builder.Build();
    }

    private static async Task<JobRecord> GetJobAsync(IHost host, string jobId)
    {
        IJobStorage storage = host.Services.GetRequiredService<IJobStorage>();
        JobRecord? job = await storage.GetAsync(jobId, CancellationToken.None);
        Assert.NotNull(job);
        return job;
    }

    private static async Task WaitForStateAsync(IHost host, string jobId, JobState state)
    {
        using CancellationTokenSource deadline = new CancellationTokenSource(s_waitTimeout);
        while ((await GetJobAsync(host, jobId)).State != state)
        {
            await Task.Delay(10, deadline.Token);
        }
    }
}
