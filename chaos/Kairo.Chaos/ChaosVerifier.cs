using System.Globalization;
using Kairo.Storage;

namespace Kairo.Chaos;

/// <summary>What the verifier needs to know about one chaos run.</summary>
public sealed class ChaosWindow
{
    public required int JobCount { get; init; }

    /// <summary>The first time from which every recurring occurrence must have run.</summary>
    public required DateTimeOffset FirstCheckedTick { get; init; }

    /// <summary>The last time up to which every recurring occurrence must have run.</summary>
    public required DateTimeOffset LastCheckedTick { get; init; }

    /// <summary>Whether every job reached a final state before the timeout.</summary>
    public required bool Settled { get; init; }
}

/// <summary>
/// Checks Kairo's promises after a chaos run:
/// <list type="bullet">
/// <item>every job ran at least once and is Succeeded in storage, none dead-lettered (at-least-once delivery);</item>
/// <item>every recurring occurrence in the checked window ran, and each occurrence was created as exactly one job;</item>
/// <item>every batch completed with all its jobs succeeded, and its continuation ran, created as exactly one job;</item>
/// <item>no server stopped by itself.</item>
/// </list>
/// Running a job again after its server died is allowed: that is what at-least-once means. It is counted, not failed.
/// </summary>
public static class ChaosVerifier
{
    public static ChaosResult Verify(string storage, ChaosWindow window, List<RunRecord> runs, IReadOnlyList<JobCount> counts, List<BatchRecord?> batches, ServerFleet fleet)
    {
        ChaosResult result = new ChaosResult
        {
            Storage = storage,
            KillCount = fleet.KillCount,
            LeaderKillCount = fleet.LeaderKillCount,
        };

        if (!window.Settled)
        {
            result.Failures.Add("Not every job reached a final state within the timeout.");
        }

        foreach (int processId in fleet.UnexpectedExits)
        {
            result.Failures.Add($"Server {processId} stopped although nobody killed it.");
        }

        CheckJobs(window, runs, counts, result);
        CheckTicks(window, runs, result);
        CheckBatches(runs, batches, result);
        return result;
    }

    public static long CountJobs(IReadOnlyList<JobCount> counts, string queue, JobState state)
    {
        long total = 0;
        foreach (JobCount count in counts)
        {
            if (count.Queue == queue && count.State == state)
            {
                total += count.Count;
            }
        }

        return total;
    }

    private static void CheckJobs(ChaosWindow window, List<RunRecord> runs, IReadOnlyList<JobCount> counts, ChaosResult result)
    {
        Dictionary<long, HashSet<string>> jobIdsByNumber = new Dictionary<long, HashSet<string>>();
        HashSet<long> recovered = new HashSet<long>();
        int jobRuns = 0;
        foreach (RunRecord run in runs)
        {
            if (run.Kind != RunLog.JobKind)
            {
                continue;
            }

            jobRuns++;
            result.MaxJobAttempt = Math.Max(result.MaxJobAttempt, run.Attempt);
            AddJobId(jobIdsByNumber, run.Key, run.JobId);
            if (run.Attempt > 1)
            {
                recovered.Add(run.Key);
            }
        }

        List<long> missing = new List<long>();
        for (long number = 1; number <= window.JobCount; number++)
        {
            if (!jobIdsByNumber.ContainsKey(number))
            {
                missing.Add(number);
            }
        }

        if (missing.Count > 0)
        {
            result.Failures.Add($"{missing.Count} jobs never finished a run, for example number {missing[0]}.");
        }

        foreach (KeyValuePair<long, HashSet<string>> entry in jobIdsByNumber)
        {
            if (entry.Value.Count > 1)
            {
                result.Failures.Add($"Job number {entry.Key} ran as {entry.Value.Count} different jobs, but it was enqueued once.");
            }
        }

        result.JobRuns = jobRuns;
        result.JobsRecovered = recovered.Count;
        result.JobRunsAgain = jobRuns - jobIdsByNumber.Count;
        result.JobsSucceeded = CountJobs(counts, ChaosWorker.JobQueue, JobState.Succeeded);
        long deadLettered = CountJobs(counts, ChaosWorker.JobQueue, JobState.DeadLettered);

        if (result.JobsSucceeded != window.JobCount)
        {
            result.Failures.Add($"The storage has {result.JobsSucceeded} succeeded jobs, not {window.JobCount}.");
        }

        if (deadLettered > 0)
        {
            result.Failures.Add($"{deadLettered} jobs were dead-lettered.");
        }
    }

