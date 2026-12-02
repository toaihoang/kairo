using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Kairo.Benchmarks.Comparison;

/// <summary>Kairo with its PostgreSQL storage (SKIP LOCKED, LISTEN/NOTIFY).</summary>
public sealed class KairoRunner : ISchedulerRunner
{
    public string Name => "Kairo";

    public async Task<ThroughputResult> MeasureAsync(string connectionString, int jobCount)
    {
        RunCounter counter = new RunCounter();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(counter);
        builder.Services.AddKairo(kairo => kairo
            .UsePostgreSqlStorage(connectionString, options => options.Schema = "kairo_comparison")
            .AddJob<KairoNoOpJob>()
            .Configure(options =>
            {
                options.Queues[KairoOptions.DefaultQueue].WorkerCount = ComparisonSettings.WorkerCount;
                options.PollInterval = ComparisonSettings.PollInterval;
            }));

        using IHost host = builder.Build();
        await host.StartAsync();
        IJobClient client = host.Services.GetRequiredService<IJobClient>();

        ThroughputResult result = await ThroughputMeasurement.MeasureAsync(counter, jobCount, () => client.EnqueueAsync<KairoNoOpJob>());
        await host.StopAsync();
        return result;
    }
}

public sealed class KairoNoOpJob : IJob
{
    private readonly RunCounter _counter;

    public KairoNoOpJob(RunCounter counter)
    {
        _counter = counter;
    }

    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        _counter.Ran();
        return Task.CompletedTask;
    }
}

/// <summary>Hangfire with the community PostgreSQL storage (Hangfire.PostgreSql), polling every 100 ms.</summary>
public sealed class HangfireRunner : ISchedulerRunner
{
    public string Name => "Hangfire";

    public async Task<ThroughputResult> MeasureAsync(string connectionString, int jobCount)
    {
        RunCounter counter = new RunCounter();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(counter);
        builder.Services.AddTransient<HangfireNoOpJob>();

        PostgreSqlStorageOptions storageOptions = new PostgreSqlStorageOptions
        {
            SchemaName = "hangfire_comparison",
            QueuePollInterval = ComparisonSettings.PollInterval,
            PrepareSchemaIfNecessary = true,
        };
        builder.Services.AddHangfire(configuration => configuration
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(bootstrapper => bootstrapper.UseNpgsqlConnection(connectionString), storageOptions));
        builder.Services.AddHangfireServer(options => options.WorkerCount = ComparisonSettings.WorkerCount);

        using IHost host = builder.Build();
        await host.StartAsync();
        IBackgroundJobClient client = host.Services.GetRequiredService<IBackgroundJobClient>();

        // Hangfire's client is synchronous.
        Task EnqueueOne()
        {
            client.Enqueue<HangfireNoOpJob>(job => job.Run());
            return Task.CompletedTask;
        }

        ThroughputResult result = await ThroughputMeasurement.MeasureAsync(counter, jobCount, EnqueueOne);
        await host.StopAsync();
        return result;
    }
}

public sealed class HangfireNoOpJob
{
    private readonly RunCounter _counter;

    public HangfireNoOpJob(RunCounter counter)
    {
        _counter = counter;
    }

    public void Run()
    {
        _counter.Ran();
    }
}

/// <summary>
/// Quartz.NET with its ADO.NET job store on PostgreSQL. Each job is one firing of a durable job (TriggerJob).
/// MaxBatchSize lets the scheduler take up to 20 triggers per query, as Kairo and Hangfire take several jobs.
/// </summary>
public sealed class QuartzRunner : ISchedulerRunner
{
    private static readonly JobKey s_jobKey = new JobKey("noop");

    public string Name => "Quartz.NET";

    public async Task<ThroughputResult> MeasureAsync(string connectionString, int jobCount)
    {
        RunCounter counter = new RunCounter();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(counter);

        Dictionary<string, string?> settings = new Dictionary<string, string?>
        {
            ["Quartz:ThreadPool:MaxConcurrency"] = ComparisonSettings.WorkerCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Quartz:Scheduler:MaxBatchSize"] = ComparisonSettings.WorkerCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        builder.Services.AddQuartz(configuration.GetSection("Quartz"), quartz =>
        {
            quartz.AddJob<QuartzNoOpJob>(job => job.WithIdentity(s_jobKey).StoreDurably());
            quartz.UsePersistentStore(store =>
            {
                store.UsePostgres(connectionString);
                store.ProvisionSchema();
            });
        });
        builder.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

        using IHost host = builder.Build();
        await host.StartAsync();
        IScheduler scheduler = await host.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();

        // Quartz 4 returns ValueTask, which must be awaited exactly once.
        async Task TriggerOneAsync()
        {
            await scheduler.TriggerJob(s_jobKey);
        }

        ThroughputResult result = await ThroughputMeasurement.MeasureAsync(counter, jobCount, TriggerOneAsync);
        await host.StopAsync();
        return result;
    }
}

public sealed class QuartzNoOpJob : Quartz.IJob
{
    private readonly RunCounter _counter;

    public QuartzNoOpJob(RunCounter counter)
    {
        _counter = counter;
    }

    public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        _counter.Ran();
        return ValueTask.CompletedTask;
    }
}
