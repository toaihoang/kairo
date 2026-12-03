using System.Text;
using System.Text.Json;
using Kairo.Storage.InMemory;

namespace Kairo.Storage.JsonFile.Internal;

/// <summary>
/// Rebuilds the records from the snapshot and the journal: the snapshot first, then every journal line, when
/// the journal continues that snapshot (same generation).
/// </summary>
internal static class StateLoader
{
    public static LoadedState Load(string snapshotPath, string journalPath)
    {
        Dictionary<string, JobRecord> jobs = new Dictionary<string, JobRecord>(StringComparer.Ordinal);
        Dictionary<string, List<JobHistoryEntry>> history = new Dictionary<string, List<JobHistoryEntry>>(StringComparer.Ordinal);
        Dictionary<string, RecurringJobRecord> recurringJobs = new Dictionary<string, RecurringJobRecord>(StringComparer.Ordinal);
        Dictionary<string, LockSnapshot> locks = new Dictionary<string, LockSnapshot>(StringComparer.Ordinal);
        Dictionary<string, ServerRecord> servers = new Dictionary<string, ServerRecord>(StringComparer.Ordinal);
        Dictionary<string, BatchRecord> batches = new Dictionary<string, BatchRecord>(StringComparer.Ordinal);
        Dictionary<string, UserRecord> users = new Dictionary<string, UserRecord>(StringComparer.Ordinal);

        long generation = 0;
        if (File.Exists(snapshotPath))
        {
            SnapshotDocument snapshot = ReadSnapshot(snapshotPath);
            generation = snapshot.Generation;
            foreach (JobRecord job in snapshot.Jobs)
            {
                jobs[job.Id] = job;
            }

            foreach (KeyValuePair<string, IReadOnlyList<JobHistoryEntry>> entries in snapshot.History)
            {
                history[entries.Key] = entries.Value.ToList();
            }

            foreach (RecurringJobRecord record in snapshot.RecurringJobs)
            {
                recurringJobs[record.Name] = record;
            }

            foreach (LockSnapshot held in snapshot.Locks)
            {
                locks[held.Name] = held;
            }

            foreach (ServerRecord server in snapshot.Servers)
            {
                servers[server.Id] = server;
            }

            if (snapshot.Batches is not null)
            {
                foreach (BatchRecord batch in snapshot.Batches)
                {
                    batches[batch.Id] = batch;
                }
            }

            if (snapshot.Users is not null)
            {
                foreach (UserRecord user in snapshot.Users)
                {
                    users[user.NormalizedUserName] = user;
                }
            }
        }

        JournalReadResult journal = ReadJournal(journalPath, generation);
        foreach (JournalEntry entry in journal.Entries)
        {
            Apply(entry, jobs, history, recurringJobs, locks, servers, batches, users);
        }

        Dictionary<string, IReadOnlyList<JobHistoryEntry>> readOnlyHistory = new Dictionary<string, IReadOnlyList<JobHistoryEntry>>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<JobHistoryEntry>> entries in history)
        {
            readOnlyHistory[entries.Key] = entries.Value;
        }

