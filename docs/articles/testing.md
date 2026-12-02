# Testing

## Testing your jobs
`Kairo.Testing` runs jobs one by one on a fake clock, without a hosted server, so tests are fast and deterministic:

```csharp
await using KairoTestHost host = KairoTestHost.Create(
    kairo => kairo.AddJob<SendEmailJob, Email>(),
    services => services.AddSingleton<IMailer, FakeMailer>());

string jobId = await host.Client.ScheduleAsync<SendEmailJob, Email>(email, TimeSpan.FromMinutes(5));

Assert.Equal(0, await host.RunDueJobsAsync());                   // not due yet
Assert.Equal(1, await host.AdvanceAsync(TimeSpan.FromMinutes(5))); // runs here

JobRecord job = await host.GetJobAsync(jobId);
Assert.Equal(JobState.Succeeded, job.State);
```

- `RunDueJobsAsync` runs every due job, retries with no backoff included, and creates the jobs of due recurring occurrences.
- `AdvanceAsync` moves the fake clock (`host.Time`, a `FakeTimeProvider`) and then runs what became due.
- Jobs that inject `TimeProvider` see the same fake clock.
- The host uses in-memory storage unless you set another one in `configure`.

## Testing a storage provider
`Kairo.Storage.Testing` holds the conformance tests that every storage passes. Derive from them and return a new, empty storage:

```csharp
public class MyStorageConformanceTests : JobStorageConformanceTests
{
    protected override Task<IJobStorage> CreateStorageAsync() => Task.FromResult<IJobStorage>(new MyStorage());
}
```
