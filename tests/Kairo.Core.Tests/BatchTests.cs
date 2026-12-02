using Kairo.Storage;
using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Core.Tests;

/// <summary>Batches through <see cref="IJobClient.StartBatchAsync"/> and their continuations, run with the test host.</summary>
public class BatchTests
{
    private readonly JobProbe _probe = new JobProbe();

    [Fact]
    public async Task Batch_RunsEveryJob_ThenItsContinuation()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo
            .AddJob<RecordingJob>()
            .AddJob<GreetingJob, Greeting>());

        List<string> jobIds = new List<string>();
        string batchId = await host.Client.StartBatchAsync(batch =>
        {
            jobIds.Add(batch.Enqueue<RecordingJob>());
            jobIds.Add(batch.Enqueue<RecordingJob>());
        });
        await host.Client.ContinueBatchWithAsync<GreetingJob, Greeting>(batchId, new Greeting("all done"));

        Assert.Equal(3, await host.RunDueJobsAsync());

        Assert.Equal(new Greeting("all done"), Assert.Single(_probe.Payloads));
        Assert.Equal(jobIds.Order(StringComparer.Ordinal), _probe.Runs.Take(2).Select(run => run.JobId).Order(StringComparer.Ordinal));
        BatchRecord? stored = await host.Storage.GetBatchAsync(batchId, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(2, stored.SucceededCount);
        Assert.NotNull(stored.CompletedAt);
    }

    [Fact]
    public async Task JobContext_HasTheBatchId_AndTheContinuationHasTheParentBatchId()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());

        string batchId = await host.Client.StartBatchAsync(batch => batch.Enqueue<RecordingJob>());
        await host.Client.ContinueBatchWithAsync<RecordingJob>(batchId);
        await host.RunDueJobsAsync();

        Assert.Equal(batchId, _probe.Runs[0].BatchId);
        Assert.Null(_probe.Runs[0].ParentBatchId);
        Assert.Null(_probe.Runs[1].BatchId);
        Assert.Equal(batchId, _probe.Runs[1].ParentBatchId);
    }

    [Fact]
    public async Task Batch_WithAFailedJob_RunsTheDeadLetteredContinuation_AndCancelsTheSucceededOne()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo
            .AddJob<FailingJob>("failing", options => options.MaxAttempts = 1)
            .AddJob<RecordingJob>());

        string batchId = await host.Client.StartBatchAsync(batch =>
        {
            batch.Enqueue<FailingJob>();
            batch.Enqueue<RecordingJob>();
        });
        string onFailure = await host.Client.ContinueBatchWithAsync<RecordingJob>(batchId, ContinueWhen.DeadLettered);
        string onSuccess = await host.Client.ContinueBatchWithAsync<RecordingJob>(batchId, ContinueWhen.Succeeded);
        string always = await host.Client.ContinueBatchWithAsync<RecordingJob>(batchId, ContinueWhen.Finished);

        await host.RunDueJobsAsync();

        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(onFailure)).State);
        Assert.Equal(JobState.Cancelled, (await host.GetJobAsync(onSuccess)).State);
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(always)).State);
    }

    [Fact]
    public async Task Batch_WithAScheduledJob_FinishesWhenThatJobHasRun()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());

        string batchId = await host.Client.StartBatchAsync(batch =>
        {
            batch.Enqueue<RecordingJob>();
            batch.Schedule<RecordingJob>(TimeSpan.FromMinutes(5));
        });
        string continuation = await host.Client.ContinueBatchWithAsync<RecordingJob>(batchId);

        Assert.Equal(1, await host.RunDueJobsAsync());
        Assert.Equal(JobState.Awaiting, (await host.GetJobAsync(continuation)).State);

        Assert.Equal(2, await host.AdvanceAsync(TimeSpan.FromMinutes(5)));
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(continuation)).State);
    }

    [Fact]
    public async Task Continuation_OfACompletedBatch_RunsAtOnce()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());
        string batchId = await host.Client.StartBatchAsync(batch => batch.Enqueue<RecordingJob>());
        await host.RunDueJobsAsync();

        string continuation = await host.Client.ContinueBatchWithAsync<RecordingJob>(batchId);

        Assert.Equal(JobState.Enqueued, (await host.GetJobAsync(continuation)).State);
        Assert.Equal(1, await host.RunDueJobsAsync());
    }

    [Fact]
    public async Task Batch_UsesTheRequestedQueue()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());
        string jobId = "";

        await host.Client.StartBatchAsync(batch => jobId = batch.Enqueue<RecordingJob>(new EnqueueOptions { Queue = "reports" }));

        Assert.Equal("reports", (await host.GetJobAsync(jobId)).Queue);
    }

    [Fact]
    public async Task Batch_ThatBreaksTheRules_Throws_AndStoresNothing()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());

        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.StartBatchAsync(batch => { }));
        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.StartBatchAsync(batch => batch.Enqueue<RecordingJob>(new EnqueueOptions { IdempotencyKey = "key" })));
        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.StartBatchAsync(AddTooManyJobs));

        Assert.Empty(await host.Storage.ListBatchesAsync(new BatchQuery(), CancellationToken.None));
        Assert.Empty(await host.Storage.ListJobsAsync(new JobQuery(), CancellationToken.None));
    }

    [Fact]
    public async Task ContinuationOfABatch_ThatDoesNotExist_Throws()
    {
        await using KairoTestHost host = CreateHost(kairo => kairo.AddJob<RecordingJob>());

        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.ContinueBatchWithAsync<RecordingJob>("missing"));
        await Assert.ThrowsAsync<ArgumentException>(() => host.Client.ContinueBatchWithAsync<RecordingJob>(string.Empty));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.Client.ContinueBatchWithAsync<RecordingJob>("missing", (ContinueWhen)42));
    }

    private static void AddTooManyJobs(IBatchBuilder batch)
    {
        for (int i = 0; i <= BatchRules.MaxJobCount; i++)
        {
            batch.Enqueue<RecordingJob>();
        }
    }

    private KairoTestHost CreateHost(Action<KairoBuilder> configure) =>
        KairoTestHost.Create(configure, services => services.AddSingleton(_probe));
}