        InMemorySnapshot state = new InMemorySnapshot(
            jobs.Values.ToArray(),
            readOnlyHistory,
            recurringJobs.Values.ToArray(),
            locks.Values.ToArray(),
            servers.Values.ToArray(),
            batches.Values.ToArray(),
            users.Values.ToArray());
        return new LoadedState(state, generation, journal.IsCurrent, journal.ValidLength, journal.Entries.Count);
    }

    private static SnapshotDocument ReadSnapshot(string snapshotPath)
    {
        using FileStream stream = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        SnapshotDocument? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize(stream, JsonFileContext.Default.SnapshotDocument);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The Kairo snapshot file '{snapshotPath}' is not valid JSON.", ex);
        }

        if (snapshot is null || snapshot.FormatVersion != SnapshotDocument.CurrentFormatVersion)
        {
            throw new InvalidDataException($"The Kairo snapshot file '{snapshotPath}' has an unknown format.");
        }

        return snapshot;
    }

    /// <summary>
    /// Reads the journal lines after the header. A last line without its newline was cut off by a crash
    /// while it was written, so it never counted: it is left out, and the file is cut back to the lines
    /// before it. Any other unreadable line means the file is damaged, and loading fails.
    /// </summary>
    private static JournalReadResult ReadJournal(string journalPath, long generation)
    {
        List<JournalEntry> entries = new List<JournalEntry>();
        if (!File.Exists(journalPath))
        {
            return new JournalReadResult(entries, IsCurrent: false, ValidLength: 0);
        }

        byte[] content = File.ReadAllBytes(journalPath);
        int position = 0;
        int lineNumber = 0;
        bool isCurrent = false;
        while (position < content.Length)
        {
            int newline = Array.IndexOf(content, (byte)'\n', position);
            if (newline < 0)
            {
                // A torn last line: the crash came before its newline, so the change was never committed.
                break;
            }

            lineNumber++;
            string line = Encoding.UTF8.GetString(content, position, newline - position);
            JournalEntry entry = ParseLine(journalPath, lineNumber, line);

            if (lineNumber == 1)
            {
                if (entry.Kind != JournalEntryKind.Header || !entry.Generation.HasValue)
                {
                    throw new InvalidDataException($"The Kairo journal '{journalPath}' does not start with a header.");
                }

                // A journal of another generation was already folded into the snapshot, before a crash
                // stopped the compaction from starting the new journal.
                if (entry.Generation.Value != generation)
                {
                    return new JournalReadResult(new List<JournalEntry>(), IsCurrent: false, ValidLength: 0);
                }

                isCurrent = true;
            }
            else
            {
                entries.Add(entry);
            }

            position = newline + 1;
        }

        return new JournalReadResult(entries, isCurrent, position);
    }

    private static JournalEntry ParseLine(string journalPath, int lineNumber, string line)
    {
        try
        {
            JournalEntry? entry = JsonSerializer.Deserialize(line, JsonFileContext.Default.JournalEntry);
            if (entry is not null)
            {
                return entry;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Line {lineNumber} of the Kairo journal '{journalPath}' is damaged.", ex);
        }

        throw new InvalidDataException($"Line {lineNumber} of the Kairo journal '{journalPath}' is empty.");
    }

    private static void Apply(
        JournalEntry entry,
        Dictionary<string, JobRecord> jobs,
        Dictionary<string, List<JobHistoryEntry>> history,
        Dictionary<string, RecurringJobRecord> recurringJobs,
        Dictionary<string, LockSnapshot> locks,
        Dictionary<string, ServerRecord> servers,
        Dictionary<string, BatchRecord> batches,
        Dictionary<string, UserRecord> users)
    {
        switch (entry.Kind)
        {
            case JournalEntryKind.JobChanged:
                JobRecord job = Required(entry.Job, entry);
                jobs[job.Id] = job;
                break;
            case JournalEntryKind.JobDeleted:
                string deletedJobId = Required(entry.Id, entry);
                jobs.Remove(deletedJobId);
                history.Remove(deletedJobId);
                break;
            case JournalEntryKind.HistoryAdded:
                string jobId = Required(entry.Id, entry);
                if (!history.TryGetValue(jobId, out List<JobHistoryEntry>? entries))
                {
                    entries = new List<JobHistoryEntry>();
                    history[jobId] = entries;
                }

                entries.Add(Required(entry.History, entry));
                break;
            case JournalEntryKind.RecurringJobChanged:
                RecurringJobRecord record = Required(entry.RecurringJob, entry);
                recurringJobs[record.Name] = record;
                break;
            case JournalEntryKind.LockChanged:
                LockSnapshot held = Required(entry.Lock, entry);
                locks[held.Name] = held;
                break;
            case JournalEntryKind.LockRemoved:
                locks.Remove(Required(entry.Id, entry));
                break;
            case JournalEntryKind.ServerChanged:
                ServerRecord server = Required(entry.Server, entry);
                servers[server.Id] = server;
                break;
            case JournalEntryKind.ServerRemoved:
                servers.Remove(Required(entry.Id, entry));
                break;
            case JournalEntryKind.BatchChanged:
                BatchRecord batch = Required(entry.Batch, entry);
                batches[batch.Id] = batch;
                break;
            case JournalEntryKind.BatchDeleted:
                batches.Remove(Required(entry.Id, entry));
                break;
            case JournalEntryKind.UserChanged:
                UserRecord user = Required(entry.User, entry);
                users[user.NormalizedUserName] = user;
                break;
            case JournalEntryKind.UserDeleted:
                users.Remove(Required(entry.Id, entry));
                break;
            default:
                throw new InvalidDataException($"The Kairo journal has an unexpected {entry.Kind} line.");
        }
    }

    private static T Required<T>(T? value, JournalEntry entry)
        where T : class
    {
        if (value is null)
        {
            throw new InvalidDataException($"A {entry.Kind} line of the Kairo journal lacks its record.");
        }

        return value;
    }

    private sealed record JournalReadResult(List<JournalEntry> Entries, bool IsCurrent, long ValidLength);
}

/// <summary>The loaded records, and where the journal stands.</summary>
/// <param name="State">The records, ready for <see cref="InMemoryJobStorage.Import"/>.</param>
/// <param name="Generation">The generation of the snapshot (0 without one).</param>
/// <param name="JournalIsCurrent">True when the journal continues the snapshot and can be appended to.</param>
/// <param name="JournalValidLength">The length of the journal without a torn last line.</param>
/// <param name="JournalEntryCount">The number of changes in the journal.</param>
internal sealed record LoadedState(InMemorySnapshot State, long Generation, bool JournalIsCurrent, long JournalValidLength, int JournalEntryCount);
