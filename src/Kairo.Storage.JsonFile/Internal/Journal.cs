using System.Text;
using System.Text.Json;
using Kairo.Storage.InMemory;

namespace Kairo.Storage.JsonFile.Internal;

/// <summary>
/// The durable side of the JSON file storage. The in-memory storage reports every change here, in order and
/// under its lock; each change becomes one journal line. A call returns only after <see cref="CommitAsync"/>
/// has written its lines and flushed them to disk; calls that run together share one write (group commit).
/// </summary>
/// <remarks>
/// When the journal has <see cref="JsonFileStorageOptions.CompactAfterEntries"/> lines, the records are written
/// to a new snapshot (to a temporary file, flushed, then renamed over the old one) and a new journal starts,
/// with the next generation. A crash between the two leaves an old journal, which the next start ignores:
/// the new snapshot already contains it. A failed write stops the storage, since memory and disk differ.
/// </remarks>
internal sealed class Journal : IInMemoryChangeLog, IDisposable
{
    private static readonly byte[] s_newline = new byte[] { (byte)'\n' };

    private readonly string _snapshotPath;
    private readonly string _journalPath;
    private readonly int _compactAfterEntries;
    private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
    private readonly Lock _pendingLock = new Lock();

    private readonly FileStream _stream;
    private List<string> _pending = new List<string>();
    private long _appended;
    private long _durable;
    private long _generation;
    private int _entryCount;
    private InMemoryJobStorage? _storage;
    private Exception? _failure;
    private bool _disposed;

