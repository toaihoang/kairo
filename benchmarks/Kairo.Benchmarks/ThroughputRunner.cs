using System.Diagnostics;
using System.Globalization;
using Kairo.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kairo.Benchmarks;

/// <summary>
/// End to end: a real Kairo server with 20 workers runs a batch of jobs that do nothing, so the numbers show
/// what Kairo and the storage cost per job. Each storage gets a warm-up batch, then a measured one.
/// </summary>
public static class ThroughputRunner
{
    private const int WorkerCount = 20;
    private const int WarmUpJobs = 200;

    public static async Task RunAsync(IReadOnlyList<string> arguments)
    {
        int jobCount = 2000;
        List<string> storages = new List<string>();
        foreach (string argument in arguments)
        {
            if (int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            {
                jobCount = count;
            }
            else
            {
                storages.Add(argument);
            }
        }

        if (storages.Count == 0)
        {
            storages.AddRange(Storages.All);
        }

        Console.WriteLine($"{jobCount} jobs per storage, {WorkerCount} workers, jobs that do nothing.");
        Console.WriteLine();
        Console.WriteLine("| Storage | Enqueue (jobs/s) | Run (jobs/s) | Total time |");
        Console.WriteLine("|---|---:|---:|---:|");
        foreach (string storage in storages)
        {
            Result result = await MeasureAsync(storage, jobCount);
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {storage} | {result.EnqueuePerSecond:N0} | {result.RunPerSecond:N0} | {result.Total.TotalSeconds:N2} s |"));
        }
    }

    private static async Task<Result> MeasureAsync(string storageName, int jobCount)
    {
        IJobStorage storage = await Storages.CreateAsync(storageName);
        RunCounter counter = new RunCounter();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(counter);
        builder.Services.AddKairo(kairo => kairo
            .UseStorage(services => storage)
            .AddJob<NoOpJob>()
            .Configure(options =>
            {
                options.Queues[KairoOptions.DefaultQueue].WorkerCount = WorkerCount;
                options.PollInterval = TimeSpan.FromMilliseconds(100);
            }));

        using IHost host = builder.Build();
        await host.StartAsync();
        IJobClient client = host.Services.GetRequiredService<IJobClient>();

        await EnqueueAndWaitAsync(client, counter, WarmUpJobs);

        Stopwatch total = Stopwatch.StartNew();
        TimeSpan enqueueTime = await EnqueueAndWaitAsync(client, counter, jobCount);
        total.Stop();

        await host.StopAsync();
        await Storages.DisposeAsync(storage);

        return new Result(jobCount / enqueueTime.TotalSeconds, jobCount / total.Elapsed.TotalSeconds, total.Elapsed);
    }

    /// <summary>Enqueues jobs from 8 tasks at once, waits until they all ran, and returns how long the enqueuing took.</summary>
    private static async Task<TimeSpan> EnqueueAndWaitAsync(IJobClient client, RunCounter counter, int jobCount)
    {
        Task finished = counter.Expect(jobCount);
        Stopwatch enqueue = Stopwatch.StartNew();

        int next = 0;
        List<Task> producers = new List<Task>();
        for (int producer = 0; producer < 8; producer++)
        {
            producers.Add(Task.Run(async () =>
            {
                while (Interlocked.Increment(ref next) <= jobCount)
                {
                    await client.EnqueueAsync<NoOpJob>();
                }
            }));
        }

        await Task.WhenAll(producers);
        enqueue.Stop();

        await finished.WaitAsync(TimeSpan.FromMinutes(5));
        return enqueue.Elapsed;
    }

    private sealed record Result(double EnqueuePerSecond, double RunPerSecond, TimeSpan Total);
}

/// <summary>Counts job runs, and completes a task when the expected number has run.</summary>
public sealed class RunCounter
{
    private readonly Lock _lock = new Lock();
    private int _remaining;
    private TaskCompletionSource _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Expect(int count)
    {
        lock (_lock)
        {
            _remaining = count;
            _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _done.Task;
        }
    }

    public void Ran()
    {
        lock (_lock)
        {
            _remaining--;
            if (_remaining == 0)
            {
                _done.TrySetResult();
            }
        }
    }
}

/// <summary>A job that only counts itself.</summary>
public sealed class NoOpJob : IJob
{
    private readonly RunCounter _counter;

    public NoOpJob(RunCounter counter)
    {
        _counter = counter;
    }

    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        _counter.Ran();
        return Task.CompletedTask;
    }
}
