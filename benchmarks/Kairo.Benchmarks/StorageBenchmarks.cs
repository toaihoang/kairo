using BenchmarkDotNet.Attributes;
using Kairo.Storage;

namespace Kairo.Benchmarks;

/// <summary>
/// The storage operations that bound how fast Kairo runs jobs: creating a job, and one job's whole life
/// (created, taken by a worker, finished). Everything runs in this process (see <see cref="Program"/>), so
/// the database containers start once.
/// </summary>
[MemoryDiagnoser]
public class StorageBenchmarks
{
    private static readonly TimeSpan s_lease = TimeSpan.FromMinutes(5);
    private static readonly string[] s_cycleQueue = new[] { "cycle" };

    private IJobStorage _storage = null!;

    [Params(Storages.InMemory, Storages.JsonFile, Storages.PostgreSql, Storages.SqlServer, Storages.Redis)]
    public string Storage { get; set; } = Storages.InMemory;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _storage = await Storages.CreateAsync(Storage);
    }

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        await Storages.DisposeAsync(_storage);
    }

    /// <summary>IJobClient.EnqueueAsync, without the client: one new job in the storage.</summary>
    [Benchmark]
    public Task<string> Enqueue()
    {
        return _storage.CreateAsync(NewJob("enqueued", DateTimeOffset.UtcNow), CancellationToken.None);
    }

    /// <summary>The storage work of one job run: create it, take it, mark it succeeded.</summary>
    [Benchmark]
    public async Task<bool> CreateTakeAndFinish()
    {
        // One time for the whole cycle: a job created a moment after "now" is not due yet, and is not taken.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        JobRecord job = NewJob("cycle", now);
        await _storage.CreateAsync(job, CancellationToken.None);

        AcquireRequest request = new AcquireRequest(s_cycleQueue, 1, "benchmark-worker", now, s_lease);
        IReadOnlyList<JobRecord> taken = await _storage.AcquireAsync(request, CancellationToken.None);

        JobTransition finish = new JobTransition { JobId = taken[0].Id, Owner = "benchmark-worker", NewState = JobState.Succeeded, Now = now };
        return await _storage.TransitionAsync(finish, CancellationToken.None);
    }

    private static JobRecord NewJob(string queue, DateTimeOffset now)
    {
        return new JobRecord
        {
            Id = Guid.CreateVersion7(now).ToString("N"),
            Name = "benchmark-job",
            Queue = queue,
            State = JobState.Enqueued,
            CreatedAt = now,
            DueAt = now,
            MaxAttempts = 3,
        };
    }
}
