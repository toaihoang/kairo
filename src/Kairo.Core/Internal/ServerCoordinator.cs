using System.Diagnostics.Metrics;
using Kairo.Storage;
using Microsoft.Extensions.Logging;

namespace Kairo.Internal;

/// <summary>
/// Coordinates this server with the other servers on the same storage. Every heartbeat interval it
/// records that the server is alive, takes or renews the leadership of its application, and, as
/// leader, removes dead servers so their jobs run elsewhere at once.
/// </summary>
/// <remarks>
/// Leadership is a lock in storage that expires after <see cref="KairoOptions.ServerTimeout"/>; the
/// leader renews it on every heartbeat, and another server takes it over when the leader dies.
/// Only the leader schedules recurring jobs. Leadership saves work but is not what keeps occurrences
/// unique: two servers that both think they lead, for a moment, still cannot create an occurrence
/// twice, because each tick is a compare-and-set in storage.
/// </remarks>
internal sealed class ServerCoordinator : IDisposable
{
    private readonly KairoServerContext _server;
    private readonly IJobStorage _storage;
    private readonly JobSignal _signal;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ServerCoordinator> _logger;
    private readonly DateTimeOffset _startedAt;
    private readonly TaskCompletionSource _firstBeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    // Elections and resignation run one at a time, so a resignation never misses a lock that an
    // election in flight has just taken.
    private readonly SemaphoreSlim _leadershipLock = new SemaphoreSlim(1, 1);

    private readonly Lock _statusLock = new Lock();

    private volatile bool _isLeader;
    private volatile bool _hasResigned;
    private HeartbeatStatus _status = HeartbeatStatus.NotRunning;

    public ServerCoordinator(
        KairoServerContext server,
        IJobStorage storage,
        JobSignal signal,
        KairoTelemetry telemetry,
        TimeProvider timeProvider,
        ILogger<ServerCoordinator> logger)
    {
        _server = server;
        _storage = storage;
        _signal = signal;
        _timeProvider = timeProvider;
        _logger = logger;
        _startedAt = timeProvider.GetUtcNow();
        LeaderLockName = KairoLocks.Leader(server.ApplicationName);

        telemetry.Meter.CreateObservableGauge(
            "kairo.server.leader",
            ObserveLeadership,
            "{server}",
            "1 while this server leads its application, 0 while it runs without leading.");
    }

    /// <summary>The heartbeats of this server so far, for the health check.</summary>
    public HeartbeatStatus Status
    {
        get
        {
            lock (_statusLock)
            {
                return _status;
            }
        }
    }

    /// <summary>The lock that the leader of this server's application holds.</summary>
    public string LeaderLockName { get; }

    /// <summary>True while this server leads its application, as of the latest heartbeat.</summary>
    public bool IsLeader => _isLeader;

    /// <summary>Completes after the first heartbeat, successful or not, so the scheduler knows whether it leads.</summary>
    public Task FirstBeat => _firstBeat.Task;

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        UpdateStatus(status => status with { IsRunning = true });
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await BeatAsync(stoppingToken).ConfigureAwait(false);

                try
                {
                    await Task.Delay(_server.Options.HeartbeatInterval, _timeProvider, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            UpdateStatus(status => status with { IsRunning = false });
        }
    }

