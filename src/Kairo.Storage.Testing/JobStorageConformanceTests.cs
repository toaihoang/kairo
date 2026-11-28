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
