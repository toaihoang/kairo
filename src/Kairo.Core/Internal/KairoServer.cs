using Kairo.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kairo.Internal;

/// <summary>
/// The hosted service that runs the queue workers, the lease renewer, the server coordinator
/// (heartbeats and leader election) and the recurring scheduler.
/// </summary>
/// <remarks>
/// Shutdown order: stop fetching and scheduling, give up leadership so another server takes over
/// the recurring jobs, wait up to ShutdownTimeout for running jobs, cancel the jobs still running
/// (they are given back to their queue), then stop renewing leases and heartbeats, and leave the
/// server registry. Heartbeats run until the end, so the leader never takes a stopping server for dead.
/// </remarks>
internal sealed class KairoServer : IHostedService, IDisposable
{
    private readonly KairoServerContext _server;
    private readonly IJobStorage _storage;
    private readonly JobExecutor _executor;
    private readonly RunningJobs _runningJobs;
    private readonly JobSignal _signal;
    private readonly LeaseRenewer _leaseRenewer;
    private readonly RecurringJobScheduler _scheduler;
    private readonly ServerCoordinator _coordinator;
    private readonly JobCleaner _cleaner;
    private readonly IEnumerable<IJobNotificationListener> _notificationListeners;
    private readonly TimeProvider _timeProvider;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<KairoServer> _logger;

    private readonly CancellationTokenSource _stopFetching = new CancellationTokenSource();
    private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
    private readonly CancellationTokenSource _stopBackground = new CancellationTokenSource();
    private readonly List<Task> _workerTasks = new List<Task>();
    private readonly List<Task> _backgroundTasks = new List<Task>();
    private Task _schedulerTask = Task.CompletedTask;

    public KairoServer(
        KairoServerContext server,
        IJobStorage storage,
        JobExecutor executor,
        RunningJobs runningJobs,
        JobSignal signal,
        LeaseRenewer leaseRenewer,
        RecurringJobScheduler scheduler,
        ServerCoordinator coordinator,
        JobCleaner cleaner,
        IEnumerable<IJobNotificationListener> notificationListeners,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory)
    {
        _server = server;
        _storage = storage;
        _executor = executor;
        _runningJobs = runningJobs;
        _signal = signal;
        _leaseRenewer = leaseRenewer;
        _scheduler = scheduler;
        _coordinator = coordinator;
        _cleaner = cleaner;
        _notificationListeners = notificationListeners;
        _timeProvider = timeProvider;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<KairoServer>();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ILogger workerLogger = _loggerFactory.CreateLogger<QueueWorker>();
        foreach (KeyValuePair<string, QueueOptions> queue in _server.Options.Queues)
        {
            QueueWorker worker = new QueueWorker(
                queue.Key,
                queue.Value.WorkerCount,
                _server,
                _storage,
                _executor,
                _runningJobs,
                _signal,
                _timeProvider,
                workerLogger);

            _workerTasks.Add(Task.Run(() => worker.RunAsync(_stopFetching.Token, _shutdown.Token), CancellationToken.None));
        }

        _backgroundTasks.Add(Task.Run(() => _leaseRenewer.RunAsync(_stopBackground.Token), CancellationToken.None));
        _backgroundTasks.Add(Task.Run(() => _coordinator.RunAsync(_stopBackground.Token), CancellationToken.None));
        _schedulerTask = Task.Run(() => _scheduler.RunAsync(_stopFetching.Token), CancellationToken.None);
        _backgroundTasks.Add(Task.Run(() => _cleaner.RunAsync(_stopFetching.Token), CancellationToken.None));

        // Storage notifications (for example from other processes) wake the workers like local enqueues do.
        foreach (IJobNotificationListener listener in _notificationListeners)
        {
            _backgroundTasks.Add(Task.Run(() => RunListenerAsync(listener), CancellationToken.None));
        }

        string queueNames = string.Join(", ", _server.Options.Queues.Keys);
        Log.ServerStarted(_logger, _server.Options.ServerName, queueNames);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopFetching.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_workerTasks).ConfigureAwait(false);
        await _schedulerTask.ConfigureAwait(false);

        // The scheduler has stopped, so another server can take over the recurring jobs now.
        await _coordinator.ResignAsync(cancellationToken).ConfigureAwait(false);

        bool allJobsFinished = await WaitForRunningJobsAsync(cancellationToken).ConfigureAwait(false);
        if (!allJobsFinished)
        {
            await CancelRunningJobsAsync(cancellationToken).ConfigureAwait(false);
        }

        // Leases are renewed until here, so jobs that were still finishing kept their leases.
        await _stopBackground.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_backgroundTasks).ConfigureAwait(false);
        await _coordinator.LeaveAsync(cancellationToken).ConfigureAwait(false);

        Log.ServerStopped(_logger, _server.Options.ServerName);
    }

    public void Dispose()
    {
        _stopFetching.Dispose();
        _shutdown.Dispose();
        _stopBackground.Dispose();
    }

    /// <summary>Runs a listener until fetching stops. A failing listener only costs the wake-ups; polling still works.</summary>
    private async Task RunListenerAsync(IJobNotificationListener listener)
    {
        try
        {
            await listener.ListenAsync(_signal.Notify, _stopFetching.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopFetching.IsCancellationRequested)
        {
            // Normal shutdown.
        }
#pragma warning disable CA1031 // Workers keep polling, so the server keeps running without notifications.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.NotificationListenerFailed(_logger, ex, listener.GetType().Name);
        }
    }

    /// <summary>Returns false when jobs are still running after ShutdownTimeout, or the host stopped waiting.</summary>
    private async Task<bool> WaitForRunningJobsAsync(CancellationToken hostCancellation)
    {
        try
        {
            await _runningJobs.WhenAllCompleted()
                .WaitAsync(_server.Options.ShutdownTimeout, _timeProvider, hostCancellation)
                .ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Cancels the running jobs; each one gives itself back to its queue.</summary>
    private async Task CancelRunningJobsAsync(CancellationToken hostCancellation)
    {
        Log.ShutdownTimedOut(_logger, _runningJobs.Count, _server.Options.ShutdownTimeout);
        await _shutdown.CancelAsync().ConfigureAwait(false);

        // Cancelled jobs need a moment to record that they were given back.
        try
        {
            await _runningJobs.WhenAllCompleted().WaitAsync(hostCancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The host stopped waiting; leases of jobs still running expire and other servers recover them.
        }
    }
}