    public Journal(string snapshotPath, string journalPath, int compactAfterEntries, LoadedState loaded)
    {
        _snapshotPath = snapshotPath;
        _journalPath = journalPath;
        _compactAfterEntries = compactAfterEntries;
        _generation = loaded.Generation;
        _entryCount = loaded.JournalEntryCount;

        _stream = new FileStream(journalPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        if (loaded.JournalIsCurrent)
        {
            // Cuts off a torn last line, then appends after the last whole one.
            _stream.SetLength(loaded.JournalValidLength);
            _stream.Seek(0, SeekOrigin.End);
        }
        else
        {
            StartJournal(_generation);
        }
    }

    /// <summary>The number of lines in the journal after its header.</summary>
    public int EntryCount => _entryCount;

    /// <summary>The generation of the snapshot that the journal continues.</summary>
    public long Generation => _generation;

    /// <summary>Connects the storage whose records a compaction writes; set once, right after it is created.</summary>
    public void Attach(InMemoryJobStorage storage)
    {
        _storage = storage;
    }

    public void JobChanged(JobRecord job)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.JobChanged, Job = job });
    }

    public void JobDeleted(string jobId)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.JobDeleted, Id = jobId });
    }

    public void HistoryAdded(string jobId, JobHistoryEntry entry)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.HistoryAdded, Id = jobId, History = entry });
    }

    public void RecurringJobChanged(RecurringJobRecord record)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.RecurringJobChanged, RecurringJob = record });
    }

    public void LockChanged(LockSnapshot heldLock)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.LockChanged, Lock = heldLock });
    }

    public void LockRemoved(string name)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.LockRemoved, Id = name });
    }

    public void ServerChanged(ServerRecord server)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.ServerChanged, Server = server });
    }

    public void ServerRemoved(string serverId)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.ServerRemoved, Id = serverId });
    }

    public void BatchChanged(BatchRecord batch)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.BatchChanged, Batch = batch });
    }

    public void BatchDeleted(string batchId)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.BatchDeleted, Id = batchId });
    }

    public void UserChanged(UserRecord user)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.UserChanged, User = user });
    }

    public void UserDeleted(string normalizedUserName)
    {
        Append(new JournalEntry { Kind = JournalEntryKind.UserDeleted, Id = normalizedUserName });
    }

    /// <summary>
    /// Returns once every change reported so far is on disk. Cancellation is not observed: once a change is in
    /// memory, it must reach the disk, whoever waits for it.
    /// </summary>
    public async Task CommitAsync()
    {
        long target;
        lock (_pendingLock)
        {
            ThrowIfFailed();
            target = _appended;
        }

        if (Interlocked.Read(ref _durable) >= target)
        {
            return;
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfFailed();

            // Another caller's write may have covered these changes while this one waited.
            if (Interlocked.Read(ref _durable) >= target)
            {
                return;
            }

            await WritePendingAsync().ConfigureAwait(false);

            if (_entryCount >= _compactAfterEntries)
            {
                await CompactAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Fail(ex);
            throw new InvalidOperationException("The Kairo JSON file storage could not write to disk and has stopped; restart the process.", ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Writes the snapshot and starts a new journal now, whatever the journal's size.</summary>
    public async Task CompactNowAsync()
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfFailed();
            await WritePendingAsync().ConfigureAwait(false);
            await CompactAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Writes what is pending, folds the journal into the snapshot when it has lines, and closes the files.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (_failure is null && (_entryCount > 0 || HasPending()))
            {
                CompactNowAsync().GetAwaiter().GetResult();
            }
        }
        finally
        {
            _stream.Dispose();
            _writeLock.Dispose();
        }
    }

    private void Append(JournalEntry entry)
    {
        string line = JsonSerializer.Serialize(entry, JsonFileContext.Default.JournalEntry);
        lock (_pendingLock)
        {
            _pending.Add(line);
            _appended++;
        }
    }

    private bool HasPending()
    {
        lock (_pendingLock)
        {
            return _pending.Count > 0;
        }
    }

    /// <summary>Writes the pending lines in the order they were reported, and flushes them to disk.</summary>
    private async Task WritePendingAsync()
    {
        List<string> batch;
        long upTo;
        lock (_pendingLock)
        {
            batch = _pending;
            upTo = _appended;
            _pending = new List<string>();
        }

        if (batch.Count == 0)
        {
            return;
        }

        StringBuilder text = new StringBuilder();
        foreach (string line in batch)
        {
            text.Append(line).Append('\n');
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
        await _stream.WriteAsync(bytes).ConfigureAwait(false);
        _stream.Flush(flushToDisk: true);

        _entryCount += batch.Count;
        Interlocked.Exchange(ref _durable, upTo);
    }

    /// <summary>
    /// Writes every record to a new snapshot and starts an empty journal of the next generation. The records are
    /// copied under the storage's lock, together with dropping the pending lines they already contain.
    /// </summary>
    private async Task CompactAsync()
    {
        InMemoryJobStorage storage = _storage ?? throw new InvalidOperationException("The journal is not attached to a storage.");

        long covered = 0;
        InMemorySnapshot records = storage.Export(() =>
        {
            lock (_pendingLock)
            {
                _pending = new List<string>();
                covered = _appended;
            }
        });

        long nextGeneration = _generation + 1;
        SnapshotDocument snapshot = new SnapshotDocument
        {
            Generation = nextGeneration,
            Jobs = records.Jobs,
            History = records.History,
            RecurringJobs = records.RecurringJobs,
            Locks = records.Locks,
            Servers = records.Servers,
            Batches = records.Batches,
            Users = records.Users,
        };

        string temporaryPath = _snapshotPath + ".tmp";
        await using (FileStream file = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(file, snapshot, JsonFileContext.Default.SnapshotDocument).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }

        File.Move(temporaryPath, _snapshotPath, overwrite: true);

        StartJournal(nextGeneration);
        _generation = nextGeneration;
        _entryCount = 0;
        Interlocked.Exchange(ref _durable, covered);
    }

    /// <summary>Empties the journal and writes its header.</summary>
    private void StartJournal(long generation)
    {
        _stream.SetLength(0);
        _stream.Seek(0, SeekOrigin.Begin);
        JournalEntry header = new JournalEntry { Kind = JournalEntryKind.Header, Generation = generation };
        _stream.Write(JsonSerializer.SerializeToUtf8Bytes(header, JsonFileContext.Default.JournalEntry));
        _stream.Write(s_newline);
        _stream.Flush(flushToDisk: true);
    }

    private void Fail(Exception exception)
    {
        lock (_pendingLock)
        {
            if (_failure is null)
            {
                _failure = exception;
            }
        }
    }

    private void ThrowIfFailed()
    {
        if (_failure is not null)
        {
            throw new InvalidOperationException("The Kairo JSON file storage could not write to disk and has stopped; restart the process.", _failure);
        }
    }
}
