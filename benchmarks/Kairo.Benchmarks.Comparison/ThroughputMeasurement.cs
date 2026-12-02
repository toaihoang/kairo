using System.Diagnostics;

namespace Kairo.Benchmarks.Comparison;

/// <summary>The settings every library gets, so the comparison is fair.</summary>
public static class ComparisonSettings
{
    public const int WorkerCount = 20;
    public const int ProducerCount = 8;
    public const int WarmUpJobs = 200;

    /// <summary>How often an idle worker looks for jobs, for the libraries that poll.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);
}

public interface ISchedulerRunner
{
    string Name { get; }

    /// <summary>Starts the library on <paramref name="connectionString"/>, runs a warm-up batch, then measures one batch.</summary>
    Task<ThroughputResult> MeasureAsync(string connectionString, int jobCount);
}

/// <param name="EnqueuePerSecond">Jobs created per second.</param>
/// <param name="RunPerSecond">Jobs created and run per second, from the first enqueue to the last run.</param>
/// <param name="Total">From the first enqueue to the last run.</param>
public sealed record ThroughputResult(double EnqueuePerSecond, double RunPerSecond, TimeSpan Total);

/// <summary>Enqueues a batch from several tasks at once and waits until every job ran.</summary>
public static class ThroughputMeasurement
{
    public static async Task<ThroughputResult> MeasureAsync(RunCounter counter, int jobCount, Func<Task> enqueueOne)
    {
        await EnqueueAndWaitAsync(counter, ComparisonSettings.WarmUpJobs, enqueueOne);

        Stopwatch total = Stopwatch.StartNew();
        TimeSpan enqueueTime = await EnqueueAndWaitAsync(counter, jobCount, enqueueOne);
        total.Stop();

        return new ThroughputResult(jobCount / enqueueTime.TotalSeconds, jobCount / total.Elapsed.TotalSeconds, total.Elapsed);
    }

    /// <summary>Returns how long the enqueuing took; the waiting for the runs is not included.</summary>
    private static async Task<TimeSpan> EnqueueAndWaitAsync(RunCounter counter, int jobCount, Func<Task> enqueueOne)
    {
        Task finished = counter.Expect(jobCount);
        Stopwatch enqueue = Stopwatch.StartNew();

        int next = 0;
        List<Task> producers = new List<Task>();
        for (int producer = 0; producer < ComparisonSettings.ProducerCount; producer++)
        {
            producers.Add(Task.Run(async () =>
            {
                while (Interlocked.Increment(ref next) <= jobCount)
                {
                    await enqueueOne();
                }
            }));
        }

        await Task.WhenAll(producers);
        enqueue.Stop();

        await finished.WaitAsync(ComparisonSettings.MaxWait);
        return enqueue.Elapsed;
    }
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
