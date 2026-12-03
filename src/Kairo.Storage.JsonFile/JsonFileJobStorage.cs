using Kairo.Storage.InMemory;
using Kairo.Storage.JsonFile.Internal;

namespace Kairo.Storage.JsonFile;

/// <summary>
/// Keeps jobs in memory, like <see cref="InMemoryJobStorage"/>, and makes them durable in a JSON file: every
/// change is written to a journal and flushed to disk before the call returns, so jobs survive a crash or a
/// restart. For one process without a database, such as a small service, a desktop app or a device.
/// </summary>
/// <remarks>
/// <para>
/// One process per file: the storage holds an exclusive lock on "{Path}.lock", and a second storage on the
/// same path fails at once. Use PostgreSQL or SQL Server for several servers.
/// </para>
/// <para>
/// Startup reads the snapshot and replays the journal; the journal is folded into a new snapshot every
/// <see cref="JsonFileStorageOptions.CompactAfterEntries"/> lines and when the storage is disposed.
/// </para>
/// </remarks>
public sealed class JsonFileJobStorage : IJobStorage, IUserStorage, IAsyncDisposable, IDisposable
{
    private readonly FileStream _lockFile;
    private readonly Journal _journal;
    private readonly InMemoryJobStorage _records;
    private bool _disposed;

