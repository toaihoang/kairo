# Jobs

## Job options
Each job type has its own options, given when it is registered:

```csharp
kairo.AddJob<SendEmailJob, Email>(configure: options =>
{
    options.Queue = "emails";
    options.MaxAttempts = 5;
    options.Backoff = Backoff.Exponential(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
    options.Timeout = TimeSpan.FromMinutes(2);
    options.RetryWhen = exception => exception is HttpRequestException;
});
```

| Option | Default | Meaning |
|---|---|---|
| `Queue` | `"default"` | The queue the job waits in. A server only runs the queues listed in `KairoOptions.Queues`. |
| `MaxAttempts` | `KairoOptions.DefaultMaxAttempts` (5) | Attempts before the job is dead-lettered, the first one included. |
| `Backoff` | exponential, 15 s to 1 h, with jitter | The wait before the next attempt. `Backoff.Fixed(...)` and `Backoff.None` also exist. |
| `Timeout` | none | An attempt that runs longer is cancelled and counts as failed. |
| `RetryWhen` | every exception | Exceptions for which this returns false are dead-lettered at once. |

## The life of a job
| State | Meaning |
|---|---|
| `Scheduled` | Waiting for its due time: a delayed job, or a retry. |
| `Enqueued` | Due, waiting for a worker. |
| `Processing` | A worker owns it through a lease. |
| `Awaiting` | A continuation waiting for its parent. |
| `Succeeded`, `DeadLettered`, `Cancelled` | Finished. These states never change, unless the job is requeued. |

A failed attempt goes back to `Scheduled` for a retry until the attempts run out, then to `DeadLettered`. Finished jobs are deleted after their [retention](multiple-servers.md#retention).

## Registering jobs with `[Job]`
With `Kairo.SourceGenerator`, mark job classes with `[Job]`; the generated `AddKairoJobs()` registers all of them and creates each job by calling its constructor directly, without reflection:

```csharp
[Job("send-email", Queue = "emails", MaxAttempts = 3, TimeoutSeconds = 30)]
public sealed class SendEmailJob : IJob<Email> { ... }

services.AddKairo(kairo => kairo.UsePostgreSqlStorage(connectionString).AddKairoJobs());
```

Use `AddJob<...>(configure: ...)` for options the attribute cannot express, such as `Backoff`, `RetryWhen` or a concurrency limit. The package also checks job classes when you build:

| Rule | Severity | Meaning |
|---|---|---|
| KAIRO001 | Error | The `[Job]` class is abstract, generic, private, or does not implement exactly one of `IJob` and `IJob<T>` |
| KAIRO002 | Error | Two jobs have the same name |
| KAIRO003 | Warning | Under Native AOT, a payload type has no `[JsonSerializable]` in any `JsonSerializerContext` |
| KAIRO004 | Error | The `[Job]` class does not have exactly one public constructor |
| KAIRO005 | Error | A constructor parameter cannot come from dependency injection |
| KAIRO006 | Error | A `[Job]` value is negative |

## Continuations
A continuation waits in `Awaiting` until its parent finishes, then runs or is cancelled:

```csharp
string orderJob = await jobs.EnqueueAsync<ProcessOrderJob, OrderId>(orderId);
string invoiceJob = await jobs.ContinueWithAsync<SendInvoiceJob, OrderId>(orderJob, orderId);               // after it succeeded
await jobs.ContinueWithAsync<RefundJob, OrderId>(orderJob, orderId, ContinueWhen.DeadLettered);               // after it failed for good
await jobs.ContinueWithAsync<ArchiveOrderJob, OrderId>(invoiceJob, orderId, ContinueWhen.Finished);           // either way
```

- A continuation whose condition is not met is `Cancelled`, and that cancellation counts for its own continuations in turn.
- A parent that fails and is retried keeps its continuations waiting: a retry is not the end.
- A continuation of a job that has already finished is enqueued or cancelled when it is created.
- Creating a continuation and finishing its parent are atomic with each other in every storage.

## Batches
A batch is a group of jobs created at once. It completes when its last job has finished, and its continuations run then:

```csharp
string importId = await jobs.StartBatchAsync(batch =>
{
    foreach (string file in files)
    {
        batch.Enqueue<ImportFileJob, string>(file);
    }
});

await jobs.ContinueBatchWithAsync<SendImportReportJob, string>(importId, importId);                     // every job succeeded
await jobs.ContinueBatchWithAsync<AlertImportFailedJob, string>(importId, importId, ContinueWhen.DeadLettered); // at least one did not
```

- The jobs of a batch are stored all or none, with the transactional enqueue of PostgreSQL, SQL Server and EF Core too.
- `Succeeded` runs when every job succeeded, `DeadLettered` when at least one was dead-lettered, and `Finished` always.
- The storage counts each finished job in the same atomic operation that finishes it, so a batch completes exactly once, even with its jobs on several servers.
- A failed job that is requeued before the batch has completed makes the batch wait for its new run; a completed batch does not change.
- A batch has 1 to 1,000 jobs, without idempotency keys. Jobs read `JobContext.BatchId`, and continuations `JobContext.ParentBatchId`.
- Completed batches are kept for `CompletedBatchRetention` (7 days). The dashboard shows every batch with its progress and its jobs.

## Managing jobs
```csharp
await jobs.RequeueAsync(jobId, reason: "Fixed the SMTP settings");   // a dead-lettered or cancelled job, from its first attempt
string runId = await jobs.TriggerRecurringJobAsync("nightly-report"); // an extra occurrence now
await jobs.PauseRecurringJobAsync("nightly-report");
await jobs.ResumeRecurringJobAsync("nightly-report");
```

The [dashboard](observability.md#dashboard) offers the same actions.
