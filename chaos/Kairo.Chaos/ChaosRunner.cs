using System.Diagnostics;
using System.Globalization;
using Kairo.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kairo.Chaos;

/// <summary>
/// For each storage: starts the servers, enqueues jobs while killing and restarting servers at random, then
/// checks the run logs and the storage (see <see cref="ChaosVerifier"/>).
/// </summary>
public static class ChaosRunner
{
    /// <summary>Recurring occurrences this early in the run are not checked: the first leader is still being elected.</summary>
    private static readonly TimeSpan s_tickWarmUp = TimeSpan.FromSeconds(10);

    /// <summary>The servers keep running this long after the chaos, so the last checked occurrences run.</summary>
    private static readonly TimeSpan s_quietTime = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan s_settleTimeout = TimeSpan.FromMinutes(3);

    public static async Task<bool> RunAsync(ChaosSettings settings)
    {
        List<ChaosResult> results = new List<ChaosResult>();
        foreach (string kind in settings.Storages)
        {
            ChaosResult result = await RunStorageAsync(kind, settings);
            results.Add(result);
        }

        Console.WriteLine();
        Console.WriteLine("| Storage | Kills (leader) | Jobs recovered | Runs repeated | Recurring checked | Missed | Batches completed | Result |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---|");
        bool allPassed = true;
        foreach (ChaosResult result in results)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {result.Storage} | {result.KillCount} ({result.LeaderKillCount}) | {result.JobsRecovered} | {result.JobRunsAgain} | {result.TicksChecked} | {result.TicksMissed} | {result.BatchesCompleted}/{result.BatchCount} | {(result.Passed ? "PASS" : "FAIL")} |"));
            allPassed = allPassed && result.Passed;
        }

