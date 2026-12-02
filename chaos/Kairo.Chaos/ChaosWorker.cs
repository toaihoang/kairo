using Kairo.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kairo.Chaos;

/// <summary>
/// One server process of the chaos test. It reads its storage from environment variables, runs until it is
/// killed, and writes every finished job run to its own run log.
/// </summary>
public static class ChaosWorker
{
    public const string Command = "worker";

    public const string StorageVariable = "KAIRO_CHAOS_STORAGE";
    public const string ConnectionStringVariable = "KAIRO_CHAOS_CONNECTION_STRING";
    public const string ScopeVariable = "KAIRO_CHAOS_SCOPE";
    public const string LogFolderVariable = "KAIRO_CHAOS_LOG_FOLDER";

    public const string ApplicationName = "kairo-chaos";
    public const string JobQueue = "chaos";
    public const string TickQueue = "ticks";
    public const string BatchQueue = "batches";
    public const string TickJobName = "tick";

    public static async Task RunAsync()
    {
        string kind = ReadVariable(StorageVariable);
        string connectionString = ReadVariable(ConnectionStringVariable);
        string scope = ReadVariable(ScopeVariable);
        string logFolder = ReadVariable(LogFolderVariable);

        IJobStorage storage = ChaosStorage.Create(kind, connectionString, scope);
        using RunLog log = new RunLog(logFolder);

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(log);
        builder.Services.AddKairo(kairo => ConfigureKairo(kairo, storage));

        using IHost host = builder.Build();
        await host.RunAsync();
    }

    /// <summary>
    /// The Kairo setup of every server. Failures are found fast: a server without a heartbeat for 4 seconds is
    /// dead, and its jobs go to the others at once.
    /// </summary>
    public static void ConfigureKairo(KairoBuilder kairo, IJobStorage storage)
    {
        kairo
            .UseStorage(services => storage)
            .AddJob<ChaosJob, int>(configure: options => options.Queue = JobQueue)
            .AddJob<BatchMemberJob>(configure: options => options.Queue = BatchQueue)
            .AddJob<BatchDoneJob, int>(configure: options => options.Queue = BatchQueue)
            .AddRecurringJob<TickJob>(TickJobName, schedule => schedule
                .Cron("* * * * * *")
                .OnQueue(TickQueue)
                .OnMisfire(Misfire.FireAll))
            .Configure(options =>
            {
                options.ApplicationName = ApplicationName;
                options.Queues.Clear();
                options.Queues[JobQueue] = new QueueOptions { WorkerCount = 8 };
                options.Queues[TickQueue] = new QueueOptions { WorkerCount = 2 };
                options.Queues[BatchQueue] = new QueueOptions { WorkerCount = 4 };
                options.PollInterval = TimeSpan.FromMilliseconds(200);
                options.RecurringPollInterval = TimeSpan.FromSeconds(1);
                options.HeartbeatInterval = TimeSpan.FromSeconds(1);
                options.ServerTimeout = TimeSpan.FromSeconds(4);
                options.LeaseDuration = TimeSpan.FromSeconds(30);
                options.ShutdownTimeout = TimeSpan.FromSeconds(2);

                // A killed run counts as an attempt; the test must not dead-letter a job only because its servers kept dying.
                options.DefaultMaxAttempts = 50;
            });
    }

    private static string ReadVariable(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(value))
        {
            throw new InvalidOperationException($"The worker needs the environment variable {name}; the chaos test sets it.");
        }

        return value;
    }
}

/// <summary>A job with a number, which takes a little time so that servers die while it runs.</summary>
public sealed class ChaosJob : IJob<int>
{
    private readonly RunLog _log;

    public ChaosJob(RunLog log)
    {
        _log = log;
    }

    public async Task ExecuteAsync(int payload, JobContext context, CancellationToken cancellationToken)
    {
        int milliseconds = Random.Shared.Next(20, 300);
        await Task.Delay(milliseconds, cancellationToken);
        _log.WriteJobRun(payload, context);
    }
}

/// <summary>A job of a batch: takes a little time, so that servers die while batches run. The storage counts it.</summary>
public sealed class BatchMemberJob : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        int milliseconds = Random.Shared.Next(20, 300);
        return Task.Delay(milliseconds, cancellationToken);
    }
}

/// <summary>The continuation of a batch: records which batch (by its number) completed.</summary>
public sealed class BatchDoneJob : IJob<int>
{
    private readonly RunLog _log;

    public BatchDoneJob(RunLog log)
    {
        _log = log;
    }

    public Task ExecuteAsync(int payload, JobContext context, CancellationToken cancellationToken)
    {
        _log.WriteBatchDoneRun(payload, context);
        return Task.CompletedTask;
    }
}

/// <summary>The recurring job: runs every second, and records which occurrence it ran.</summary>
public sealed class TickJob : IJob
{
    private readonly RunLog _log;

    public TickJob(RunLog log)
    {
        _log = log;
    }

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(50, cancellationToken);
        _log.WriteTickRun(context);
    }
}
