using Kairo.Storage;
using Microsoft.Extensions.Logging;

namespace Kairo.Internal;

/// <summary>
/// Deletes finished jobs that are past their retention (<see cref="KairoOptions.SucceededJobRetention"/> and
/// the others), and completed batches past <see cref="KairoOptions.CompletedBatchRetention"/>. Only the leader cleans, every <see cref="KairoOptions.CleanupInterval"/>, in batches, so that
/// a large backlog never holds the storage for long.
/// </summary>
internal sealed class JobCleaner
{
    public const int BatchSize = 1000;

    // A large backlog is deleted over several runs instead of in one long one.
    private const int MaxBatchesPerRun = 100;

    private readonly KairoServerContext _server;
    private readonly IJobStorage _storage;
    private readonly ServerCoordinator _coordinator;
    private readonly KairoTelemetry _telemetry;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JobCleaner> _logger;

    public JobCleaner(
        KairoServerContext server,
        IJobStorage storage,
        ServerCoordinator coordinator,
        KairoTelemetry telemetry,
        TimeProvider timeProvider,
        ILogger<JobCleaner> logger)
    {
        _server = server;
        _storage = storage;
        _coordinator = coordinator;
        _telemetry = telemetry;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _coordinator.FirstBeat.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (_coordinator.IsLeader)
            {
                await CleanUpAsync(stoppingToken).ConfigureAwait(false);
            }

            try
            {
                await Task.Delay(_server.Options.CleanupInterval, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// One cleanup run over every finished state that has a retention, and over completed batches.
    /// Returns the number of deleted jobs.
    /// </summary>
    public async Task<int> CleanUpAsync(CancellationToken cancellationToken)
    {
        KairoOptions options = _server.Options;
        int deleted = 0;
        try
        {
            deleted += await CleanUpAsync(JobState.Succeeded, options.SucceededJobRetention, cancellationToken).ConfigureAwait(false);
            deleted += await CleanUpAsync(JobState.Cancelled, options.CancelledJobRetention, cancellationToken).ConfigureAwait(false);
            deleted += await CleanUpAsync(JobState.DeadLettered, options.DeadLetteredJobRetention, cancellationToken).ConfigureAwait(false);
            await CleanUpBatchesAsync(options.CompletedBatchRetention, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down; the next leader goes on.
        }
#pragma warning disable CA1031 // Keep cleaning on later runs; the storage may be back by then.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.CleanupFailed(_logger, ex);
        }

        return deleted;
    }

    private async Task<int> CleanUpAsync(JobState state, TimeSpan? retention, CancellationToken cancellationToken)
    {
        if (!retention.HasValue)
        {
            return 0;
        }

        DateTimeOffset completedBefore = _timeProvider.GetUtcNow() - retention.Value;
        int deleted = 0;
        for (int batch = 0; batch < MaxBatchesPerRun; batch++)
        {
            int deletedInBatch = await _storage.DeleteFinishedJobsAsync(state, completedBefore, BatchSize, cancellationToken).ConfigureAwait(false);
            deleted += deletedInBatch;
            if (deletedInBatch < BatchSize)
            {
                break;
            }
        }

        if (deleted > 0)
        {
            _telemetry.JobsDeleted(state, deleted);
            Log.JobsDeleted(_logger, deleted, state, retention.Value);
        }

        return deleted;
    }

    private async Task CleanUpBatchesAsync(TimeSpan? retention, CancellationToken cancellationToken)
    {
        if (!retention.HasValue)
        {
            return;
        }

        DateTimeOffset completedBefore = _timeProvider.GetUtcNow() - retention.Value;
        int deleted = 0;
        for (int batch = 0; batch < MaxBatchesPerRun; batch++)
        {
            int deletedInBatch = await _storage.DeleteFinishedBatchesAsync(completedBefore, BatchSize, cancellationToken).ConfigureAwait(false);
            deleted += deletedInBatch;
            if (deletedInBatch < BatchSize)
            {
                break;
            }
        }

        if (deleted > 0)
        {
            Log.BatchesDeleted(_logger, deleted, retention.Value);
        }
    }
}