    private static void CheckTicks(ChaosWindow window, List<RunRecord> runs, ChaosResult result)
    {
        Dictionary<long, HashSet<string>> jobIdsByOccurrence = new Dictionary<long, HashSet<string>>();
        HashSet<long> recovered = new HashSet<long>();
        int tickRuns = 0;
        foreach (RunRecord run in runs)
        {
            if (run.Kind != RunLog.TickKind)
            {
                continue;
            }

            tickRuns++;
            AddJobId(jobIdsByOccurrence, run.Key, run.JobId);
            if (run.Attempt > 1)
            {
                recovered.Add(run.Key);
            }
        }

        foreach (KeyValuePair<long, HashSet<string>> entry in jobIdsByOccurrence)
        {
            if (entry.Value.Count > 1)
            {
                result.Failures.Add($"The occurrence at {FormatOccurrence(entry.Key)} was created as {entry.Value.Count} jobs.");
            }
        }

        // The schedule runs every whole second.
        long first = (window.FirstCheckedTick.ToUnixTimeMilliseconds() / 1000) + 1;
        long last = window.LastCheckedTick.ToUnixTimeMilliseconds() / 1000;
        List<long> missed = new List<long>();
        for (long second = first; second <= last; second++)
        {
            if (!jobIdsByOccurrence.ContainsKey(second * 1000))
            {
                missed.Add(second * 1000);
            }
        }

        if (missed.Count > 0)
        {
            result.Failures.Add($"{missed.Count} recurring occurrences never ran, for example the one at {FormatOccurrence(missed[0])}.");
        }

        result.TicksChecked = (int)Math.Max(0, last - first + 1);
        result.TicksMissed = missed.Count;
        result.TicksRecovered = recovered.Count;
        result.TickRunsAgain = tickRuns - jobIdsByOccurrence.Count;
    }

    /// <summary>Batch number i is batches[i]; its continuation logs that number.</summary>
    private static void CheckBatches(List<RunRecord> runs, List<BatchRecord?> batches, ChaosResult result)
    {
        Dictionary<long, HashSet<string>> continuationIdsByBatch = new Dictionary<long, HashSet<string>>();
        foreach (RunRecord run in runs)
        {
            if (run.Kind == RunLog.BatchDoneKind)
            {
                AddJobId(continuationIdsByBatch, run.Key, run.JobId);
            }
        }

        result.BatchCount = batches.Count;
        for (int number = 0; number < batches.Count; number++)
        {
            BatchRecord? batch = batches[number];
            if (batch is null)
            {
                result.Failures.Add($"Batch {number} is missing from the storage.");
                continue;
            }

            bool allSucceeded = batch.CompletedAt.HasValue && batch.SucceededCount == batch.JobCount && batch.FailedCount == 0;
            if (allSucceeded)
            {
                result.BatchesCompleted++;
            }
            else
            {
                result.Failures.Add($"Batch {number} did not complete with every job succeeded: {batch.SucceededCount} succeeded, {batch.FailedCount} failed of {batch.JobCount}.");
            }

            HashSet<string>? continuationIds;
            if (!continuationIdsByBatch.TryGetValue(number, out continuationIds))
            {
                result.Failures.Add($"The continuation of batch {number} never ran.");
            }
            else if (continuationIds.Count > 1)
            {
                result.Failures.Add($"The continuation of batch {number} ran as {continuationIds.Count} different jobs.");
            }
        }
    }

    private static void AddJobId(Dictionary<long, HashSet<string>> jobIds, long key, string jobId)
    {
        HashSet<string>? ids;
        if (!jobIds.TryGetValue(key, out ids))
        {
            ids = new HashSet<string>(StringComparer.Ordinal);
            jobIds[key] = ids;
        }

        ids.Add(jobId);
    }

    private static string FormatOccurrence(long unixMilliseconds)
    {
        DateTimeOffset occurrence = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
        return occurrence.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }
}

/// <summary>The outcome of one storage's chaos run.</summary>
public sealed class ChaosResult
{
    public required string Storage { get; init; }

    public required int KillCount { get; init; }

    public required int LeaderKillCount { get; init; }

    public long JobsSucceeded { get; set; }

    public int JobRuns { get; set; }

    /// <summary>Jobs that finished on a later attempt: a kill stopped an earlier run, and another server took the job over.</summary>
    public int JobsRecovered { get; set; }

    /// <summary>Runs of a job that had already finished a run: its server died before the success was stored.</summary>
    public int JobRunsAgain { get; set; }

    public int MaxJobAttempt { get; set; }

    public int TicksChecked { get; set; }

    public int TicksMissed { get; set; }

    public int TicksRecovered { get; set; }

    public int TickRunsAgain { get; set; }

    public int BatchCount { get; set; }

    public int BatchesCompleted { get; set; }

    public List<string> Failures { get; } = new List<string>();

    public bool Passed => Failures.Count == 0;

    public void Print()
    {
        Console.WriteLine($"  Kills: {KillCount}, of which {LeaderKillCount} of the leader.");
        Console.WriteLine($"  Jobs: {JobsSucceeded} succeeded in storage; {JobsRecovered} finished on another attempt after a kill (highest attempt {MaxJobAttempt}); {JobRunsAgain} finished runs repeated.");
        Console.WriteLine($"  Recurring: {TicksChecked} occurrences checked, {TicksMissed} missed; {TicksRecovered} finished on another attempt after a kill; {TickRunsAgain} finished runs repeated.");
        Console.WriteLine($"  Batches: {BatchesCompleted} of {BatchCount} completed with every job succeeded.");
        foreach (string failure in Failures)
        {
            Console.WriteLine("  FAIL: " + failure);
        }

        Console.WriteLine(Passed ? "  PASS" : "  FAIL");
    }
}
