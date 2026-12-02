using Kairo.Storage;

namespace Kairo.Internal;

/// <summary>Collects the job records of one batch for <see cref="JobClient.StartBatchAsync"/>.</summary>
internal sealed class BatchBuilder : IBatchBuilder
{
    private readonly string _batchId;
    private readonly DateTimeOffset _now;
    private readonly JobRegistry _registry;
    private readonly JobFactory _jobFactory;
    private readonly KairoSerializer _serializer;

    public BatchBuilder(string batchId, DateTimeOffset now, JobRegistry registry, JobFactory jobFactory, KairoSerializer serializer)
    {
        _batchId = batchId;
        _now = now;
        _registry = registry;
        _jobFactory = jobFactory;
        _serializer = serializer;
    }

    public List<JobRecord> Jobs { get; } = new List<JobRecord>();

    public string Enqueue<TJob>(EnqueueOptions? options = null)
        where TJob : IJob
        => Add(typeof(TJob), payload: null, _now, options);

    public string Enqueue<TJob, TPayload>(TPayload payload, EnqueueOptions? options = null)
        where TJob : IJob<TPayload>
        => Add(typeof(TJob), _serializer.Serialize(payload), _now, options);

    public string Schedule<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null)
        where TJob : IJob
        => Add(typeof(TJob), payload: null, runAt, options);

    public string Schedule<TJob, TPayload>(TPayload payload, DateTimeOffset runAt, EnqueueOptions? options = null)
        where TJob : IJob<TPayload>
        => Add(typeof(TJob), _serializer.Serialize(payload), runAt, options);

    public string Schedule<TJob>(TimeSpan delay, EnqueueOptions? options = null)
        where TJob : IJob
        => Add(typeof(TJob), payload: null, _now + delay, options);

    public string Schedule<TJob, TPayload>(TPayload payload, TimeSpan delay, EnqueueOptions? options = null)
        where TJob : IJob<TPayload>
        => Add(typeof(TJob), _serializer.Serialize(payload), _now + delay, options);

    private string Add(Type jobType, string? payload, DateTimeOffset dueAt, EnqueueOptions? options)
    {
        if (Jobs.Count == BatchRules.MaxJobCount)
        {
            throw new ArgumentException($"A batch has at most {BatchRules.MaxJobCount} jobs.");
        }

        string? queue = null;
        if (options is not null)
        {
            if (options.IdempotencyKey is not null)
            {
                throw new ArgumentException("A job of a batch cannot have an idempotency key.", nameof(options));
            }

            queue = options.Queue;
        }

        JobDescriptor descriptor = _registry.GetJob(jobType);
        JobRecord job = _jobFactory.Create(descriptor, payload, dueAt, _now, queue, batchId: _batchId);
        Jobs.Add(job);
        return job.Id;
    }
}
