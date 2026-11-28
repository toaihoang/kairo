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

    private Task<string> CreateAsync(
        Type jobType,
        string? payload,
        DateTimeOffset? runAt,
        EnqueueOptions? options,
        CancellationToken cancellationToken)
    {
        return CreateAsync(jobType, payload, runAt, parentJobId: null, ContinueWhen.Succeeded, options, cancellationToken);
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
        if (!Enum.IsDefined(continueWhen))
        {
            throw new ArgumentOutOfRangeException(nameof(continueWhen), continueWhen, "Unknown ContinueWhen value.");
        }

        return CreateAsync(jobType, payload, runAt: null, parentJobId, continueWhen, options, cancellationToken);
    }

    private async Task<string> CreateAsync(
        Type jobType,
        string? payload,
        DateTimeOffset? runAt,
        string? parentJobId,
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

        JobRecord job = _jobFactory.Create(descriptor, payload, dueAt, now, queue, idempotencyKey, recurringJobName: null, parentJobId, continueWhen);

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