        return allPassed;
    }

    private static async Task<ChaosResult> RunStorageAsync(string kind, ChaosSettings settings)
    {
        Console.WriteLine();
        Console.WriteLine($"== {kind}: {settings.ServerCount} servers, {settings.JobCount} jobs, {settings.BatchCount} batches of {ChaosSettings.BatchSize}, {settings.ChaosDuration.TotalSeconds:N0} s of chaos");

        await using DatabaseContainer database = await ChaosStorage.StartDatabaseAsync(kind);
        string scope = "chaos_" + Guid.NewGuid().ToString("N");
        string logFolder = Path.Combine(Path.GetTempPath(), "kairo-chaos", scope);
        Directory.CreateDirectory(logFolder);

        IJobStorage storage = ChaosStorage.Create(kind, database.ConnectionString, scope);
        await storage.GetServersAsync(CancellationToken.None); // Creates the tables before the servers start.

        Dictionary<string, string> environment = new Dictionary<string, string>
        {
            [ChaosWorker.StorageVariable] = kind,
            [ChaosWorker.ConnectionStringVariable] = database.ConnectionString,
            [ChaosWorker.ScopeVariable] = scope,
            [ChaosWorker.LogFolderVariable] = logFolder,
        };

        ChaosResult result;
        using (IHost clientHost = BuildClientHost(storage))
        using (ServerFleet fleet = new ServerFleet(environment))
        {
            IJobClient client = clientHost.Services.GetRequiredService<IJobClient>();
            fleet.StartUntil(settings.ServerCount);
            DateTimeOffset chaosStart = DateTimeOffset.UtcNow;

            TimeSpan enqueueDuration = settings.ChaosDuration * 2 / 3;
            Task enqueueing = EnqueueSpreadAsync(client, settings.JobCount, enqueueDuration);
            Task<List<string>> startingBatches = StartBatchesSpreadAsync(client, settings, enqueueDuration);
            await KillAndRestartAsync(fleet, storage, settings);
            await enqueueing;
            List<string> batchIds = await startingBatches;

            fleet.CollectUnexpectedExits();
            fleet.StartUntil(settings.ServerCount);
            DateTimeOffset chaosEnd = DateTimeOffset.UtcNow;
            Console.WriteLine("  Chaos over; waiting for the jobs to finish.");

            int batchQueueJobs = settings.BatchCount * (ChaosSettings.BatchSize + 1);
            bool settled = await WaitForJobsAsync(storage, settings.JobCount, batchQueueJobs);
            TimeSpan sinceChaosEnd = DateTimeOffset.UtcNow - chaosEnd;
            if (sinceChaosEnd < s_quietTime)
            {
                await Task.Delay(s_quietTime - sinceChaosEnd);
            }

            fleet.CollectUnexpectedExits();
            fleet.Dispose(); // Stops every server, so the run logs are complete.

            ChaosWindow window = new ChaosWindow
            {
                JobCount = settings.JobCount,
                FirstCheckedTick = chaosStart + s_tickWarmUp,
                LastCheckedTick = chaosEnd,
                Settled = settled,
            };

            IReadOnlyList<JobCount> counts = await storage.CountJobsAsync(CancellationToken.None);
            List<BatchRecord?> batches = new List<BatchRecord?>();
            foreach (string batchId in batchIds)
            {
                batches.Add(await storage.GetBatchAsync(batchId, CancellationToken.None));
            }

            List<RunRecord> runs = RunLogReader.ReadAll(logFolder);
            result = ChaosVerifier.Verify(kind, window, runs, counts, batches, fleet);
        }

        await ChaosStorage.DisposeAsync(storage);
        result.Print();

        if (result.Passed)
        {
            Directory.Delete(logFolder, recursive: true);
        }
        else
        {
            Console.WriteLine($"  Run logs kept in {logFolder}");
        }

        return result;
    }

    /// <summary>A host that is never started: it only provides the <see cref="IJobClient"/>, as a web front end would.</summary>
    private static IHost BuildClientHost(IJobStorage storage)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddKairo(kairo => ChaosWorker.ConfigureKairo(kairo, storage));
        return builder.Build();
    }

    /// <summary>Enqueues jobs 1 to <paramref name="jobCount"/>, spread evenly over <paramref name="duration"/>.</summary>
    private static async Task EnqueueSpreadAsync(IJobClient client, int jobCount, TimeSpan duration)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        for (int number = 1; number <= jobCount; number++)
        {
            TimeSpan due = duration * number / jobCount;
            TimeSpan wait = due - elapsed.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            await client.EnqueueAsync<ChaosJob, int>(number);
        }
    }

    /// <summary>
    /// Starts the batches, spread evenly over <paramref name="duration"/>. Each has <see cref="ChaosSettings.BatchSize"/>
    /// jobs and a continuation that gets the batch's number (its index in the returned list). Returns the batch ids.
    /// </summary>
    private static async Task<List<string>> StartBatchesSpreadAsync(IJobClient client, ChaosSettings settings, TimeSpan duration)
    {
        List<string> batchIds = new List<string>();
        Stopwatch elapsed = Stopwatch.StartNew();
        for (int number = 0; number < settings.BatchCount; number++)
        {
            TimeSpan due = duration * (number + 1) / (settings.BatchCount + 1);
            TimeSpan wait = due - elapsed.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            string batchId = await client.StartBatchAsync(batch => AddBatchJobs(batch, ChaosSettings.BatchSize));
            await client.ContinueBatchWithAsync<BatchDoneJob, int>(batchId, number);
            batchIds.Add(batchId);
        }

        return batchIds;
    }

    private static void AddBatchJobs(IBatchBuilder batch, int size)
    {
        for (int i = 0; i < size; i++)
        {
            batch.Enqueue<BatchMemberJob>();
        }
    }

    /// <summary>
    /// Every 2 to 5 seconds kills a server, and starts a new one 0.5 to 3 seconds later. Every third kill
    /// is of the leader, so the recurring scheduler moves too.
    /// </summary>
    private static async Task KillAndRestartAsync(ServerFleet fleet, IJobStorage storage, ChaosSettings settings)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        int round = 0;
        while (elapsed.Elapsed < settings.ChaosDuration)
        {
            await Task.Delay(Random.Shared.Next(2000, 5000));
            fleet.CollectUnexpectedExits();
            fleet.StartUntil(settings.ServerCount);

            int? leaderProcessId = await FindLeaderProcessIdAsync(storage);
            Process? leader = null;
            if (leaderProcessId.HasValue)
            {
                leader = fleet.FindRunning(leaderProcessId.Value);
            }

            Process victim = fleet.PickRandom();
            if (round % 3 == 2 && leader is not null)
            {
                victim = leader;
            }

            bool isLeader = leader is not null && victim.Id == leader.Id;
            int victimId = victim.Id;
            fleet.Kill(victim, isLeader);

            string role = isLeader ? " (leader)" : "";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {elapsed.Elapsed.TotalSeconds,5:N1} s  killed server {victimId}{role}"));

            await Task.Delay(Random.Shared.Next(500, 3000));
            fleet.StartUntil(settings.ServerCount);
            round++;
        }
    }

    private static async Task<int?> FindLeaderProcessIdAsync(IJobStorage storage)
    {
        string lockName = KairoLocks.Leader(ChaosWorker.ApplicationName);
        string? leaderServerId = await storage.GetLockOwnerAsync(lockName, DateTimeOffset.UtcNow, CancellationToken.None);
        if (leaderServerId is null)
        {
            return null;
        }

        IReadOnlyList<ServerRecord> servers = await storage.GetServersAsync(CancellationToken.None);
        foreach (ServerRecord server in servers)
        {
            if (server.Id == leaderServerId)
            {
                return ServerFleet.ParseProcessId(server.Name);
            }
        }

        return null;
    }

    /// <summary>
    /// Waits until every chaos job, and every job and continuation of the batches, has finished, or until the
    /// timeout.
    /// </summary>
    private static async Task<bool> WaitForJobsAsync(IJobStorage storage, int jobCount, int batchQueueJobCount)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < s_settleTimeout)
        {
            IReadOnlyList<JobCount> counts = await storage.CountJobsAsync(CancellationToken.None);
            bool jobsFinished = CountFinished(counts, ChaosWorker.JobQueue) >= jobCount;
            bool batchesFinished = CountFinished(counts, ChaosWorker.BatchQueue) >= batchQueueJobCount;
            if (jobsFinished && batchesFinished)
            {
                return true;
            }

            await Task.Delay(500);
        }

        return false;
    }

    private static long CountFinished(IReadOnlyList<JobCount> counts, string queue)
    {
        long succeeded = ChaosVerifier.CountJobs(counts, queue, JobState.Succeeded);
        long deadLettered = ChaosVerifier.CountJobs(counts, queue, JobState.DeadLettered);
        long cancelled = ChaosVerifier.CountJobs(counts, queue, JobState.Cancelled);
        return succeeded + deadLettered + cancelled;
    }
}
