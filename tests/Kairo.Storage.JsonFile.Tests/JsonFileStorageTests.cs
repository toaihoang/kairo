using System.Text;
using Kairo.Testing;

namespace Kairo.Storage.JsonFile.Tests;

/// <summary>
/// Durability: what survives a restart and a crash. A crash is the state on disk while a storage is still
/// open, so the tests copy the files of an open storage to another folder and open the copy.
/// </summary>
public sealed class JsonFileStorageTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan s_lease = TimeSpan.FromMinutes(1);

    private readonly TemporaryFolder _folder = new TemporaryFolder();
    private readonly List<TemporaryFolder> _copies = new List<TemporaryFolder>();

    [Fact]
    public async Task Restart_KeepsEveryKindOfRecord()
    {
        using (JsonFileJobStorage storage = Open())
        {
            await SeedEveryKindOfRecordAsync(storage);
        }

        using JsonFileJobStorage reopened = Open();
        await AssertEveryKindOfRecordAsync(reopened);
    }

    [Fact]
    public async Task Crash_KeepsEveryCommittedChange()
    {
        using JsonFileJobStorage storage = Open();
        await SeedEveryKindOfRecordAsync(storage);

        using JsonFileJobStorage afterCrash = OpenCopy(storage);

        await AssertEveryKindOfRecordAsync(afterCrash);
    }

    [Fact]
    public async Task Crash_InTheMiddleOfWritingALine_LosesOnlyThatLine()
    {
        using JsonFileJobStorage storage = Open();
        await storage.CreateAsync(NewJob("committed"), CancellationToken.None);
        TemporaryFolder copy = CopyFiles(storage);
        string journal = Path.Combine(copy.FullPath, "kairo.json.journal");
        await File.AppendAllTextAsync(journal, "{\"kind\":\"JobChanged\",\"job\":{\"id\":\"torn", Encoding.UTF8);

        using (JsonFileJobStorage afterCrash = new JsonFileJobStorage(new JsonFileStorageOptions { Path = Path.Combine(copy.FullPath, "kairo.json") }))
        {
            Assert.NotNull(await afterCrash.GetAsync("committed", CancellationToken.None));

            // The torn line is cut off, so new lines follow a whole one.
            await afterCrash.CreateAsync(NewJob("after"), CancellationToken.None);
        }

        using JsonFileJobStorage reopened = new JsonFileJobStorage(new JsonFileStorageOptions { Path = Path.Combine(copy.FullPath, "kairo.json") });
        Assert.NotNull(await reopened.GetAsync("after", CancellationToken.None));
    }

    [Fact]
    public async Task DamagedJournal_FailsToLoad_InsteadOfLosingChanges()
    {
        using JsonFileJobStorage storage = Open();
        await storage.CreateAsync(NewJob("first"), CancellationToken.None);
        await storage.CreateAsync(NewJob("second"), CancellationToken.None);
        TemporaryFolder copy = CopyFiles(storage);
        string journal = Path.Combine(copy.FullPath, "kairo.json.journal");
        List<string> lines = (await File.ReadAllLinesAsync(journal)).ToList();
        lines.Insert(2, "{ not json");
        await File.WriteAllTextAsync(journal, string.Join("\n", lines) + "\n");

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => new JsonFileJobStorage(new JsonFileStorageOptions { Path = Path.Combine(copy.FullPath, "kairo.json") }));
        Assert.Contains("Line 3", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compaction_StartsANewJournal_AndKeepsEveryRecord()
    {
        using (JsonFileJobStorage storage = Open(compactAfterEntries: 10))
        {
            for (int i = 0; i < 30; i++)
            {
                await storage.CreateAsync(NewJob("job-" + i), CancellationToken.None);
            }

            Assert.True(storage.Generation > 0);
            Assert.True(storage.JournalEntryCount < 10);
            Assert.True(File.Exists(_folder.File()));
        }

        using JsonFileJobStorage reopened = Open();
        Assert.Equal(30, (await reopened.ListJobsAsync(new JobQuery { Limit = 100 }, CancellationToken.None)).Count);
        Assert.Single(await reopened.GetHistoryAsync("job-0", CancellationToken.None));
    }

    [Fact]
    public async Task Crash_AfterANewSnapshot_ButBeforeTheNewJournal_IgnoresTheOldJournal()
    {
        using JsonFileJobStorage storage = Open();
        await storage.CreateAsync(NewJob("job"), CancellationToken.None);
        await storage.AcquireAsync(Request(), CancellationToken.None);
        string oldJournal = ReadSharedText(_folder.File() + ".journal");

        await storage.CompactAsync();

        // The crash state: the new snapshot, next to the journal it already contains.
        TemporaryFolder copy = CopyFiles(storage);
        await File.WriteAllTextAsync(Path.Combine(copy.FullPath, "kairo.json.journal"), oldJournal);

        using JsonFileJobStorage afterCrash = new JsonFileJobStorage(new JsonFileStorageOptions { Path = Path.Combine(copy.FullPath, "kairo.json") });
        Assert.Equal(JobState.Processing, (await afterCrash.GetAsync("job", CancellationToken.None))!.State);

        // Applied twice, the old journal would have doubled the history.
        Assert.Equal(2, (await afterCrash.GetHistoryAsync("job", CancellationToken.None)).Count);
    }

    [Fact]
    public void SecondStorage_OnTheSamePath_IsRefused_UntilTheFirstOneIsDisposed()
    {
        JsonFileJobStorage first = Open();

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => Open());
        Assert.Contains("already in use", error.Message, StringComparison.Ordinal);

        first.Dispose();
        using JsonFileJobStorage second = Open();
    }

    [Fact]
    public async Task ConcurrentWrites_AreAllDurable()
    {
        using JsonFileJobStorage storage = Open();

        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => storage.CreateAsync(NewJob("job-" + i), CancellationToken.None))));

        using JsonFileJobStorage afterCrash = OpenCopy(storage);
        Assert.Equal(100, (await afterCrash.ListJobsAsync(new JobQuery { Limit = 500 }, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Dispose_FoldsTheJournalIntoTheSnapshot()
    {
        using (JsonFileJobStorage storage = Open())
        {
            await storage.CreateAsync(NewJob("job"), CancellationToken.None);
            Assert.True(storage.JournalEntryCount > 0);
        }

        using JsonFileJobStorage reopened = Open();
        Assert.Equal(0, reopened.JournalEntryCount);
        Assert.NotNull(await reopened.GetAsync("job", CancellationToken.None));
    }

    [Fact]
    public async Task JobsRunThroughTheJsonFileStorage_AndTheirOutcomeSurvivesARestart()
    {
        string path = _folder.File();
        string jobId;
        await using (KairoTestHost host = KairoTestHost.Create(kairo => kairo
            .UseJsonFileStorage(path)
            .AddJob<NoopJob>()))
        {
            jobId = await host.Client.EnqueueAsync<NoopJob>();
            Assert.Equal(1, await host.RunDueJobsAsync());
        }

        using JsonFileJobStorage reopened = Open();
        Assert.Equal(JobState.Succeeded, (await reopened.GetAsync(jobId, CancellationToken.None))!.State);
    }

    [Fact]
    public void Options_AreChecked()
    {
        Assert.Throws<ArgumentException>(() => new JsonFileJobStorage(new JsonFileStorageOptions()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonFileJobStorage(new JsonFileStorageOptions { Path = _folder.File(), CompactAfterEntries = 0 }));
    }

    public void Dispose()
    {
        foreach (TemporaryFolder copy in _copies)
        {
            copy.Dispose();
        }

        _folder.Dispose();
    }

    private static async Task SeedEveryKindOfRecordAsync(JsonFileJobStorage storage)
    {
        await storage.CreateAsync(NewJob("waiting") with { Payload = "{\"to\":\"a@b.c\"}", IdempotencyKey = "key" }, CancellationToken.None);
        await storage.CreateAsync(NewJob("taken", queue: "taken"), CancellationToken.None);
        await storage.AcquireAsync(Request(queue: "taken"), CancellationToken.None);
        await storage.CreateAsync(NewJob("failed", queue: "failed"), CancellationToken.None);
        JobRecord continuation = NewJob("continuation") with { State = JobState.Awaiting, ParentJobId = "taken", ContinueWhen = ContinueWhen.Finished };
        await storage.CreateAsync(continuation, CancellationToken.None);
        await storage.AcquireAsync(Request(queue: "failed"), CancellationToken.None);
        JobError error = new JobError("System.TimeoutException", "slow", "at Mailer.Send()");
        await storage.TransitionAsync(new JobTransition { JobId = "failed", Owner = "worker", NewState = JobState.DeadLettered, Now = s_now, Error = error }, CancellationToken.None);

        RecurringJobRecord recurring = new RecurringJobRecord { Name = "nightly", JobName = "report", Cron = "0 2 * * *", NextRunAt = s_now.AddHours(2), UpdatedAt = s_now };
        await storage.SaveRecurringAsync(recurring, CancellationToken.None);
        await storage.TryAcquireLockAsync("leader:app", "server-a", s_now, s_now.AddMinutes(1), CancellationToken.None);
        ServerRecord server = new ServerRecord
        {
            Id = "server-a",
            Name = "web-1",
            ApplicationName = "app",
            Queues = new[] { "default", "emails" },
            WorkerCount = 10,
            StartedAt = s_now,
            HeartbeatAt = s_now,
        };
        await storage.HeartbeatAsync(server, CancellationToken.None);

        BatchRecord batch = new BatchRecord { Id = "batch", CreatedAt = s_now, JobCount = 2 };
        JobRecord[] batchJobs = new[] { NewJob("batch-a", queue: "batch-a") with { BatchId = "batch" }, NewJob("batch-b", queue: "batch-b") with { BatchId = "batch" } };
        await storage.CreateBatchAsync(batch, batchJobs, CancellationToken.None);
        JobRecord report = NewJob("batch-report") with { State = JobState.Awaiting, ParentBatchId = "batch" };
        await storage.CreateAsync(report, CancellationToken.None);
        await storage.AcquireAsync(Request(queue: "batch-a"), CancellationToken.None);
        await storage.TransitionAsync(new JobTransition { JobId = "batch-a", Owner = "worker", NewState = JobState.Succeeded, Now = s_now }, CancellationToken.None);

        UserRecord admin = new UserRecord { UserName = "Admin", NormalizedUserName = "ADMIN", PasswordHash = "hash", Role = UserRole.Admin, SecurityStamp = "stamp", CreatedAt = s_now };
        await storage.CreateUserAsync(admin, CancellationToken.None);
        await storage.CreateUserAsync(admin with { UserName = "gone", NormalizedUserName = "GONE" }, CancellationToken.None);
        await storage.DeleteUserAsync("GONE", CancellationToken.None);
    }

    private static async Task AssertEveryKindOfRecordAsync(JsonFileJobStorage storage)
    {
        JobRecord waiting = (await storage.GetAsync("waiting", CancellationToken.None))!;
        Assert.Equal("{\"to\":\"a@b.c\"}", waiting.Payload);
        Assert.Equal(NewJob("waiting") with { Payload = waiting.Payload, IdempotencyKey = "key" }, waiting);

        JobRecord taken = (await storage.GetAsync("taken", CancellationToken.None))!;
        Assert.Equal(JobState.Processing, taken.State);
        Assert.Equal("worker", taken.LeaseOwner);

        JobRecord failed = (await storage.GetAsync("failed", CancellationToken.None))!;
        Assert.Equal(JobState.DeadLettered, failed.State);
        Assert.Equal(new JobError("System.TimeoutException", "slow", "at Mailer.Send()"), failed.LastError);
        Assert.Equal(new[] { JobState.Enqueued, JobState.Processing, JobState.DeadLettered }, (await storage.GetHistoryAsync("failed", CancellationToken.None)).Select(entry => entry.State));

        Assert.Equal(JobState.Awaiting, (await storage.GetAsync("continuation", CancellationToken.None))!.State);
        Assert.Equal("0 2 * * *", (await storage.GetRecurringAsync("nightly", CancellationToken.None))!.Cron);
        Assert.Equal("server-a", await storage.GetLockOwnerAsync("leader:app", s_now, CancellationToken.None));
        ServerRecord server = Assert.Single(await storage.GetServersAsync(CancellationToken.None));
        Assert.Equal(new[] { "default", "emails" }, server.Queues);

        // The indexes are rebuilt: the idempotency key still holds, waiting jobs can be taken, and the
        // continuation is resolved when its parent finishes.
        Assert.Equal("waiting", await storage.CreateAsync(NewJob("duplicate") with { IdempotencyKey = "key" }, CancellationToken.None));
        Assert.Equal("waiting", Assert.Single(await storage.AcquireAsync(Request(), CancellationToken.None)).Id);
        await storage.TransitionAsync(new JobTransition { JobId = "taken", Owner = "worker", NewState = JobState.Succeeded, Now = s_now }, CancellationToken.None);
        Assert.Equal(JobState.Enqueued, (await storage.GetAsync("continuation", CancellationToken.None))!.State);

        // The batch keeps its count, and its continuation is resolved when the last job finishes.
        BatchRecord batch = (await storage.GetBatchAsync("batch", CancellationToken.None))!;
        Assert.Equal(1, batch.SucceededCount);
        Assert.Null(batch.CompletedAt);
        Assert.Equal(JobState.Awaiting, (await storage.GetAsync("batch-report", CancellationToken.None))!.State);
        await storage.AcquireAsync(Request(queue: "batch-b"), CancellationToken.None);
        await storage.TransitionAsync(new JobTransition { JobId = "batch-b", Owner = "worker", NewState = JobState.Succeeded, Now = s_now }, CancellationToken.None);
        Assert.Equal(s_now, (await storage.GetBatchAsync("batch", CancellationToken.None))!.CompletedAt);
        Assert.Equal(JobState.Enqueued, (await storage.GetAsync("batch-report", CancellationToken.None))!.State);

        UserRecord admin = Assert.Single(await storage.ListUsersAsync(CancellationToken.None));
        Assert.Equal("Admin", admin.UserName);
        Assert.Equal(UserRole.Admin, admin.Role);
    }

    private static JobRecord NewJob(string id, string queue = KairoOptions.DefaultQueue)
    {
        return new JobRecord
        {
            Id = id,
            Name = "test-job",
            Queue = queue,
            State = JobState.Enqueued,
            CreatedAt = s_now,
            DueAt = s_now,
            MaxAttempts = 3,
        };
    }

    private static AcquireRequest Request(string queue = KairoOptions.DefaultQueue)
    {
        return new AcquireRequest(new[] { queue }, 10, "worker", s_now, s_lease);
    }

    private JsonFileJobStorage Open(int compactAfterEntries = 10_000)
    {
        return new JsonFileJobStorage(new JsonFileStorageOptions { Path = _folder.File(), CompactAfterEntries = compactAfterEntries });
    }

    /// <summary>Reads a file that an open storage is writing.</summary>
    private static string ReadSharedText(string path)
    {
        using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Opens a copy of the files of a storage that is still open: what a crash would leave.</summary>
    private JsonFileJobStorage OpenCopy(JsonFileJobStorage storage)
    {
        TemporaryFolder copy = CopyFiles(storage);
        return new JsonFileJobStorage(new JsonFileStorageOptions { Path = Path.Combine(copy.FullPath, "kairo.json") });
    }

    private TemporaryFolder CopyFiles(JsonFileJobStorage storage)
    {
        TemporaryFolder copy = new TemporaryFolder();
        _copies.Add(copy);
        foreach (string file in new[] { storage.SnapshotPath, storage.SnapshotPath + ".journal" })
        {
            if (File.Exists(file))
            {
                using FileStream source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using FileStream target = File.Create(Path.Combine(copy.FullPath, Path.GetFileName(file)));
                source.CopyTo(target);
            }
        }

        return copy;
    }
}

/// <summary>A job that does nothing.</summary>
public sealed class NoopJob : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
