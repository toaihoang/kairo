using System.Diagnostics;
using Kairo.Storage;

namespace Kairo.Internal;

internal sealed class JobClient : IJobClient
{
    private readonly IJobStorage _storage;
    private readonly JobRegistry _registry;
    private readonly JobFactory _jobFactory;
    private readonly KairoSerializer _serializer;
    private readonly JobSignal _signal;
    private readonly KairoTelemetry _telemetry;
    private readonly TimeProvider _timeProvider;

    public JobClient(
        IJobStorage storage,
        JobRegistry registry,
        JobFactory jobFactory,
        KairoSerializer serializer,
        JobSignal signal,
        KairoTelemetry telemetry,
        TimeProvider timeProvider)
    {
        _storage = storage;
        _registry = registry;
        _jobFactory = jobFactory;
        _serializer = serializer;
        _signal = signal;
        _telemetry = telemetry;
        _timeProvider = timeProvider;
    }

    public Task<string> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob
        => CreateAsync(typeof(TJob), payload: null, runAt: null, options, cancellationToken);

    public Task<string> EnqueueAsync<TJob, TPayload>(TPayload payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>
        => CreateAsync(typeof(TJob), _serializer.Serialize(payload), runAt: null, options, cancellationToken);

    public Task<string> ScheduleAsync<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob
        => CreateAsync(typeof(TJob), payload: null, runAt, options, cancellationToken);

    public Task<string> ScheduleAsync<TJob, TPayload>(TPayload payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>
        => CreateAsync(typeof(TJob), _serializer.Serialize(payload), runAt, options, cancellationToken);

    public Task<string> ScheduleAsync<TJob>(TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob
        => CreateAsync(typeof(TJob), payload: null, _timeProvider.GetUtcNow() + delay, options, cancellationToken);

    public Task<string> ScheduleAsync<TJob, TPayload>(TPayload payload, TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>
        => CreateAsync(typeof(TJob), _serializer.Serialize(payload), _timeProvider.GetUtcNow() + delay, options, cancellationToken);

    public Task<string> ContinueWithAsync<TJob>(string parentJobId, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob
        => CreateContinuationAsync(typeof(TJob), parentJobId, payload: null, continueWhen, options, cancellationToken);

    public Task<string> ContinueWithAsync<TJob, TPayload>(string parentJobId, TPayload payload, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>
        => CreateContinuationAsync(typeof(TJob), parentJobId, _serializer.Serialize(payload), continueWhen, options, cancellationToken);

    public Task<string> ContinueBatchWithAsync<TJob>(string batchId, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob
        => CreateBatchContinuationAsync(typeof(TJob), batchId, payload: null, continueWhen, options, cancellationToken);

    public Task<string> ContinueBatchWithAsync<TJob, TPayload>(string batchId, TPayload payload, ContinueWhen continueWhen = ContinueWhen.Succeeded, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : IJob<TPayload>
        => CreateBatchContinuationAsync(typeof(TJob), batchId, _serializer.Serialize(payload), continueWhen, options, cancellationToken);

    public async Task<string> StartBatchAsync(Action<IBatchBuilder> addJobs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addJobs);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        string batchId = Guid.CreateVersion7(now).ToString("N");
        BatchBuilder builder = new BatchBuilder(batchId, now, _registry, _jobFactory, _serializer);
        addJobs(builder);

        List<JobRecord> jobs = builder.Jobs;
        if (jobs.Count == 0)
        {
            throw new ArgumentException("The batch has no jobs; add at least one.", nameof(addJobs));
        }

        BatchRecord batch = new BatchRecord { Id = batchId, CreatedAt = now, JobCount = jobs.Count };
        using (Activity? activity = KairoTelemetry.StartCreateBatch(batchId, jobs))
        {
            try
            {
                await _storage.CreateBatchAsync(batch, jobs, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                activity?.AddException(ex);
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                throw;
            }
        }

        foreach (JobRecord job in jobs)
        {
            _telemetry.JobCreated(job);
        }

        _signal.Notify();
        return batchId;
    }

    private Task<string> CreateAsync(
        Type jobType,
        string? payload,
        DateTimeOffset? runAt,
        EnqueueOptions? options,
        CancellationToken cancellationToken)
    {
        return CreateAsync(jobType, payload, runAt, parentJobId: null, parentBatchId: null, ContinueWhen.Succeeded, options, cancellationToken);
    }

    private Task<string> CreateContinuationAsync(
        Type jobType,
        string parentJobId,
        string? payload,
        ContinueWhen continueWhen,
        EnqueueOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(parentJobId);
        ValidateContinueWhen(continueWhen);
        return CreateAsync(jobType, payload, runAt: null, parentJobId, parentBatchId: null, continueWhen, options, cancellationToken);
    }

    private Task<string> CreateBatchContinuationAsync(
        Type jobType,
        string batchId,
        string? payload,
        ContinueWhen continueWhen,
        EnqueueOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(batchId);
        ValidateContinueWhen(continueWhen);
        return CreateAsync(jobType, payload, runAt: null, parentJobId: null, batchId, continueWhen, options, cancellationToken);
    }

    private static void ValidateContinueWhen(ContinueWhen continueWhen)
    {
        if (!Enum.IsDefined(continueWhen))
        {
            throw new ArgumentOutOfRangeException(nameof(continueWhen), continueWhen, "Unknown ContinueWhen value.");
        }
    }

    private async Task<string> CreateAsync(
        Type jobType,
        string? payload,
        DateTimeOffset? runAt,
        string? parentJobId,
        string? parentBatchId,
        ContinueWhen continueWhen,
        EnqueueOptions? options,
        CancellationToken cancellationToken)
    {
        JobDescriptor descriptor = _registry.GetJob(jobType);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        DateTimeOffset dueAt = now;
        if (runAt.HasValue)
        {
            dueAt = runAt.Value;
        }

        string? queue = null;
        string? idempotencyKey = null;
        if (options is not null)
        {
            queue = options.Queue;
            idempotencyKey = options.IdempotencyKey;
        }

        JobRecord job = _jobFactory.Create(descriptor, payload, dueAt, now, queue, idempotencyKey, recurringJobName: null, parentJobId, continueWhen, parentBatchId: parentBatchId);
        return await StoreAsync(job, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RequeueAsync(string jobId, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(jobId);
        string historyReason = reason ?? "Requeued by hand.";

        bool requeued = await _storage.RequeueAsync(jobId, _timeProvider.GetUtcNow(), historyReason, cancellationToken).ConfigureAwait(false);
        if (requeued)
        {
            _signal.Notify();
        }

        return requeued;
    }

    public async Task<string> TriggerRecurringJobAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        RecurringJobDefinition? definition = _registry.FindRecurringJob(name);
        if (definition is null)
        {
            throw new ArgumentException($"This application has no recurring job named '{name}'.", nameof(name));
        }

        RecurringJobRecord? record = await _storage.GetRecurringAsync(name, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            throw new InvalidOperationException($"The recurring job '{name}' is not stored yet; a running server stores it at startup.");
        }

        // Like a scheduled occurrence, with the stored payload and queue, but without an idempotency key:
        // every manual run is a new job, and the schedule is not changed.
        DateTimeOffset now = _timeProvider.GetUtcNow();
        JobRecord job = _jobFactory.Create(definition.Job, record.Payload, dueAt: now, now, queue: record.Queue, idempotencyKey: null, recurringJobName: name);
        return await StoreAsync(job, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> PauseRecurringJobAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _storage.SetRecurringPausedAsync(name, isPaused: true, _timeProvider.GetUtcNow(), cancellationToken);
    }

    public Task<bool> ResumeRecurringJobAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _storage.SetRecurringPausedAsync(name, isPaused: false, _timeProvider.GetUtcNow(), cancellationToken);
    }

    /// <summary>Stores a new job inside its producer span, counts it, and wakes the workers when it is due.</summary>
    private async Task<string> StoreAsync(JobRecord job, CancellationToken cancellationToken)
    {
        using Activity? activity = KairoTelemetry.StartCreate(ref job);
        string jobId;
        try
        {
            jobId = await _storage.CreateAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity?.AddException(ex);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }

        activity?.SetTag("messaging.message.id", jobId);
        _telemetry.JobCreated(job);

        // A continuation of a finished parent is enqueued at once by the storage.
        if (job.State is JobState.Enqueued or JobState.Awaiting)
        {
            _signal.Notify();
        }

        return jobId;
    }
}
