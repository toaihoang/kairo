using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Core.Tests;

/// <summary>Continuations through <see cref="IJobClient.ContinueWithAsync{TJob}"/>, run with the test host.</summary>
public class ContinuationTests
{
    private readonly JobProbe _probe = new JobProbe();

    [Fact]
    public async Task Continuation_RunsAfterItsParentSucceeds_WithItsPayload()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo
            .AddJob<RecordingJob>()
            .AddJob<GreetingJob, Greeting>());

        string parentId = await host.Client.EnqueueAsync<RecordingJob>();
        string childId = await host.Client.ContinueWithAsync<GreetingJob, Greeting>(parentId, new Greeting("after"));
        Assert.Equal(JobState.Awaiting, (await host.GetJobAsync(childId)).State);

        // One call runs the parent, then the continuation it released.
        Assert.Equal(2, await host.RunDueJobsAsync());

        Assert.Equal(new Greeting("after"), Assert.Single(_probe.Payloads));
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(childId)).State);
        Assert.Equal(parentId, _probe.Runs[0].JobId);
    }

    [Fact]
    public async Task JobContext_OfAContinuation_HasTheParentJobId()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());

        string parentId = await host.Client.EnqueueAsync<RecordingJob>();
        string childId = await host.Client.ContinueWithAsync<RecordingJob>(parentId);
        await host.RunDueJobsAsync();

        Assert.Null(_probe.Runs[0].ParentJobId);
        Assert.Equal(childId, _probe.Runs[1].JobId);
        Assert.Equal(parentId, _probe.Runs[1].ParentJobId);
    }

    [Fact]
    public async Task ContinueWhenDeadLettered_RunsOnlyAfterTheParentFailedForGood()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo
            .AddJob<FailingJob>("failing", options =>
            {
                options.MaxAttempts = 2;
                options.Backoff = Backoff.Fixed(TimeSpan.Zero);
            })
            .AddJob<RecordingJob>());

        string parentId = await host.Client.EnqueueAsync<FailingJob>();
        string onFailure = await host.Client.ContinueWithAsync<RecordingJob>(parentId, ContinueWhen.DeadLettered);
        string onSuccess = await host.Client.ContinueWithAsync<RecordingJob>(parentId, ContinueWhen.Succeeded);

        // Two failed attempts, then the failure handler.
        Assert.Equal(3, await host.RunDueJobsAsync());

        Assert.Equal(JobState.DeadLettered, (await host.GetJobAsync(parentId)).State);
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(onFailure)).State);
        Assert.Equal(JobState.Cancelled, (await host.GetJobAsync(onSuccess)).State);
    }

    [Fact]
    public async Task Chain_RunsInOrder()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());

        string first = await host.Client.EnqueueAsync<RecordingJob>();
        string second = await host.Client.ContinueWithAsync<RecordingJob>(first);
        string third = await host.Client.ContinueWithAsync<RecordingJob>(second);

        Assert.Equal(3, await host.RunDueJobsAsync());

        Assert.Equal(new[] { first, second, third }, _probe.Runs.Select(run => run.JobId));
    }

    [Fact]
    public async Task Continuation_OfAFinishedParent_RunsAtOnce()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());
        string parentId = await host.Client.EnqueueAsync<RecordingJob>();
        await host.RunDueJobsAsync();

        string childId = await host.Client.ContinueWithAsync<RecordingJob>(parentId, ContinueWhen.Finished);

        Assert.Equal(JobState.Enqueued, (await host.GetJobAsync(childId)).State);
        Assert.Equal(1, await host.RunDueJobsAsync());
    }

    [Fact]
    public async Task Continuation_OfAMissingParent_Throws()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());

        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.ContinueWithAsync<RecordingJob>("missing"));
        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.ContinueWithAsync<RecordingJob>(string.Empty));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Client.ContinueWithAsync<RecordingJob>("missing", (ContinueWhen)42));
    }

    [Fact]
    public async Task Continuation_UsesTheRequestedQueue()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());
        string parentId = await host.Client.EnqueueAsync<RecordingJob>();

        string childId = await host.Client.ContinueWithAsync<RecordingJob>(parentId, options: new EnqueueOptions { Queue = "reports" });

        Assert.Equal("reports", (await host.GetJobAsync(childId)).Queue);
    }

    private KairoTestHost CreateHost(Action<KairoBuilder> configure) =>
        KairoTestHost.Create(configure, services => services.AddSingleton(_probe));
}