    /// <summary>Opens the files, or creates them, and loads the stored jobs.</summary>
    /// <exception cref="InvalidOperationException">Another storage, in this or another process, uses the same path.</exception>
    /// <exception cref="InvalidDataException">The snapshot or the journal is damaged.</exception>
    public JsonFileJobStorage(JsonFileStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        string snapshotPath = System.IO.Path.GetFullPath(options.Path!);
        string? directory = System.IO.Path.GetDirectoryName(snapshotPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SnapshotPath = snapshotPath;
        _lockFile = OpenLockFile(snapshotPath + ".lock");
        try
        {
            string journalPath = snapshotPath + ".journal";
            LoadedState loaded = StateLoader.Load(snapshotPath, journalPath);
            _journal = new Journal(snapshotPath, journalPath, options.CompactAfterEntries, loaded);
            _records = new InMemoryJobStorage(_journal);
            _records.Import(loaded.State);
            _journal.Attach(_records);
        }
        catch
        {
            _lockFile.Dispose();
            throw;
        }
    }

    /// <summary>The full path of the snapshot file.</summary>
    public string SnapshotPath { get; }

    /// <inheritdoc/>
    public Task<string> CreateAsync(JobRecord job, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.CreateAsync(job, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobRecord>> AcquireAsync(AcquireRequest request, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.AcquireAsync(request, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyCollection<string>> RenewLeasesAsync(string owner, IReadOnlyCollection<string> jobIds, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.RenewLeasesAsync(owner, jobIds, leaseExpiresAt, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<bool> TransitionAsync(JobTransition transition, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.TransitionAsync(transition, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<JobRecord?> GetAsync(string jobId, CancellationToken cancellationToken)
    {
        return _records.GetAsync(jobId, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobHistoryEntry>> GetHistoryAsync(string jobId, CancellationToken cancellationToken)
    {
        return _records.GetHistoryAsync(jobId, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<RecurringJobRecord?> GetRecurringAsync(string name, CancellationToken cancellationToken)
    {
        return _records.GetRecurringAsync(name, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken cancellationToken)
    {
        return _records.GetRecurringJobsAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public Task SaveRecurringAsync(RecurringJobRecord record, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.SaveRecurringAsync(record, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<bool> TryAdvanceRecurringAsync(RecurringAdvance advance, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.TryAdvanceRecurringAsync(advance, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<bool> TryAcquireLockAsync(string name, string owner, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.TryAcquireLockAsync(name, owner, now, expiresAt, cancellationToken));
    }

    /// <inheritdoc/>
    public Task ReleaseLockAsync(string name, string owner, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.ReleaseLockAsync(name, owner, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<string?> GetLockOwnerAsync(string name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return _records.GetLockOwnerAsync(name, now, cancellationToken);
    }

    /// <inheritdoc/>
    public Task HeartbeatAsync(ServerRecord server, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.HeartbeatAsync(server, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken cancellationToken)
    {
        return _records.GetServersAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public Task RemoveServerAsync(string serverId, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.RemoveServerAsync(serverId, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<DeadServerCleanup> RemoveDeadServersAsync(DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.RemoveDeadServersAsync(heartbeatBefore, now, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobCount>> CountJobsAsync(CancellationToken cancellationToken)
    {
        return _records.CountJobsAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JobRecord>> ListJobsAsync(JobQuery query, CancellationToken cancellationToken)
    {
        return _records.ListJobsAsync(query, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteFinishedJobsAsync(JobState state, DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.DeleteFinishedJobsAsync(state, completedBefore, maxCount, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<bool> RequeueAsync(string jobId, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.RequeueAsync(jobId, now, reason, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<bool> SetRecurringPausedAsync(string name, bool isPaused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.SetRecurringPausedAsync(name, isPaused, now, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<UserRecord?> GetUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        return _records.GetUserAsync(normalizedUserName, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<UserRecord>> ListUsersAsync(CancellationToken cancellationToken)
    {
        return _records.ListUsersAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public Task<bool> CreateUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.CreateUserAsync(user, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<bool> SaveUserAsync(UserRecord user, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.SaveUserAsync(user, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<bool> DeleteUserAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.DeleteUserAsync(normalizedUserName, cancellationToken));
    }

    /// <inheritdoc/>
    public Task CreateBatchAsync(BatchRecord batch, IReadOnlyList<JobRecord> jobs, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.CreateBatchAsync(batch, jobs, cancellationToken));
    }

    /// <inheritdoc/>
    public Task<BatchRecord?> GetBatchAsync(string batchId, CancellationToken cancellationToken)
    {
        return _records.GetBatchAsync(batchId, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<BatchRecord>> ListBatchesAsync(BatchQuery query, CancellationToken cancellationToken)
    {
        return _records.ListBatchesAsync(query, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<int> DeleteFinishedBatchesAsync(DateTimeOffset completedBefore, int maxCount, CancellationToken cancellationToken)
    {
        return WriteAsync(_records.DeleteFinishedBatchesAsync(completedBefore, maxCount, cancellationToken));
    }

    /// <summary>Writes every record to a new snapshot and empties the journal now.</summary>
    public Task CompactAsync()
    {
        return _journal.CompactNowAsync();
    }

    /// <summary>Folds the journal into the snapshot, closes the files and releases the lock.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _journal.Dispose();
        }
        finally
        {
            _lockFile.Dispose();
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The number of journal lines since the last snapshot.</summary>
    internal int JournalEntryCount => _journal.EntryCount;

    /// <summary>The generation of the current snapshot; it grows with every compaction.</summary>
    internal long Generation => _journal.Generation;

    private static FileStream OpenLockFile(string lockPath)
    {
        try
        {
            // FileShare.None: a second storage, here or in another process, cannot open it while this one lives.
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"The Kairo JSON file storage at '{lockPath}' is already in use, by this or another process. A JSON file storage serves one process; use PostgreSQL or SQL Server for several.",
                ex);
        }
    }

    /// <summary>
    /// Waits for the in-memory change, then until it is on disk. The changes are committed even when the call
    /// throws, since an operation may have changed some records before it failed.
    /// </summary>
    private async Task<T> WriteAsync<T>(Task<T> operation)
    {
        try
        {
            return await operation.ConfigureAwait(false);
        }
        finally
        {
            await _journal.CommitAsync().ConfigureAwait(false);
        }
    }

    private async Task WriteAsync(Task operation)
    {
        try
        {
            await operation.ConfigureAwait(false);
        }
        finally
        {
            await _journal.CommitAsync().ConfigureAwait(false);
        }
    }
}