    /// <summary>One heartbeat: record this server, elect the leader, and as leader remove dead servers.</summary>
    public async Task BeatAsync(CancellationToken cancellationToken)
    {
        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            await _storage.HeartbeatAsync(CreateRecord(now), cancellationToken).ConfigureAwait(false);
            await ElectAsync(now, cancellationToken).ConfigureAwait(false);

            if (_isLeader)
            {
                await RemoveDeadServersAsync(now, cancellationToken).ConfigureAwait(false);
            }

            UpdateStatus(status => status with { LastSuccessAt = now, LastAttemptAt = now, LastError = null });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
#pragma warning disable CA1031 // Keep beating; the storage may be back on the next heartbeat.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Without a confirmed renewal, another server may lead by now.
            SetLeader(false);
            Log.HeartbeatFailed(_logger, ex);
            DateTimeOffset failedAt = _timeProvider.GetUtcNow();
            UpdateStatus(status => status with { LastAttemptAt = failedAt, LastError = ex });
        }
        finally
        {
            _firstBeat.TrySetResult();
        }
    }

    /// <summary>
    /// Gives up leadership for good, so another server can take over the recurring jobs while this one
    /// finishes its running jobs. Called when the server stops fetching jobs.
    /// </summary>
    public async Task ResignAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _leadershipLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The host stopped waiting; the lock expires after ServerTimeout.
            _hasResigned = true;
            SetLeader(false);
            return;
        }

        try
        {
            _hasResigned = true;
            if (!_isLeader)
            {
                return;
            }

            SetLeader(false);
            await _storage.ReleaseLockAsync(LeaderLockName, _server.Owner, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The lock expires on its own; another server takes over after ServerTimeout.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.CoordinationCleanupFailed(_logger, ex);
        }
        finally
        {
            _leadershipLock.Release();
        }
    }

    public void Dispose()
    {
        _leadershipLock.Dispose();
    }

    /// <summary>Removes this server from the registry. Called last when the server stops.</summary>
    public async Task LeaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _storage.RemoveServerAsync(_server.Owner, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The leader removes the stale record after ServerTimeout.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.CoordinationCleanupFailed(_logger, ex);
        }
    }

    private async Task ElectAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _leadershipLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_hasResigned)
            {
                return;
            }

            DateTimeOffset expiresAt = now + _server.Options.ServerTimeout;
            bool isLeader = await _storage.TryAcquireLockAsync(LeaderLockName, _server.Owner, now, expiresAt, cancellationToken).ConfigureAwait(false);
            SetLeader(isLeader);
        }
        finally
        {
            _leadershipLock.Release();
        }
    }

    private async Task RemoveDeadServersAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        DateTimeOffset heartbeatBefore = now - _server.Options.ServerTimeout;
        DeadServerCleanup cleanup = await _storage.RemoveDeadServersAsync(heartbeatBefore, now, cancellationToken).ConfigureAwait(false);
        if (cleanup.ServerIds.Count == 0)
        {
            return;
        }

        Log.DeadServersRemoved(_logger, cleanup.ServerIds.Count, string.Join(", ", cleanup.ServerIds), cleanup.ReleasedJobCount);

        // The released jobs are due now; this server's own workers may take them too.
        if (cleanup.ReleasedJobCount > 0)
        {
            _signal.Notify();
        }
    }

    private void UpdateStatus(Func<HeartbeatStatus, HeartbeatStatus> change)
    {
        lock (_statusLock)
        {
            _status = change(_status);
        }
    }

    /// <summary>Reports leadership only while the server runs; a process that only creates jobs reports nothing.</summary>
    private IEnumerable<Measurement<int>> ObserveLeadership()
    {
        if (!Status.IsRunning)
        {
            return Array.Empty<Measurement<int>>();
        }

        int value = 0;
        if (_isLeader)
        {
            value = 1;
        }

        Measurement<int> measurement = new Measurement<int>(
            value,
            new KeyValuePair<string, object?>("kairo.application", _server.ApplicationName),
            new KeyValuePair<string, object?>("kairo.server.name", _server.Options.ServerName));
        return new[] { measurement };
    }

    private void SetLeader(bool isLeader)
    {
        if (_isLeader == isLeader)
        {
            return;
        }

        _isLeader = isLeader;
        if (isLeader)
        {
            Log.LeadershipAcquired(_logger, _server.Options.ServerName, _server.ApplicationName);
        }
        else
        {
            Log.LeadershipLost(_logger, _server.Options.ServerName, _server.ApplicationName);
        }
    }

    private ServerRecord CreateRecord(DateTimeOffset now)
    {
        int workerCount = 0;
        foreach (QueueOptions queue in _server.Options.Queues.Values)
        {
            workerCount += queue.WorkerCount;
        }

        return new ServerRecord
        {
            Id = _server.Owner,
            Name = _server.Options.ServerName,
            ApplicationName = _server.ApplicationName,
            Queues = _server.Options.Queues.Keys.ToArray(),
            WorkerCount = workerCount,
            StartedAt = _startedAt,
            HeartbeatAt = now,
        };
    }
}
