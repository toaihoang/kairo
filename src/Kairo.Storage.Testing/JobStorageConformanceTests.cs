using Xunit;

namespace Kairo.Storage.Testing;

/// <summary>
/// The behavior every <see cref="IJobStorage"/> must have. A storage provider's test project
/// derives from this class and implements <see cref="CreateStorageAsync"/>; xUnit then runs
/// every test below against that provider.
/// </summary>
/// <remarks>
/// Each test gets a new, empty storage. Times are whole seconds, so providers that store
/// less precision than .NET (PostgreSQL keeps microseconds) still compare equal.
/// </remarks>
public abstract class JobStorageConformanceTests
{
    protected static readonly DateTimeOffset Now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    protected static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    /// <summary>Returns a new, empty storage.</summary>
    protected abstract Task<IJobStorage> CreateStorageAsync();

    [Fact]
    public async Task Create_ThenGet_ReturnsEveryField()
    {
        IJobStorage storage = await CreateStorageAsync();
        JobRecord job = NewJob("job-1", Now.AddMinutes(5), state: JobState.Scheduled) with
        {
            Payload = "{\"name\":\"Kairo\"}",
            IdempotencyKey = "key-1",
            RecurringJobName = "nightly",
            TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            TraceState = "kairo=t61rcWkgMzE," + new string('x', 600),
        };

        string jobId = await storage.CreateAsync(job, CancellationToken.None);
        JobRecord? stored = await storage.GetAsync(jobId, CancellationToken.None);

        Assert.Equal("job-1", jobId);
        Assert.Equal(job, stored);
    }

    [Fact]
    public async Task Get_UnknownJob_ReturnsNull()
    {
        IJobStorage storage = await CreateStorageAsync();

        Assert.Null(await storage.GetAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task Create_WithAnExistingIdempotencyKey_ReturnsTheExistingId()
    {
        IJobStorage storage = await CreateStorageAsync();

        string first = await storage.CreateAsync(NewJob("first", Now) with { IdempotencyKey = "key" }, CancellationToken.None);
        string second = await storage.CreateAsync(NewJob("second", Now) with { IdempotencyKey = "key" }, CancellationToken.None);

        Assert.Equal("first", first);
        Assert.Equal("first", second);
        Assert.Null(await storage.GetAsync("second", CancellationToken.None));
    }

    [Fact]
    public async Task Create_InAStateOtherThanScheduledOrEnqueued_Throws()
    {
        IJobStorage storage = await CreateStorageAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(NewJob("job", Now, state: JobState.Processing), CancellationToken.None));
    }

    [Fact]
    public async Task Create_RecordsTheFirstHistoryEntry()
    {
        IJobStorage storage = await CreateStorageAsync();

        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);

        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync("job", CancellationToken.None);
        JobHistoryEntry entry = Assert.Single(history);
        Assert.Equal(JobState.Enqueued, entry.State);
        Assert.Equal(Now, entry.At);
    }

