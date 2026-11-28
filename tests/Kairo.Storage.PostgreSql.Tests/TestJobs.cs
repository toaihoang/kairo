namespace Kairo.Storage.PostgreSql.Tests;

/// <summary>Records the payloads the test jobs received. Registered as a singleton in each test.</summary>
public sealed class JobProbe
{
    private readonly Lock _lock = new Lock();
    private readonly List<string> _payloads = new List<string>();

    public List<string> Payloads
    {
        get
        {
            lock (_lock)
            {
                return new List<string>(_payloads);
            }
        }
    }

    public void RecordPayload(string payload)
    {
        lock (_lock)
        {
            _payloads.Add(payload);
        }
    }

    public async Task WaitForPayloadsAsync(int count, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new CancellationTokenSource(timeout);
        while (Payloads.Count < count)
        {
            await Task.Delay(20, deadline.Token);
        }
    }
}

/// <summary>Records its payload and succeeds.</summary>
public sealed class RecordingJob : IJob<string>
{
    private readonly JobProbe _probe;

    public RecordingJob(JobProbe probe)
    {
        _probe = probe;
    }

    public async Task ExecuteAsync(string payload, JobContext context, CancellationToken cancellationToken)
    {
        // A short pause keeps every job in Processing long enough for the other servers to try to take it.
        await Task.Delay(10, cancellationToken);
        _probe.RecordPayload(payload);
    }
}

/// <summary>A recurring job that records the occurrence it runs for.</summary>
public sealed class OccurrenceJob : IJob
{
    private readonly JobProbe _probe;

    public OccurrenceJob(JobProbe probe)
    {
        _probe = probe;
    }

    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        _probe.RecordPayload(context.ScheduledAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        return Task.CompletedTask;
    }
}

/// <summary>Fails on its first attempt and succeeds on the next one.</summary>
public sealed class FlakyJob : IJob<string>
{
    private readonly JobProbe _probe;

    public FlakyJob(JobProbe probe)
    {
        _probe = probe;
    }

    public Task ExecuteAsync(string payload, JobContext context, CancellationToken cancellationToken)
    {
        _probe.RecordPayload(payload);
        if (context.Attempt == 1)
        {
            throw new InvalidOperationException("First attempt fails.");
        }

        return Task.CompletedTask;
    }
}