    [Fact]
    public async Task Acquire_TakesDueJobs_OldestFirst_UpToMaxCount()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("c", Now.AddSeconds(-1)), CancellationToken.None);
        await storage.CreateAsync(NewJob("a", Now.AddSeconds(-3)), CancellationToken.None);
        await storage.CreateAsync(NewJob("b", Now.AddSeconds(-2)), CancellationToken.None);

        IReadOnlyList<JobRecord> jobs = await storage.AcquireAsync(Request("worker", maxCount: 2), CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, jobs.Select(job => job.Id).OrderBy(id => id, StringComparer.Ordinal));
        foreach (JobRecord job in jobs)
        {
            Assert.Equal(JobState.Processing, job.State);
            Assert.Equal(1, job.Attempt);
            Assert.Equal("worker", job.LeaseOwner);
            Assert.Equal(Now + Lease, job.LeaseExpiresAt);
        }
    }

    [Fact]
    public async Task Acquire_SkipsFutureJobs_AndOtherQueues()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("future", Now.AddSeconds(1), state: JobState.Scheduled), CancellationToken.None);
        await storage.CreateAsync(NewJob("other-queue", Now, queue: "emails"), CancellationToken.None);

        Assert.Empty(await storage.AcquireAsync(Request("worker"), CancellationToken.None));
    }

    [Fact]
    public async Task Acquire_ScheduledJob_OnceItIsDue()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("later", Now.AddMinutes(1), state: JobState.Scheduled), CancellationToken.None);

        IReadOnlyList<JobRecord> jobs = await storage.AcquireAsync(Request("worker", now: Now.AddMinutes(1)), CancellationToken.None);

        Assert.Equal("later", Assert.Single(jobs).Id);
    }

    [Fact]
    public async Task Acquire_FromManyWorkersAtOnce_GivesEachJobToOneOwner()
    {
        const int JobCount = 300;
        const int WorkerCount = 8;
        IJobStorage storage = await CreateStorageAsync();
        for (int i = 0; i < JobCount; i++)
        {
            await storage.CreateAsync(NewJob("job-" + i, Now), CancellationToken.None);
        }

        List<Task<List<string>>> workers = new List<Task<List<string>>>();
        for (int worker = 0; worker < WorkerCount; worker++)
        {
            string owner = "worker-" + worker;
            workers.Add(Task.Run(() => AcquireUntilEmptyAsync(storage, owner)));
        }

        List<string>[] takenByEachWorker = await Task.WhenAll(workers);
        List<string> allTaken = takenByEachWorker.SelectMany(jobIds => jobIds).ToList();

        Assert.Equal(JobCount, allTaken.Count);
        Assert.Equal(JobCount, allTaken.Distinct().Count());
    }

    [Fact]
    public async Task ExpiredLease_IsRecoveredByAnotherOwner_AndTheOldOwnerLosesTheJob()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("crashed"), CancellationToken.None);

        DateTimeOffset later = Now + Lease + TimeSpan.FromSeconds(1);
        IReadOnlyList<JobRecord> recoveredJobs = await storage.AcquireAsync(Request("rescuer", now: later), CancellationToken.None);
        JobRecord recovered = Assert.Single(recoveredJobs);

        Assert.Equal("rescuer", recovered.LeaseOwner);
        Assert.Equal(2, recovered.Attempt);
        Assert.False(await storage.TransitionAsync(Succeeded("job", "crashed", later), CancellationToken.None));
        Assert.Empty(await storage.RenewLeasesAsync("crashed", new[] { "job" }, later + Lease, CancellationToken.None));
        Assert.True(await storage.TransitionAsync(Succeeded("job", "rescuer", later), CancellationToken.None));
    }

    [Fact]
    public async Task UnexpiredLease_IsNotTakenByAnotherOwner()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("worker"), CancellationToken.None);

        DateTimeOffset beforeExpiry = Now + Lease - TimeSpan.FromSeconds(1);
        Assert.Empty(await storage.AcquireAsync(Request("other", now: beforeExpiry), CancellationToken.None));
    }

    [Fact]
    public async Task RenewedLease_IsNotRecovered()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("worker"), CancellationToken.None);

        DateTimeOffset renewedUntil = Now + (Lease * 3);
        IReadOnlyCollection<string> renewed = await storage.RenewLeasesAsync("worker", new[] { "job", "missing" }, renewedUntil, CancellationToken.None);

        Assert.Equal(new[] { "job" }, renewed);
        DateTimeOffset afterTheOriginalLease = Now + (Lease * 2);
        Assert.Empty(await storage.AcquireAsync(Request("other", now: afterTheOriginalLease), CancellationToken.None));
    }

    [Fact]
    public async Task Succeeded_ClearsTheLease_AndSetsCompletedAt()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("worker"), CancellationToken.None);

        DateTimeOffset finishedAt = Now.AddSeconds(10);
        bool recorded = await storage.TransitionAsync(Succeeded("job", "worker", finishedAt), CancellationToken.None);

        Assert.True(recorded);
        JobRecord job = await GetRequiredAsync(storage, "job");
        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(finishedAt, job.CompletedAt);
        Assert.Null(job.LeaseOwner);
        Assert.Null(job.LeaseExpiresAt);

        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync("job", CancellationToken.None);
        Assert.Equal(new[] { JobState.Enqueued, JobState.Processing, JobState.Succeeded }, history.Select(entry => entry.State));
        Assert.Equal("worker", history[1].Owner);
    }

    [Fact]
    public async Task Retry_StoresTheError_AndTheJobBecomesDueLater()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("worker"), CancellationToken.None);

        JobError error = new JobError("System.InvalidOperationException", "boom", "stack trace");
        JobTransition retry = new JobTransition
        {
            JobId = "job",
            Owner = "worker",
            NewState = JobState.Scheduled,
            Now = Now,
            DueAt = Now.AddMinutes(1),
            Error = error,
            Reason = "Attempt 1 of 3 failed; retrying.",
        };
        await storage.TransitionAsync(retry, CancellationToken.None);

        JobRecord job = await GetRequiredAsync(storage, "job");
        Assert.Equal(JobState.Scheduled, job.State);
        Assert.Equal(Now.AddMinutes(1), job.DueAt);
        Assert.Equal(error, job.LastError);
        Assert.Null(job.CompletedAt);
        Assert.Empty(await storage.AcquireAsync(Request("worker", now: Now.AddSeconds(59)), CancellationToken.None));
        Assert.Equal(2, Assert.Single(await storage.AcquireAsync(Request("worker", now: Now.AddMinutes(1)), CancellationToken.None)).Attempt);

        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync("job", CancellationToken.None);
        Assert.Equal(error, history[2].Error);
        Assert.Equal("Attempt 1 of 3 failed; retrying.", history[2].Reason);
    }

    [Fact]
    public async Task TransitionWithoutAnError_KeepsThePreviousError()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("worker"), CancellationToken.None);
        JobError error = new JobError("System.TimeoutException", "slow", null);
        await storage.TransitionAsync(new JobTransition { JobId = "job", Owner = "worker", NewState = JobState.Scheduled, Now = Now, DueAt = Now, Error = error }, CancellationToken.None);
        await storage.AcquireAsync(Request("worker"), CancellationToken.None);

        await storage.TransitionAsync(Succeeded("job", "worker", Now), CancellationToken.None);

        Assert.Equal(error, (await GetRequiredAsync(storage, "job")).LastError);
    }

    [Fact]
    public async Task UndoAttempt_GivesTheJobBack_WithoutCountingTheAttempt()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("worker"), CancellationToken.None);

        JobTransition release = new JobTransition
        {
            JobId = "job",
            Owner = "worker",
            NewState = JobState.Enqueued,
            Now = Now,
            DueAt = Now,
            UndoAttempt = true,
        };
        Assert.True(await storage.TransitionAsync(release, CancellationToken.None));

        JobRecord job = await GetRequiredAsync(storage, "job");
        Assert.Equal(JobState.Enqueued, job.State);
        Assert.Equal(0, job.Attempt);
        Assert.Equal(1, Assert.Single(await storage.AcquireAsync(Request("worker"), CancellationToken.None)).Attempt);
    }

    [Fact]
    public async Task Transition_OfAJobThatIsNotProcessing_ReturnsFalse()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);

        Assert.False(await storage.TransitionAsync(Succeeded("job", "worker", Now), CancellationToken.None));
        Assert.False(await storage.TransitionAsync(Succeeded("missing", "worker", Now), CancellationToken.None));
    }

    [Fact]
    public async Task Transition_ToProcessing_Throws()
    {
        IJobStorage storage = await CreateStorageAsync();
        JobTransition invalid = new JobTransition { JobId = "job", Owner = "worker", NewState = JobState.Processing, Now = Now };

        await Assert.ThrowsAsync<ArgumentException>(() => storage.TransitionAsync(invalid, CancellationToken.None));
    }

    [Fact]
    public async Task RecurringJob_SaveThenGet_ReturnsEveryField_AndSaveReplaces()
    {
        IJobStorage storage = await CreateStorageAsync();
        RecurringJobRecord record = NewRecurringJob("nightly", Now) with
        {
            TimeZoneId = "Asia/Ho_Chi_Minh",
            Queue = "reports",
            Payload = "{}",
            Misfire = Misfire.Skip,
            PreventOverlap = true,
            IsPaused = true,
            LastJobId = "job-9",
        };

        await storage.SaveRecurringAsync(record, CancellationToken.None);
        Assert.Equal(record, await storage.GetRecurringAsync("nightly", CancellationToken.None));

        RecurringJobRecord changed = record with { Cron = "0 3 * * *", IsPaused = false, NextRunAt = null };
        await storage.SaveRecurringAsync(changed, CancellationToken.None);
        Assert.Equal(changed, await storage.GetRecurringAsync("nightly", CancellationToken.None));

        IReadOnlyList<RecurringJobRecord> all = await storage.GetRecurringJobsAsync(CancellationToken.None);
        Assert.Equal(changed, Assert.Single(all));
        Assert.Null(await storage.GetRecurringAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task TryAdvanceRecurring_CreatesTheJobs_AndFailsForASecondSchedulerWithTheSameValue()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.SaveRecurringAsync(NewRecurringJob("tick", Now), CancellationToken.None);

        List<JobRecord> firstJobs = new List<JobRecord> { NewJob("occurrence", Now) with { IdempotencyKey = "recurring:tick:1" } };
        RecurringAdvance firstAdvance = new RecurringAdvance("tick", Now, Now.AddMinutes(1), firstJobs, Now);

        List<JobRecord> secondJobs = new List<JobRecord> { NewJob("duplicate", Now) with { IdempotencyKey = "recurring:tick:2" } };
        RecurringAdvance secondAdvance = new RecurringAdvance("tick", Now, Now.AddMinutes(1), secondJobs, Now);

        Assert.True(await storage.TryAdvanceRecurringAsync(firstAdvance, CancellationToken.None));
        Assert.False(await storage.TryAdvanceRecurringAsync(secondAdvance, CancellationToken.None));
        Assert.Null(await storage.GetAsync("duplicate", CancellationToken.None));
        Assert.NotNull(await storage.GetAsync("occurrence", CancellationToken.None));

        RecurringJobRecord saved = await GetRequiredRecurringAsync(storage, "tick");
        Assert.Equal(Now.AddMinutes(1), saved.NextRunAt);
        Assert.Equal("occurrence", saved.LastJobId);
        Assert.Equal(Now, saved.UpdatedAt);
    }

    [Fact]
    public async Task TryAdvanceRecurring_WithAnExistingOccurrenceKey_DoesNotCreateItAgain()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.SaveRecurringAsync(NewRecurringJob("tick", Now), CancellationToken.None);
        await storage.CreateAsync(NewJob("existing", Now) with { IdempotencyKey = "recurring:tick:1" }, CancellationToken.None);

        List<JobRecord> jobs = new List<JobRecord> { NewJob("again", Now) with { IdempotencyKey = "recurring:tick:1" } };
        bool advanced = await storage.TryAdvanceRecurringAsync(new RecurringAdvance("tick", Now, Now.AddMinutes(1), jobs, Now), CancellationToken.None);

        Assert.True(advanced);
        Assert.Null(await storage.GetAsync("again", CancellationToken.None));
        Assert.Equal("existing", (await GetRequiredRecurringAsync(storage, "tick")).LastJobId);
    }

    [Fact]
    public async Task TryAdvanceRecurring_ToNoNextRun_AndWithoutJobs()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.SaveRecurringAsync(NewRecurringJob("once", Now) with { LastJobId = "previous" }, CancellationToken.None);

        bool advanced = await storage.TryAdvanceRecurringAsync(new RecurringAdvance("once", Now, null, new List<JobRecord>(), Now), CancellationToken.None);

        Assert.True(advanced);
        RecurringJobRecord saved = await GetRequiredRecurringAsync(storage, "once");
        Assert.Null(saved.NextRunAt);
        Assert.Equal("previous", saved.LastJobId);
        Assert.False(await storage.TryAdvanceRecurringAsync(new RecurringAdvance("missing", Now, Now, new List<JobRecord>(), Now), CancellationToken.None));
    }

    [Fact]
    public async Task Lock_IsHeldByOneOwner_UntilItExpires_AndItsOwnerCanExtendIt()
    {
        IJobStorage storage = await CreateStorageAsync();

        Assert.True(await storage.TryAcquireLockAsync("leader", "a", Now, Now.AddMinutes(1), CancellationToken.None));
        Assert.False(await storage.TryAcquireLockAsync("leader", "b", Now.AddSeconds(30), Now.AddSeconds(90), CancellationToken.None));

        // The owner extends it to 90 seconds.
        Assert.True(await storage.TryAcquireLockAsync("leader", "a", Now.AddSeconds(30), Now.AddSeconds(90), CancellationToken.None));
        Assert.False(await storage.TryAcquireLockAsync("leader", "b", Now.AddSeconds(61), Now.AddSeconds(121), CancellationToken.None));

        // Expired at 90 seconds: another owner takes it, and the previous owner has lost it.
        Assert.True(await storage.TryAcquireLockAsync("leader", "b", Now.AddSeconds(90), Now.AddSeconds(150), CancellationToken.None));
        Assert.False(await storage.TryAcquireLockAsync("leader", "a", Now.AddSeconds(91), Now.AddSeconds(151), CancellationToken.None));
    }

    [Fact]
    public async Task Lock_WithAnotherName_IsIndependent()
    {
        IJobStorage storage = await CreateStorageAsync();

        Assert.True(await storage.TryAcquireLockAsync("leader:app-1", "a", Now, Now.AddMinutes(1), CancellationToken.None));
        Assert.True(await storage.TryAcquireLockAsync("leader:app-2", "b", Now, Now.AddMinutes(1), CancellationToken.None));
    }

    [Fact]
    public async Task ReleasedLock_CanBeTakenAtOnce_ButOnlyItsOwnerCanReleaseIt()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.TryAcquireLockAsync("leader", "a", Now, Now.AddMinutes(1), CancellationToken.None);

        await storage.ReleaseLockAsync("leader", "b", CancellationToken.None);
        Assert.False(await storage.TryAcquireLockAsync("leader", "b", Now, Now.AddMinutes(1), CancellationToken.None));

        await storage.ReleaseLockAsync("leader", "a", CancellationToken.None);
        Assert.True(await storage.TryAcquireLockAsync("leader", "b", Now, Now.AddMinutes(1), CancellationToken.None));

        await storage.ReleaseLockAsync("missing", "a", CancellationToken.None);
    }

    [Fact]
    public async Task Lock_FromManyOwnersAtOnce_GoesToExactlyOne()
    {
        IJobStorage storage = await CreateStorageAsync();

        // An expired lock, so every owner races to take it over, not only to insert it.
        await storage.TryAcquireLockAsync("leader", "old", Now.AddMinutes(-2), Now.AddMinutes(-1), CancellationToken.None);

        List<Task<bool>> attempts = new List<Task<bool>>();
        for (int i = 0; i < 20; i++)
        {
            string owner = "owner-" + i;
            attempts.Add(Task.Run(() => storage.TryAcquireLockAsync("leader", owner, Now, Now.AddMinutes(1), CancellationToken.None)));
        }

        bool[] results = await Task.WhenAll(attempts);

        Assert.Single(results, acquired => acquired);
    }

    [Fact]
    public async Task Heartbeat_ThenGetServers_ReturnsEveryField_AndHeartbeatReplaces()
    {
        IJobStorage storage = await CreateStorageAsync();
        ServerRecord server = NewServer("server-b", heartbeatAt: Now) with
        {
            Name = "web-1",
            ApplicationName = "shop",
            Queues = new[] { "default", "emails" },
            WorkerCount = 15,
        };

        await storage.HeartbeatAsync(server, CancellationToken.None);
        await storage.HeartbeatAsync(NewServer("server-a", heartbeatAt: Now), CancellationToken.None);
        await storage.HeartbeatAsync(server with { HeartbeatAt = Now.AddSeconds(15), Queues = new[] { "default" } }, CancellationToken.None);

        IReadOnlyList<ServerRecord> servers = await storage.GetServersAsync(CancellationToken.None);

        Assert.Equal(new[] { "server-a", "server-b" }, servers.Select(stored => stored.Id));
        ServerRecord stored = servers[1];
        Assert.Equal("web-1", stored.Name);
        Assert.Equal("shop", stored.ApplicationName);
        Assert.Equal(new[] { "default" }, stored.Queues);
        Assert.Equal(15, stored.WorkerCount);
        Assert.Equal(Now.AddMinutes(-10), stored.StartedAt);
        Assert.Equal(Now.AddSeconds(15), stored.HeartbeatAt);
    }

    [Fact]
    public async Task RemoveServer_RemovesOnlyThatServer()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.HeartbeatAsync(NewServer("server-a", heartbeatAt: Now), CancellationToken.None);
        await storage.HeartbeatAsync(NewServer("server-b", heartbeatAt: Now), CancellationToken.None);

        await storage.RemoveServerAsync("server-a", CancellationToken.None);
        await storage.RemoveServerAsync("missing", CancellationToken.None);

        IReadOnlyList<ServerRecord> servers = await storage.GetServersAsync(CancellationToken.None);
        Assert.Equal("server-b", Assert.Single(servers).Id);
    }

    [Fact]
    public async Task RemoveDeadServers_RemovesStaleServers_AndReleasesTheirJobsAtOnce()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.HeartbeatAsync(NewServer("dead", heartbeatAt: Now), CancellationToken.None);
        await storage.HeartbeatAsync(NewServer("alive", heartbeatAt: Now.AddSeconds(50)), CancellationToken.None);
        await storage.CreateAsync(NewJob("dead-job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("dead", maxCount: 1), CancellationToken.None);
        await storage.CreateAsync(NewJob("alive-job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("alive", maxCount: 1), CancellationToken.None);

        // Both leases still run until Now + 1 minute.
        DateTimeOffset cleanupTime = Now.AddSeconds(55);
        Assert.Empty(await storage.AcquireAsync(Request("rescuer", now: cleanupTime), CancellationToken.None));

        DeadServerCleanup cleanup = await storage.RemoveDeadServersAsync(Now.AddSeconds(10), cleanupTime, CancellationToken.None);

        Assert.Equal(new[] { "dead" }, cleanup.ServerIds);
        Assert.Equal(1, cleanup.ReleasedJobCount);
        Assert.Equal("alive", Assert.Single(await storage.GetServersAsync(CancellationToken.None)).Id);

        JobRecord rescued = Assert.Single(await storage.AcquireAsync(Request("rescuer", now: cleanupTime), CancellationToken.None));
        Assert.Equal("dead-job", rescued.Id);
        Assert.Equal(2, rescued.Attempt);
        Assert.False(await storage.TransitionAsync(Succeeded("dead-job", "dead", cleanupTime), CancellationToken.None));
        Assert.Equal(new[] { "alive-job" }, await storage.RenewLeasesAsync("alive", new[] { "alive-job" }, cleanupTime + Lease, CancellationToken.None));
    }

    [Fact]
    public async Task RemoveDeadServers_WithoutDeadServers_ChangesNothing()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.HeartbeatAsync(NewServer("alive", heartbeatAt: Now), CancellationToken.None);

        DeadServerCleanup cleanup = await storage.RemoveDeadServersAsync(Now, Now, CancellationToken.None);

        Assert.Empty(cleanup.ServerIds);
        Assert.Equal(0, cleanup.ReleasedJobCount);
        Assert.Single(await storage.GetServersAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RemoveDeadServers_DoesNotCountLeasesThatAlreadyExpired()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.HeartbeatAsync(NewServer("dead", heartbeatAt: Now), CancellationToken.None);
        await storage.CreateAsync(NewJob("job", Now), CancellationToken.None);
        await storage.AcquireAsync(Request("dead"), CancellationToken.None);

        DateTimeOffset afterTheLease = Now + Lease + TimeSpan.FromSeconds(1);
        DeadServerCleanup cleanup = await storage.RemoveDeadServersAsync(afterTheLease, afterTheLease, CancellationToken.None);

        Assert.Equal(new[] { "dead" }, cleanup.ServerIds);
        Assert.Equal(0, cleanup.ReleasedJobCount);
        Assert.Single(await storage.AcquireAsync(Request("rescuer", now: afterTheLease), CancellationToken.None));
    }

    [Fact]
    public async Task Continuation_WaitsForItsParent_AndIsEnqueuedWhenTheParentSucceeds()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("parent"), CancellationToken.None);
        await storage.AcquireAsync(Request("worker", queue: "parent"), CancellationToken.None);

        await storage.CreateAsync(NewContinuation("child", "parent", ContinueWhen.Succeeded), CancellationToken.None);

        JobRecord waiting = await GetRequiredAsync(storage, "child");
        Assert.Equal(JobState.Awaiting, waiting.State);
        Assert.Equal("parent", waiting.ParentJobId);
        Assert.Equal(ContinueWhen.Succeeded, waiting.ContinueWhen);
        Assert.Empty(await storage.AcquireAsync(Request("worker", now: Now.AddHours(1), queue: "child"), CancellationToken.None));

        DateTimeOffset finishedAt = Now.AddSeconds(10);
        await storage.TransitionAsync(Succeeded("parent", "worker", finishedAt), CancellationToken.None);

        JobRecord released = await GetRequiredAsync(storage, "child");
        Assert.Equal(JobState.Enqueued, released.State);
        Assert.Equal(finishedAt, released.DueAt);
        Assert.Equal("child", Assert.Single(await storage.AcquireAsync(Request("worker", now: finishedAt, queue: "child"), CancellationToken.None)).Id);

        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync("child", CancellationToken.None);
        Assert.Equal(new[] { JobState.Awaiting, JobState.Enqueued, JobState.Processing }, history.Select(entry => entry.State));
        Assert.Equal(ContinuationRules.ReleasedReason("parent", JobState.Succeeded), history[1].Reason);
        Assert.Equal(finishedAt, history[1].At);
    }

    [Theory]
    [InlineData(ContinueWhen.Succeeded, JobState.Succeeded, JobState.Enqueued)]
    [InlineData(ContinueWhen.Succeeded, JobState.DeadLettered, JobState.Cancelled)]
    [InlineData(ContinueWhen.Succeeded, JobState.Cancelled, JobState.Cancelled)]
    [InlineData(ContinueWhen.DeadLettered, JobState.DeadLettered, JobState.Enqueued)]
    [InlineData(ContinueWhen.DeadLettered, JobState.Succeeded, JobState.Cancelled)]
    [InlineData(ContinueWhen.Finished, JobState.Succeeded, JobState.Enqueued)]
    [InlineData(ContinueWhen.Finished, JobState.DeadLettered, JobState.Enqueued)]
    [InlineData(ContinueWhen.Finished, JobState.Cancelled, JobState.Enqueued)]
    public async Task Continuation_FollowsItsCondition_WhenTheParentFinishes(ContinueWhen continueWhen, JobState parentOutcome, JobState expected)
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("parent"), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("child", "parent", continueWhen), CancellationToken.None);

        DateTimeOffset finishedAt = Now.AddSeconds(10);
        await FinishAsync(storage, "parent", parentOutcome, finishedAt);

        JobRecord child = await GetRequiredAsync(storage, "child");
        Assert.Equal(expected, child.State);
        if (expected == JobState.Cancelled)
        {
            Assert.Equal(finishedAt, child.CompletedAt);
            IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync("child", CancellationToken.None);
            Assert.Equal(ContinuationRules.CancelledReason("parent", parentOutcome), history[history.Count - 1].Reason);
        }
        else
        {
            Assert.Null(child.CompletedAt);
        }
    }

    [Fact]
    public async Task Continuation_IsNotReleased_WhenTheParentIsOnlyRetried()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("parent"), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("child", "parent", ContinueWhen.Finished), CancellationToken.None);
        await storage.AcquireAsync(Request("worker", queue: "parent"), CancellationToken.None);

        JobTransition retry = new JobTransition { JobId = "parent", Owner = "worker", NewState = JobState.Scheduled, Now = Now, DueAt = Now.AddMinutes(1) };
        await storage.TransitionAsync(retry, CancellationToken.None);

        Assert.Equal(JobState.Awaiting, (await GetRequiredAsync(storage, "child")).State);
    }

    [Fact]
    public async Task CancelledContinuation_ResolvesItsOwnContinuations_AsACancelledParent()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("a"), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("b", "a", ContinueWhen.Succeeded), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("c", "b", ContinueWhen.Succeeded), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("d", "b", ContinueWhen.Finished), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("e", "b", ContinueWhen.DeadLettered), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("f", "c", ContinueWhen.Finished), CancellationToken.None);

        await FinishAsync(storage, "a", JobState.DeadLettered, Now);

        Assert.Equal(JobState.Cancelled, (await GetRequiredAsync(storage, "b")).State);
        Assert.Equal(JobState.Cancelled, (await GetRequiredAsync(storage, "c")).State);
        Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "d")).State);
        Assert.Equal(JobState.Cancelled, (await GetRequiredAsync(storage, "e")).State);
        Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "f")).State);

        IReadOnlyList<JobHistoryEntry> historyOfD = await storage.GetHistoryAsync("d", CancellationToken.None);
        Assert.Equal(ContinuationRules.ReleasedReason("b", JobState.Cancelled), historyOfD[historyOfD.Count - 1].Reason);
    }

    [Fact]
    public async Task ContinuationOfAContinuation_WaitsUntilItsOwnParentRan()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("a"), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("b", "a", ContinueWhen.Succeeded), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("c", "b", ContinueWhen.Succeeded), CancellationToken.None);

        await FinishAsync(storage, "a", JobState.Succeeded, Now);
        Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "b")).State);
        Assert.Equal(JobState.Awaiting, (await GetRequiredAsync(storage, "c")).State);

        await FinishAsync(storage, "b", JobState.Succeeded, Now.AddSeconds(5));
        Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "c")).State);
    }

    [Fact]
    public async Task Continuation_OfAFinishedParent_IsResolvedWhenItIsCreated()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("parent"), CancellationToken.None);
        await FinishAsync(storage, "parent", JobState.Succeeded, Now);

        DateTimeOffset createdAt = Now.AddMinutes(1);
        await storage.CreateAsync(NewContinuation("runs", "parent", ContinueWhen.Succeeded) with { CreatedAt = createdAt, DueAt = createdAt }, CancellationToken.None);
        await storage.CreateAsync(NewContinuation("skipped", "parent", ContinueWhen.DeadLettered) with { CreatedAt = createdAt, DueAt = createdAt }, CancellationToken.None);

        JobRecord runs = await GetRequiredAsync(storage, "runs");
        Assert.Equal(JobState.Enqueued, runs.State);
        Assert.Equal("runs", Assert.Single(await storage.AcquireAsync(Request("worker", now: createdAt, queue: "runs"), CancellationToken.None)).Id);

        JobRecord skipped = await GetRequiredAsync(storage, "skipped");
        Assert.Equal(JobState.Cancelled, skipped.State);
        Assert.Equal(createdAt, skipped.CompletedAt);

        JobHistoryEntry created = Assert.Single(await storage.GetHistoryAsync("skipped", CancellationToken.None));
        Assert.Equal(JobState.Cancelled, created.State);
        Assert.Equal(ContinuationRules.CancelledReason("parent", JobState.Succeeded), created.Reason);
    }

    [Fact]
    public async Task Continuation_OfAMissingParent_Throws_AndStoresNothing()
    {
        IJobStorage storage = await CreateStorageAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(NewContinuation("child", "missing", ContinueWhen.Succeeded), CancellationToken.None));

        Assert.Null(await storage.GetAsync("child", CancellationToken.None));
    }

    [Fact]
    public async Task Create_AwaitingWithoutAParent_OrAParentWithoutAwaiting_Throws()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("parent"), CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(NewJob("orphan", Now, state: JobState.Awaiting), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(NewJob("enqueued", Now) with { ParentJobId = "parent" }, CancellationToken.None));
    }

    [Fact]
    public async Task Continuation_WithAnExistingIdempotencyKey_ReturnsTheExistingId()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("parent"), CancellationToken.None);

        string first = await storage.CreateAsync(NewContinuation("first", "parent", ContinueWhen.Succeeded) with { IdempotencyKey = "key" }, CancellationToken.None);
        string second = await storage.CreateAsync(NewContinuation("second", "parent", ContinueWhen.Succeeded) with { IdempotencyKey = "key" }, CancellationToken.None);

        Assert.Equal("first", first);
        Assert.Equal("first", second);
        Assert.Null(await storage.GetAsync("second", CancellationToken.None));
    }

    [Fact]
    public async Task Continuations_CreatedWhileTheirParentFinishes_AreNeverLeftAwaiting()
    {
        IJobStorage storage = await CreateStorageAsync();

        for (int round = 0; round < 10; round++)
        {
            string parentId = "parent-" + round;
            await storage.CreateAsync(OwnQueueJob(parentId), CancellationToken.None);
            await storage.AcquireAsync(Request("worker", queue: parentId), CancellationToken.None);

            List<Task> work = new List<Task>();
            for (int i = 0; i < 10; i++)
            {
                JobRecord continuation = NewContinuation(parentId + "-child-" + i, parentId, ContinueWhen.Succeeded);
                work.Add(Task.Run(() => storage.CreateAsync(continuation, CancellationToken.None)));
            }

            work.Add(Task.Run(() => storage.TransitionAsync(Succeeded(parentId, "worker", Now), CancellationToken.None)));
            await Task.WhenAll(work);

            for (int i = 0; i < 10; i++)
            {
                JobRecord child = await GetRequiredAsync(storage, parentId + "-child-" + i);
                Assert.Equal(JobState.Enqueued, child.State);
            }
        }
    }

    [Fact]
    public async Task GetLockOwner_ReturnsTheOwnerUntilTheLockExpires()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.TryAcquireLockAsync("leader", "a", Now, Now.AddMinutes(1), CancellationToken.None);

        Assert.Equal("a", await storage.GetLockOwnerAsync("leader", Now.AddSeconds(59), CancellationToken.None));
        Assert.Null(await storage.GetLockOwnerAsync("leader", Now.AddMinutes(1), CancellationToken.None));
        Assert.Null(await storage.GetLockOwnerAsync("missing", Now, CancellationToken.None));
    }

    [Fact]
    public async Task CountJobs_CountsEveryQueueAndState()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("a-1", Now, queue: "a"), CancellationToken.None);
        await storage.CreateAsync(NewJob("a-2", Now, queue: "a"), CancellationToken.None);
        await storage.CreateAsync(NewJob("a-3", Now.AddHours(1), state: JobState.Scheduled, queue: "a"), CancellationToken.None);
        await storage.CreateAsync(NewJob("b-1", Now, queue: "b"), CancellationToken.None);
        await storage.AcquireAsync(Request("worker", queue: "b"), CancellationToken.None);

        IReadOnlyList<JobCount> counts = await storage.CountJobsAsync(CancellationToken.None);

        JobCount[] expected = new[]
        {
            new JobCount("a", JobState.Scheduled, 1),
            new JobCount("a", JobState.Enqueued, 2),
            new JobCount("b", JobState.Processing, 1),
        };
        Assert.Equal(expected, counts);
        Assert.Empty(await (await CreateStorageAsync()).CountJobsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ListJobs_ReturnsTheNewestFirst_OnePageAtATime()
    {
        IJobStorage storage = await CreateStorageAsync();
        for (int i = 0; i < 5; i++)
        {
            await storage.CreateAsync(NewJob("job-" + i, Now) with { CreatedAt = Now.AddMinutes(i) }, CancellationToken.None);
        }

        // Same creation time: the larger id comes first.
        await storage.CreateAsync(NewJob("job-4b", Now) with { CreatedAt = Now.AddMinutes(4) }, CancellationToken.None);

        IReadOnlyList<JobRecord> first = await storage.ListJobsAsync(new JobQuery { Limit = 3 }, CancellationToken.None);
        IReadOnlyList<JobRecord> second = await storage.ListJobsAsync(new JobQuery { Offset = 3, Limit = 3 }, CancellationToken.None);
        IReadOnlyList<JobRecord> beyond = await storage.ListJobsAsync(new JobQuery { Offset = 6, Limit = 3 }, CancellationToken.None);

        Assert.Equal(new[] { "job-4b", "job-4", "job-3" }, first.Select(job => job.Id));
        Assert.Equal(new[] { "job-2", "job-1", "job-0" }, second.Select(job => job.Id));
        Assert.Empty(beyond);
    }

    [Fact]
    public async Task ListJobs_FiltersByStateQueueAndParent()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(NewJob("enqueued-a", Now, queue: "a"), CancellationToken.None);
        await storage.CreateAsync(NewJob("scheduled-a", Now.AddHours(1), state: JobState.Scheduled, queue: "a"), CancellationToken.None);
        await storage.CreateAsync(NewJob("enqueued-b", Now, queue: "b"), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("child", "enqueued-b", ContinueWhen.Succeeded), CancellationToken.None);

        IReadOnlyList<JobRecord> enqueued = await storage.ListJobsAsync(new JobQuery { State = JobState.Enqueued }, CancellationToken.None);
        IReadOnlyList<JobRecord> queueA = await storage.ListJobsAsync(new JobQuery { Queue = "a" }, CancellationToken.None);
        IReadOnlyList<JobRecord> enqueuedInA = await storage.ListJobsAsync(new JobQuery { State = JobState.Enqueued, Queue = "a" }, CancellationToken.None);
        IReadOnlyList<JobRecord> children = await storage.ListJobsAsync(new JobQuery { ParentJobId = "enqueued-b" }, CancellationToken.None);

        Assert.Equal(new[] { "enqueued-a", "enqueued-b" }, enqueued.Select(job => job.Id).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "enqueued-a", "scheduled-a" }, queueA.Select(job => job.Id).Order(StringComparer.Ordinal));
        Assert.Equal("enqueued-a", Assert.Single(enqueuedInA).Id);
        Assert.Equal("child", Assert.Single(children).Id);
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(0, 0)]
    [InlineData(0, JobQuery.MaxLimit + 1)]
    public async Task ListJobs_WithAnOutOfRangePage_Throws(int offset, int limit)
    {
        IJobStorage storage = await CreateStorageAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.ListJobsAsync(new JobQuery { Offset = offset, Limit = limit }, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteFinishedJobs_DeletesTheOldestJobsOfTheStateBeforeTheCutoff_UpToTheMaximum()
    {
        IJobStorage storage = await CreateStorageAsync();
        foreach (string id in new[] { "succeeded-1", "succeeded-2", "succeeded-3", "succeeded-late", "dead" })
        {
            await storage.CreateAsync(OwnQueueJob(id), CancellationToken.None);
        }

        await FinishAsync(storage, "succeeded-2", JobState.Succeeded, Now.AddMinutes(2));
        await FinishAsync(storage, "succeeded-1", JobState.Succeeded, Now.AddMinutes(1));
        await FinishAsync(storage, "succeeded-3", JobState.Succeeded, Now.AddMinutes(3));
        await FinishAsync(storage, "succeeded-late", JobState.Succeeded, Now.AddMinutes(10));
        await FinishAsync(storage, "dead", JobState.DeadLettered, Now.AddMinutes(1));
        await storage.CreateAsync(NewJob("waiting", Now), CancellationToken.None);

        int deleted = await storage.DeleteFinishedJobsAsync(JobState.Succeeded, Now.AddMinutes(5), maxCount: 2, CancellationToken.None);

        Assert.Equal(2, deleted);
        Assert.Null(await storage.GetAsync("succeeded-1", CancellationToken.None));
        Assert.Null(await storage.GetAsync("succeeded-2", CancellationToken.None));
        Assert.Empty(await storage.GetHistoryAsync("succeeded-1", CancellationToken.None));
        Assert.NotNull(await storage.GetAsync("succeeded-3", CancellationToken.None));
        Assert.NotNull(await storage.GetAsync("succeeded-late", CancellationToken.None));
        Assert.NotNull(await storage.GetAsync("dead", CancellationToken.None));
        Assert.NotNull(await storage.GetAsync("waiting", CancellationToken.None));

        // The cutoff is exclusive, and nothing is left before it after the next call.
        Assert.Equal(1, await storage.DeleteFinishedJobsAsync(JobState.Succeeded, Now.AddMinutes(5), maxCount: 10, CancellationToken.None));
        Assert.Equal(0, await storage.DeleteFinishedJobsAsync(JobState.Succeeded, Now.AddMinutes(10), maxCount: 10, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteFinishedJobs_FreesTheIdempotencyKey()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("first") with { IdempotencyKey = "key" }, CancellationToken.None);
        await FinishAsync(storage, "first", JobState.Succeeded, Now);

        await storage.DeleteFinishedJobsAsync(JobState.Succeeded, Now.AddMinutes(1), maxCount: 10, CancellationToken.None);
        string second = await storage.CreateAsync(NewJob("second", Now) with { IdempotencyKey = "key" }, CancellationToken.None);

        Assert.Equal("second", second);
    }

    [Fact]
    public async Task DeleteFinishedJobs_OfAStateThatIsNotFinished_OrWithoutAMaximum_Throws()
    {
        IJobStorage storage = await CreateStorageAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => storage.DeleteFinishedJobsAsync(JobState.Enqueued, Now, maxCount: 10, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.DeleteFinishedJobsAsync(JobState.Awaiting, Now, maxCount: 10, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.DeleteFinishedJobsAsync(JobState.Succeeded, Now, maxCount: 0, CancellationToken.None));
    }

    [Theory]
    [InlineData(JobState.DeadLettered)]
    [InlineData(JobState.Cancelled)]
    public async Task Requeue_RunsAFailedOrCancelledJobAgain_FromItsFirstAttempt(JobState finishedState)
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("job") with { IdempotencyKey = "key" }, CancellationToken.None);
        await storage.AcquireAsync(Request("worker", queue: "job"), CancellationToken.None);
        JobError error = new JobError("System.TimeoutException", "slow", null);
        await storage.TransitionAsync(new JobTransition { JobId = "job", Owner = "worker", NewState = finishedState, Now = Now, Error = error }, CancellationToken.None);

        DateTimeOffset requeuedAt = Now.AddHours(1);
        Assert.True(await storage.RequeueAsync("job", requeuedAt, "Requeued by Alice.", CancellationToken.None));

        JobRecord job = await GetRequiredAsync(storage, "job");
        Assert.Equal(JobState.Enqueued, job.State);
        Assert.Equal(requeuedAt, job.DueAt);
        Assert.Equal(0, job.Attempt);
        Assert.Null(job.CompletedAt);
        Assert.Equal(error, job.LastError);
        Assert.Equal("key", job.IdempotencyKey);

        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync("job", CancellationToken.None);
        JobHistoryEntry last = history[history.Count - 1];
        Assert.Equal(JobState.Enqueued, last.State);
        Assert.Equal("Requeued by Alice.", last.Reason);
        Assert.Equal(requeuedAt, last.At);

        JobRecord taken = Assert.Single(await storage.AcquireAsync(Request("worker", now: requeuedAt, queue: "job"), CancellationToken.None));
        Assert.Equal(1, taken.Attempt);
    }

    [Fact]
    public async Task Requeue_OfAJobInAnotherState_OrMissing_ChangesNothing()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("succeeded"), CancellationToken.None);
        await FinishAsync(storage, "succeeded", JobState.Succeeded, Now);
        await storage.CreateAsync(NewJob("waiting", Now), CancellationToken.None);

        Assert.False(await storage.RequeueAsync("succeeded", Now, "again", CancellationToken.None));
        Assert.False(await storage.RequeueAsync("waiting", Now, "again", CancellationToken.None));
        Assert.False(await storage.RequeueAsync("missing", Now, "again", CancellationToken.None));
        Assert.Equal(JobState.Succeeded, (await GetRequiredAsync(storage, "succeeded")).State);
        Assert.Equal(3, (await storage.GetHistoryAsync("succeeded", CancellationToken.None)).Count);
    }

    [Fact]
    public async Task SetRecurringPaused_ChangesOnlyThePauseAndTheUpdateTime()
    {
        IJobStorage storage = await CreateStorageAsync();
        RecurringJobRecord record = NewRecurringJob("nightly", Now.AddHours(2)) with { LastJobId = "job-1" };
        await storage.SaveRecurringAsync(record, CancellationToken.None);

        Assert.True(await storage.SetRecurringPausedAsync("nightly", isPaused: true, Now.AddMinutes(1), CancellationToken.None));
        Assert.Equal(record with { IsPaused = true, UpdatedAt = Now.AddMinutes(1) }, await GetRequiredRecurringAsync(storage, "nightly"));

        Assert.True(await storage.SetRecurringPausedAsync("nightly", isPaused: false, Now.AddMinutes(2), CancellationToken.None));
        Assert.False((await GetRequiredRecurringAsync(storage, "nightly")).IsPaused);

        Assert.False(await storage.SetRecurringPausedAsync("missing", isPaused: true, Now, CancellationToken.None));
    }

    [Fact]
    public async Task CreateBatch_StoresTheBatchAndEveryJob()
    {
        IJobStorage storage = await CreateStorageAsync();
        BatchRecord batch = NewBatch("batch", jobCount: 2);
        JobRecord first = BatchJob("first", "batch");
        JobRecord later = NewJob("later", Now.AddMinutes(5), state: JobState.Scheduled, queue: "later") with { BatchId = "batch" };

        await storage.CreateBatchAsync(batch, new[] { first, later }, CancellationToken.None);

        Assert.Equal(batch, await storage.GetBatchAsync("batch", CancellationToken.None));
        Assert.Equal(first, await storage.GetAsync("first", CancellationToken.None));
        Assert.Equal(later, await storage.GetAsync("later", CancellationToken.None));
        Assert.Equal(JobState.Scheduled, Assert.Single(await storage.GetHistoryAsync("later", CancellationToken.None)).State);
        Assert.Equal("first", Assert.Single(await storage.AcquireAsync(Request("worker", queue: "first"), CancellationToken.None)).Id);

        IReadOnlyList<JobRecord> members = await storage.ListJobsAsync(new JobQuery { BatchId = "batch" }, CancellationToken.None);
        Assert.Equal(new[] { "first", "later" }, members.Select(job => job.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task GetBatch_UnknownBatch_ReturnsNull()
    {
        IJobStorage storage = await CreateStorageAsync();

        Assert.Null(await storage.GetBatchAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task CreateBatch_ThatBreaksTheRules_Throws_AndStoresNothing()
    {
        IJobStorage storage = await CreateStorageAsync();
        BatchRecord batch = NewBatch("batch", jobCount: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateBatchAsync(batch, Array.Empty<JobRecord>(), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateBatchAsync(batch, new[] { BatchJob("a", "batch"), BatchJob("b", "batch") }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateBatchAsync(batch, new[] { BatchJob("a", "other") }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateBatchAsync(batch, new[] { BatchJob("a", "batch") with { IdempotencyKey = "key" } }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateBatchAsync(batch, new[] { BatchJob("a", "batch") with { State = JobState.Awaiting, ParentJobId = "x" } }, CancellationToken.None));

        Assert.Null(await storage.GetBatchAsync("batch", CancellationToken.None));
        Assert.Null(await storage.GetAsync("a", CancellationToken.None));
    }

    [Fact]
    public async Task CreateBatch_WithAJobIdThatExists_Throws_AndStoresNothing()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("taken"), CancellationToken.None);

        BatchRecord batch = NewBatch("batch", jobCount: 2);
        await Assert.ThrowsAnyAsync<Exception>(() => storage.CreateBatchAsync(batch, new[] { BatchJob("new", "batch"), BatchJob("taken", "batch") }, CancellationToken.None));

        Assert.Null(await storage.GetBatchAsync("batch", CancellationToken.None));
        Assert.Null(await storage.GetAsync("new", CancellationToken.None));
        Assert.Null((await GetRequiredAsync(storage, "taken")).BatchId);
    }

    [Fact]
    public async Task Create_OfAJobWithABatchId_Throws()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 1), new[] { BatchJob("a", "batch") }, CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(BatchJob("b", "batch"), CancellationToken.None));
    }

    [Fact]
    public async Task BatchJobs_AreCounted_AndTheLastOneCompletesTheBatch()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 3), new[] { BatchJob("a", "batch"), BatchJob("b", "batch"), BatchJob("c", "batch") }, CancellationToken.None);

        await FinishAsync(storage, "a", JobState.Succeeded, Now.AddSeconds(1));
        await FinishAsync(storage, "b", JobState.DeadLettered, Now.AddSeconds(2));
        BatchRecord running = await GetRequiredBatchAsync(storage, "batch");
        Assert.Equal(1, running.SucceededCount);
        Assert.Equal(1, running.FailedCount);
        Assert.Null(running.CompletedAt);

        await FinishAsync(storage, "c", JobState.Succeeded, Now.AddSeconds(3));
        BatchRecord completed = await GetRequiredBatchAsync(storage, "batch");
        Assert.Equal(2, completed.SucceededCount);
        Assert.Equal(1, completed.FailedCount);
        Assert.Equal(Now.AddSeconds(3), completed.CompletedAt);
    }

    [Fact]
    public async Task BatchJob_ThatIsOnlyRetried_IsNotCounted()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 1), new[] { BatchJob("a", "batch") }, CancellationToken.None);
        await storage.AcquireAsync(Request("worker", queue: "a"), CancellationToken.None);

        JobTransition retry = new JobTransition { JobId = "a", Owner = "worker", NewState = JobState.Scheduled, Now = Now, DueAt = Now.AddMinutes(1) };
        await storage.TransitionAsync(retry, CancellationToken.None);

        Assert.Equal(NewBatch("batch", jobCount: 1), await storage.GetBatchAsync("batch", CancellationToken.None));
    }

    [Theory]
    [InlineData(ContinueWhen.Succeeded, JobState.Succeeded, JobState.Enqueued)]
    [InlineData(ContinueWhen.Succeeded, JobState.DeadLettered, JobState.Cancelled)]
    [InlineData(ContinueWhen.DeadLettered, JobState.DeadLettered, JobState.Enqueued)]
    [InlineData(ContinueWhen.DeadLettered, JobState.Succeeded, JobState.Cancelled)]
    [InlineData(ContinueWhen.Finished, JobState.Succeeded, JobState.Enqueued)]
    [InlineData(ContinueWhen.Finished, JobState.DeadLettered, JobState.Enqueued)]
    public async Task BatchContinuation_WaitsForTheWholeBatch_AndFollowsItsCondition(ContinueWhen continueWhen, JobState lastJobOutcome, JobState expected)
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 2), new[] { BatchJob("a", "batch"), BatchJob("b", "batch") }, CancellationToken.None);
        await storage.CreateAsync(NewBatchContinuation("child", "batch", continueWhen), CancellationToken.None);

        await FinishAsync(storage, "a", JobState.Succeeded, Now.AddSeconds(1));
        JobRecord waiting = await GetRequiredAsync(storage, "child");
        Assert.Equal(JobState.Awaiting, waiting.State);
        Assert.Equal("batch", waiting.ParentBatchId);

        DateTimeOffset finishedAt = Now.AddSeconds(2);
        await FinishAsync(storage, "b", lastJobOutcome, finishedAt);

        JobRecord child = await GetRequiredAsync(storage, "child");
        Assert.Equal(expected, child.State);
        if (expected == JobState.Enqueued)
        {
            Assert.Equal(finishedAt, child.DueAt);
            Assert.Null(child.CompletedAt);
            Assert.Equal("child", Assert.Single(await storage.AcquireAsync(Request("worker", now: finishedAt, queue: "child"), CancellationToken.None)).Id);
        }
        else
        {
            Assert.Equal(finishedAt, child.CompletedAt);
        }

        BatchRecord batch = await GetRequiredBatchAsync(storage, "batch");
        string expectedReason = BatchRules.ResolveContinuation(waiting, batch, finishedAt).Reason;
        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync("child", CancellationToken.None);
        Assert.Equal(expected, history[1].State);
        Assert.Equal(expectedReason, history[1].Reason);
        Assert.Equal(finishedAt, history[1].At);
    }

    [Fact]
    public async Task BatchContinuation_OfACompletedBatch_IsResolvedWhenItIsCreated()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 1), new[] { BatchJob("a", "batch") }, CancellationToken.None);
        await FinishAsync(storage, "a", JobState.Succeeded, Now);

        DateTimeOffset createdAt = Now.AddMinutes(1);
        await storage.CreateAsync(NewBatchContinuation("runs", "batch", ContinueWhen.Succeeded) with { CreatedAt = createdAt, DueAt = createdAt }, CancellationToken.None);
        await storage.CreateAsync(NewBatchContinuation("skipped", "batch", ContinueWhen.DeadLettered) with { CreatedAt = createdAt, DueAt = createdAt }, CancellationToken.None);

        Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "runs")).State);
        Assert.Equal("runs", Assert.Single(await storage.AcquireAsync(Request("worker", now: createdAt, queue: "runs"), CancellationToken.None)).Id);

        JobRecord skipped = await GetRequiredAsync(storage, "skipped");
        Assert.Equal(JobState.Cancelled, skipped.State);
        Assert.Equal(createdAt, skipped.CompletedAt);
        JobHistoryEntry created = Assert.Single(await storage.GetHistoryAsync("skipped", CancellationToken.None));
        Assert.Equal("Cancelled: batch batch succeeded.", created.Reason);
    }

    [Fact]
    public async Task BatchContinuation_OfAMissingBatch_Throws_AndStoresNothing()
    {
        IJobStorage storage = await CreateStorageAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(NewBatchContinuation("child", "missing", ContinueWhen.Succeeded), CancellationToken.None));

        Assert.Null(await storage.GetAsync("child", CancellationToken.None));
    }

    [Fact]
    public async Task Create_AwaitingWithBothAParentJobAndAParentBatch_Throws()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateAsync(OwnQueueJob("parent"), CancellationToken.None);
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 1), new[] { BatchJob("a", "batch") }, CancellationToken.None);

        JobRecord both = NewContinuation("child", "parent", ContinueWhen.Succeeded) with { ParentBatchId = "batch" };
        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(both, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.CreateAsync(NewJob("enqueued", Now) with { ParentBatchId = "batch" }, CancellationToken.None));
    }

    [Fact]
    public async Task CancelledBatchContinuation_ResolvesItsOwnContinuations()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 1), new[] { BatchJob("a", "batch") }, CancellationToken.None);
        await storage.CreateAsync(NewBatchContinuation("report", "batch", ContinueWhen.Succeeded), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("after-report", "report", ContinueWhen.Succeeded), CancellationToken.None);
        await storage.CreateAsync(NewContinuation("cleanup", "report", ContinueWhen.Finished), CancellationToken.None);

        await FinishAsync(storage, "a", JobState.DeadLettered, Now);

        Assert.Equal(JobState.Cancelled, (await GetRequiredAsync(storage, "report")).State);
        Assert.Equal(JobState.Cancelled, (await GetRequiredAsync(storage, "after-report")).State);
        Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "cleanup")).State);
    }

    [Fact]
    public async Task Requeue_OfAFailedBatchJob_UncountsIt_SoTheBatchWaitsForItsNewRun()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 2), new[] { BatchJob("a", "batch"), BatchJob("b", "batch") }, CancellationToken.None);
        await storage.CreateAsync(NewBatchContinuation("report", "batch", ContinueWhen.Succeeded), CancellationToken.None);
        await FinishAsync(storage, "a", JobState.DeadLettered, Now);

        Assert.True(await storage.RequeueAsync("a", Now.AddMinutes(1), "again", CancellationToken.None));
        Assert.Equal(0, (await GetRequiredBatchAsync(storage, "batch")).FailedCount);

        await FinishAsync(storage, "b", JobState.Succeeded, Now.AddMinutes(2));
        Assert.Null((await GetRequiredBatchAsync(storage, "batch")).CompletedAt);
        Assert.Equal(JobState.Awaiting, (await GetRequiredAsync(storage, "report")).State);

        await FinishAsync(storage, "a", JobState.Succeeded, Now.AddMinutes(3));
        BatchRecord completed = await GetRequiredBatchAsync(storage, "batch");
        Assert.Equal(2, completed.SucceededCount);
        Assert.Equal(0, completed.FailedCount);
        Assert.Equal(Now.AddMinutes(3), completed.CompletedAt);
        Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "report")).State);
    }

    [Fact]
    public async Task Requeue_AfterTheBatchCompleted_DoesNotChangeTheBatch()
    {
        IJobStorage storage = await CreateStorageAsync();
        await storage.CreateBatchAsync(NewBatch("batch", jobCount: 1), new[] { BatchJob("a", "batch") }, CancellationToken.None);
        await FinishAsync(storage, "a", JobState.DeadLettered, Now);
        BatchRecord completed = await GetRequiredBatchAsync(storage, "batch");

        Assert.True(await storage.RequeueAsync("a", Now.AddMinutes(1), "again", CancellationToken.None));
        await FinishAsync(storage, "a", JobState.Succeeded, Now.AddMinutes(2));

        Assert.Equal(completed, await storage.GetBatchAsync("batch", CancellationToken.None));
    }

    [Fact]
    public async Task BatchJobs_FinishingAtOnce_AreEachCountedOnce_AndContinuationsAreNeverLeftAwaiting()
    {
        IJobStorage storage = await CreateStorageAsync();
        const int JobCount = 20;
        List<JobRecord> jobs = new List<JobRecord>();
        for (int i = 0; i < JobCount; i++)
        {
            jobs.Add(NewJob("job-" + i, Now, queue: "batch-jobs") with { BatchId = "batch" });
        }

        await storage.CreateBatchAsync(NewBatch("batch", JobCount), jobs, CancellationToken.None);
        Assert.Equal(JobCount, (await storage.AcquireAsync(Request("worker", maxCount: JobCount, queue: "batch-jobs"), CancellationToken.None)).Count);

        List<Task> work = new List<Task>();
        foreach (JobRecord job in jobs)
        {
            string jobId = job.Id;
            work.Add(Task.Run(() => storage.TransitionAsync(Succeeded(jobId, "worker", Now.AddSeconds(1)), CancellationToken.None)));
        }

        for (int i = 0; i < 10; i++)
        {
            JobRecord continuation = NewBatchContinuation("child-" + i, "batch", ContinueWhen.Succeeded);
            work.Add(Task.Run(() => storage.CreateAsync(continuation, CancellationToken.None)));
        }

        await Task.WhenAll(work);

        BatchRecord batch = await GetRequiredBatchAsync(storage, "batch");
        Assert.Equal(JobCount, batch.SucceededCount);
        Assert.Equal(0, batch.FailedCount);
        Assert.NotNull(batch.CompletedAt);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(JobState.Enqueued, (await GetRequiredAsync(storage, "child-" + i)).State);
        }
    }

    [Fact]
    public async Task ListBatches_ReturnsTheNewestFirst_OnePageAtATime()
    {
        IJobStorage storage = await CreateStorageAsync();
        for (int i = 0; i < 5; i++)
        {
            string batchId = "batch-" + i;
            BatchRecord batch = NewBatch(batchId, jobCount: 1) with { CreatedAt = Now.AddMinutes(i) };
            await storage.CreateBatchAsync(batch, new[] { BatchJob("job-" + i, batchId) }, CancellationToken.None);
        }

        IReadOnlyList<BatchRecord> firstPage = await storage.ListBatchesAsync(new BatchQuery { Limit = 2 }, CancellationToken.None);
        IReadOnlyList<BatchRecord> lastPage = await storage.ListBatchesAsync(new BatchQuery { Offset = 4, Limit = 2 }, CancellationToken.None);

        Assert.Equal(new[] { "batch-4", "batch-3" }, firstPage.Select(batch => batch.Id));
        Assert.Equal(new[] { "batch-0" }, lastPage.Select(batch => batch.Id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.ListBatchesAsync(new BatchQuery { Limit = 0 }, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteFinishedBatches_DeletesTheOldestCompletedBatchesBeforeTheCutoff_AndKeepsTheirJobs()
    {
        IJobStorage storage = await CreateStorageAsync();
        for (int i = 0; i < 3; i++)
        {
            string batchId = "done-" + i;
            await storage.CreateBatchAsync(NewBatch(batchId, jobCount: 1), new[] { BatchJob("job-" + i, batchId) }, CancellationToken.None);
            await FinishAsync(storage, "job-" + i, JobState.Succeeded, Now.AddMinutes(i));
        }

        await storage.CreateBatchAsync(NewBatch("running", jobCount: 1), new[] { BatchJob("running-job", "running") }, CancellationToken.None);

        int deleted = await storage.DeleteFinishedBatchesAsync(Now.AddMinutes(10), maxCount: 2, CancellationToken.None);

        Assert.Equal(2, deleted);
        Assert.Null(await storage.GetBatchAsync("done-0", CancellationToken.None));
        Assert.Null(await storage.GetBatchAsync("done-1", CancellationToken.None));
        Assert.NotNull(await storage.GetBatchAsync("done-2", CancellationToken.None));
        Assert.NotNull(await storage.GetBatchAsync("running", CancellationToken.None));
        Assert.Equal(JobState.Succeeded, (await GetRequiredAsync(storage, "job-0")).State);
        Assert.Equal(0, await storage.DeleteFinishedBatchesAsync(Now.AddMinutes(2), maxCount: 10, CancellationToken.None));
    }

    /// <summary>A new batch, created at <see cref="Now"/>, with nothing finished yet.</summary>
    protected static BatchRecord NewBatch(string id, int jobCount)
    {
        return new BatchRecord { Id = id, CreatedAt = Now, JobCount = jobCount };
    }

    /// <summary>A job of a batch, in a queue of its own named after it.</summary>
    protected static JobRecord BatchJob(string id, string batchId)
    {
        return OwnQueueJob(id) with { BatchId = batchId };
    }

    /// <summary>A continuation of a batch, in a queue of its own named after it.</summary>
    protected static JobRecord NewBatchContinuation(string id, string batchId, ContinueWhen continueWhen)
    {
        return NewJob(id, Now, state: JobState.Awaiting, queue: id) with
        {
            ParentBatchId = batchId,
            ContinueWhen = continueWhen,
        };
    }

    protected static async Task<BatchRecord> GetRequiredBatchAsync(IJobStorage storage, string batchId)
    {
        BatchRecord? batch = await storage.GetBatchAsync(batchId, CancellationToken.None);
        Assert.NotNull(batch);
        return batch;
    }

    [Fact]
    public async Task CreateUser_ThenGet_ReturnsEveryField_AndListOrdersByName()
    {
        IUserStorage users = await CreateUserStorageAsync();
        UserRecord bob = NewUser("Bob") with { Role = UserRole.Admin, FailedSignInCount = 2, LockedUntil = Now.AddMinutes(5), LastSignInAt = Now.AddMinutes(-1) };
        UserRecord alice = NewUser("alice") with { IsDisabled = true };

        Assert.True(await users.CreateUserAsync(bob, CancellationToken.None));
        Assert.True(await users.CreateUserAsync(alice, CancellationToken.None));

        Assert.Equal(bob, await users.GetUserAsync("BOB", CancellationToken.None));
        Assert.Null(await users.GetUserAsync("CAROL", CancellationToken.None));
        Assert.Equal(new[] { alice, bob }, await users.ListUsersAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CreateUser_WithANameThatExists_ReturnsFalse_AndKeepsTheFirst()
    {
        IUserStorage users = await CreateUserStorageAsync();
        UserRecord first = NewUser("admin");

        Assert.True(await users.CreateUserAsync(first, CancellationToken.None));
        Assert.False(await users.CreateUserAsync(NewUser("ADMIN") with { PasswordHash = "other" }, CancellationToken.None));

        Assert.Equal(first, await users.GetUserAsync("ADMIN", CancellationToken.None));
    }

    [Fact]
    public async Task CreateUser_FromManyCallersAtOnce_CreatesItOnce()
    {
        IUserStorage users = await CreateUserStorageAsync();
        List<Task<bool>> attempts = new List<Task<bool>>();
        for (int i = 0; i < 10; i++)
        {
            UserRecord user = NewUser("admin") with { PasswordHash = "hash-" + i };
            attempts.Add(Task.Run(() => users.CreateUserAsync(user, CancellationToken.None)));
        }

        bool[] results = await Task.WhenAll(attempts);

        Assert.Single(results, created => created);
        Assert.Single(await users.ListUsersAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SaveUser_ReplacesTheAccount_AndReturnsFalseForAMissingOne()
    {
        IUserStorage users = await CreateUserStorageAsync();
        await users.CreateUserAsync(NewUser("admin"), CancellationToken.None);
        UserRecord changed = NewUser("admin") with { PasswordHash = "new-hash", SecurityStamp = "stamp-2", Role = UserRole.Admin, LastSignInAt = Now.AddHours(1) };

        Assert.True(await users.SaveUserAsync(changed, CancellationToken.None));
        Assert.False(await users.SaveUserAsync(NewUser("missing"), CancellationToken.None));

        Assert.Equal(changed, await users.GetUserAsync("ADMIN", CancellationToken.None));
        Assert.Null(await users.GetUserAsync("MISSING", CancellationToken.None));
    }

    [Fact]
    public async Task DeleteUser_RemovesTheAccount_AndReturnsFalseForAMissingOne()
    {
        IUserStorage users = await CreateUserStorageAsync();
        await users.CreateUserAsync(NewUser("admin"), CancellationToken.None);
        await users.CreateUserAsync(NewUser("viewer"), CancellationToken.None);

        Assert.True(await users.DeleteUserAsync("ADMIN", CancellationToken.None));
        Assert.False(await users.DeleteUserAsync("ADMIN", CancellationToken.None));

        Assert.Null(await users.GetUserAsync("ADMIN", CancellationToken.None));
        Assert.Equal("viewer", Assert.Single(await users.ListUsersAsync(CancellationToken.None)).UserName);
    }

    /// <summary>A new, empty storage as an <see cref="IUserStorage"/>: every storage must keep dashboard accounts.</summary>
    protected async Task<IUserStorage> CreateUserStorageAsync()
    {
        IJobStorage storage = await CreateStorageAsync();
        return Assert.IsAssignableFrom<IUserStorage>(storage);
    }

    protected static UserRecord NewUser(string userName)
    {
        return new UserRecord
        {
            UserName = userName,
            NormalizedUserName = UserRecord.Normalize(userName),
            PasswordHash = "pbkdf2-sha512$210000$c2FsdA==$aGFzaA==",
            Role = UserRole.Viewer,
            SecurityStamp = "stamp-1",
            CreatedAt = Now,
        };
    }

    /// <summary>A job in a queue of its own, named after it, so <see cref="FinishAsync"/> takes exactly this job.</summary>
    protected static JobRecord OwnQueueJob(string id)
    {
        return NewJob(id, Now, queue: id);
    }

    /// <summary>A continuation in a queue of its own, named after it.</summary>
    protected static JobRecord NewContinuation(string id, string parentJobId, ContinueWhen continueWhen)
    {
        return NewJob(id, Now, state: JobState.Awaiting, queue: id) with
        {
            ParentJobId = parentJobId,
            ContinueWhen = continueWhen,
        };
    }

    /// <summary>Takes a due job from its own queue and finishes it in <paramref name="state"/>.</summary>
    protected static async Task FinishAsync(IJobStorage storage, string jobId, JobState state, DateTimeOffset at)
    {
        JobRecord taken = Assert.Single(await storage.AcquireAsync(Request("finisher", now: at, queue: jobId), CancellationToken.None));
        Assert.Equal(jobId, taken.Id);

        JobTransition finish = new JobTransition { JobId = jobId, Owner = "finisher", NewState = state, Now = at };
        Assert.True(await storage.TransitionAsync(finish, CancellationToken.None));
    }

    protected static ServerRecord NewServer(string id, DateTimeOffset heartbeatAt)
    {
        return new ServerRecord
        {
            Id = id,
            Name = id,
            ApplicationName = "app",
            Queues = new[] { KairoOptions.DefaultQueue },
            WorkerCount = 10,
            StartedAt = Now.AddMinutes(-10),
            HeartbeatAt = heartbeatAt,
        };
    }

    protected static AcquireRequest Request(string owner, int maxCount = 10, DateTimeOffset? now = null, string queue = KairoOptions.DefaultQueue)
    {
        DateTimeOffset requestTime = Now;
        if (now.HasValue)
        {
            requestTime = now.Value;
        }

        return new AcquireRequest(new[] { queue }, maxCount, owner, requestTime, Lease);
    }

    protected static JobRecord NewJob(string id, DateTimeOffset dueAt, JobState state = JobState.Enqueued, string queue = KairoOptions.DefaultQueue)
    {
        return new JobRecord
        {
            Id = id,
            Name = "test-job",
            Queue = queue,
            State = state,
            CreatedAt = Now,
            DueAt = dueAt,
            MaxAttempts = 3,
        };
    }

    protected static RecurringJobRecord NewRecurringJob(string name, DateTimeOffset nextRunAt)
    {
        return new RecurringJobRecord
        {
            Name = name,
            JobName = "test-job",
            Cron = "* * * * *",
            NextRunAt = nextRunAt,
            UpdatedAt = Now,
        };
    }

    protected static JobTransition Succeeded(string jobId, string owner, DateTimeOffset now)
    {
        return new JobTransition { JobId = jobId, Owner = owner, NewState = JobState.Succeeded, Now = now };
    }

    protected static async Task<JobRecord> GetRequiredAsync(IJobStorage storage, string jobId)
    {
        JobRecord? job = await storage.GetAsync(jobId, CancellationToken.None);
        Assert.NotNull(job);
        return job;
    }

    private static async Task<RecurringJobRecord> GetRequiredRecurringAsync(IJobStorage storage, string name)
    {
        RecurringJobRecord? record = await storage.GetRecurringAsync(name, CancellationToken.None);
        Assert.NotNull(record);
        return record;
    }

    private static async Task<List<string>> AcquireUntilEmptyAsync(IJobStorage storage, string owner)
    {
        List<string> taken = new List<string>();
        while (true)
        {
            IReadOnlyList<JobRecord> jobs = await storage.AcquireAsync(Request(owner, maxCount: 7), CancellationToken.None);
            if (jobs.Count == 0)
            {
                return taken;
            }

            foreach (JobRecord job in jobs)
            {
                taken.Add(job.Id);
            }
        }
    }
}
