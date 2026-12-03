# Kairo

Kairo is a background job scheduler for .NET 10. Its name comes from the Greek *kairos*, "the right moment".

**Documentation:** <https://toaihoang.github.io/kairo/>, with a guide, a page on [how it works](docs/articles/how-it-works.md) and the API reference. Build it locally with `dotnet tool restore` and `dotnet docfx docs/docfx.json --serve`.

> Status: **preview**, preparing the first release, 0.1.0. Done: the core engine with in-memory storage (phase 1), the source generator with Native AOT support (phase 2), PostgreSQL storage (phase 3), multi-server coordination (phase 4), continuation jobs (phase 5), traces, metrics and health checks (phase 6), a dashboard (phase 7), retention of finished jobs (phase 8), managing jobs from code and the dashboard (phase 9), SQL Server storage (phase 10), API docs and NuGet packages (phase 11), JSON file storage (phase 12), and Redis storage (phase 13).

## Packages
| Package | What it adds |
|---|---|
| `Kairo.Core` | The engine: `AddKairo`, `IJobClient`, the hosted server, recurring jobs, traces, metrics and the health check |
| `Kairo.Abstractions` | `IJob`, `IJob<T>`, `JobContext`, `[Job]` and the other types that job code needs; referenced by `Kairo.Core` |
| `Kairo.SourceGenerator` | `[Job]` registration without reflection, and the KAIRO001-006 analyzers (a development dependency) |
| `Kairo.Storage.InMemory` | In-memory storage, for development, tests and small apps |
| `Kairo.Storage.PostgreSql` | PostgreSQL storage |
| `Kairo.Storage.SqlServer` | SQL Server and Azure SQL storage |
| `Kairo.Storage.JsonFile` | Durable storage in a JSON file, for one process without a database |
| `Kairo.Storage.Redis` | Redis storage, also on Redis Cluster |
| `Kairo.EntityFrameworkCore.PostgreSql` | EF Core integration for PostgreSQL: Kairo's tables in your EF migrations, jobs in the DbContext's transaction |
| `Kairo.EntityFrameworkCore.SqlServer` | The same for SQL Server |
| `Kairo.Dashboard` | The web dashboard, for ASP.NET Core apps |
| `Kairo.Testing` | `KairoTestHost`: runs jobs one by one on a fake clock in unit tests |
| `Kairo.Storage.Testing` | The conformance tests for storage providers |

```bash
dotnet add package Kairo.Core
dotnet add package Kairo.Storage.PostgreSql
dotnet add package Kairo.SourceGenerator
```

Every package has XML docs for IntelliSense, SourceLink and a symbol package, so you can step into Kairo's code while debugging.

## Quick start
```csharp
builder.Services.AddKairo(builder.Configuration.GetSection("Kairo"), kairo => kairo
    .UseInMemoryStorage()
    .AddJsonTypeInfoResolver(AppJsonContext.Default)          // payload metadata, required for Native AOT
    .AddJob<SendEmailJob, Email>(configure: options =>
    {
        options.MaxAttempts = 3;
        options.Backoff = Backoff.Exponential(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
        options.Timeout = TimeSpan.FromMinutes(1);
    })
    .AddRecurringJob<CleanupJob>("cleanup", schedule => schedule
        .DailyAt(2, 30)
        .InTimeZone("Asia/Ho_Chi_Minh")
        .PreventOverlap()));

// Anywhere with DI:
await jobs.EnqueueAsync<SendEmailJob, Email>(new Email("a@b.c"));
await jobs.ScheduleAsync<SendEmailJob, Email>(new Email("a@b.c"), TimeSpan.FromMinutes(5));
```

## Calendars
A calendar removes times from recurring schedules, such as public holidays, weekends or a maintenance window:

```csharp
JobCalendar holidays = new JobCalendar()
    .ExcludeAnnualDate(1, 1)                                   // every 1 January
    .ExcludeDates(new[] { new DateOnly(2026, 2, 16), new DateOnly(2026, 2, 17) })
    .ExcludeDaysOfWeek(DayOfWeek.Saturday, DayOfWeek.Sunday)
    .ExcludeTimeRange(new TimeOnly(1, 0), new TimeOnly(3, 0)); // 01:00–03:00, every day

services.AddKairo(kairo => kairo
    .AddCalendar("vn-holidays", holidays)
    .AddRecurringJob<PayrollJob>("payroll", schedule => schedule
        .DailyAt(8)
        .InTimeZone("Asia/Ho_Chi_Minh")
        .ExcludeCalendar("vn-holidays")));
```

- The calendar sees each occurrence in the schedule's time zone: "1 January" is 1 January in Ho Chi Minh City above, not in UTC.
- An excluded occurrence is skipped, not moved: the job runs at the next occurrence the calendars allow.
- A schedule can exclude several calendars. For other rules, implement `IJobCalendar.IsExcluded`.
- Calendars live in code, like jobs, so every server must register the same ones.

## Concurrency limits
Limit how many jobs of a type run at the same time, on all servers together:

```csharp
// A mutex: one nightly import at a time, however many are enqueued.
kairo.AddJob<ImportJob>(configure: options => options.LimitConcurrency(1));

// At most 2 syncs per customer at once; different customers run in parallel.
kairo.AddJob<SyncJob, SyncRequest>(configure: options =>
    options.LimitConcurrency<SyncRequest>(request => request.CustomerId, maxConcurrent: 2));
```

- A limit of N is N slots, and a running job holds one. The slots are storage locks, so the limit holds across servers, and the slot of a crashed worker frees itself when its lease would have expired.
- A job that finds every slot taken goes back to `Scheduled` and tries again after `ConcurrencyRetryDelay` (5 seconds by default). The wait does not use an attempt.
- The key comes from the payload in code, like the job itself, so every server must register the job the same way.

## Rate limits
Limit how many jobs of a type start per period, on all servers together:

```csharp
// At most 100 calls a minute to the payment API: one start every 0.6 seconds.
kairo.AddJob<ChargeJob, Charge>(configure: options => options.LimitRate(100, TimeSpan.FromMinutes(1)));

// 10 a minute per customer, with up to 5 at once; different customers do not wait for each other.
kairo.AddJob<SyncJob, SyncRequest>(configure: options =>
    options.LimitRate<SyncRequest>(request => request.CustomerId, 10, TimeSpan.FromMinutes(1), burst: 5));
```

- **Spread out.** The starts are spaced evenly: `LimitRate(100, TimeSpan.FromMinutes(1))` starts one job every 0.6 seconds, not 100 at the top of the minute. `burst` lets up to that many start at once, then waits longer, so the average stays the same.
- **Permits are storage locks** that expire on their own, as for concurrency limits: no storage change, and the limit holds across servers.
- **Waiting.** A job without a permit goes back to `Scheduled` and comes back when a permit has expired, plus a little at random. The wait does not use an attempt.
- **With a concurrency limit,** a job takes its slot first and its permit second, so a permit is only used by a run that starts.
- A rate limit counts starts, retries included. A large backlog of a rate-limited job keeps coming back to check; give such jobs a queue of their own.

## Continuations
A continuation waits in the `Awaiting` state until its parent job finishes, then runs or is cancelled:

```csharp
string orderJob = await jobs.EnqueueAsync<ProcessOrderJob, OrderId>(orderId);
string invoiceJob = await jobs.ContinueWithAsync<SendInvoiceJob, OrderId>(orderJob, orderId);                  // after it succeeded
await jobs.ContinueWithAsync<RefundJob, OrderId>(orderJob, orderId, ContinueWhen.DeadLettered);                  // after it failed for good
await jobs.ContinueWithAsync<ArchiveOrderJob, OrderId>(invoiceJob, orderId, ContinueWhen.Finished);              // after the invoice, either way
```

- **The condition decides:** `Succeeded` (the default), `DeadLettered` or `Finished` (any outcome). A continuation whose condition is not met is `Cancelled`.
- **Cancellation cascades.** A cancelled continuation counts as a cancelled parent for its own continuations: those waiting for `Succeeded` are cancelled too, and those waiting for `Finished` run.
- **A retry is not the end.** A parent that fails and is retried keeps its continuations waiting.
- **A finished parent decides at once.** A continuation of a job that has already finished is enqueued or cancelled when it is created.
- **Safe against races.** Creating a continuation and finishing its parent are atomic with each other in every storage, so a continuation is never left waiting for a parent that has already finished. With PostgreSQL, the continuation's transaction locks the parent's row until it commits.
- The job can read its parent's id from `JobContext.ParentJobId`.

## Batches
A batch is a group of jobs that is created at once and finishes when its last job has finished. A continuation of the batch runs after that:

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

- **All or nothing.** The jobs of a batch are stored in one atomic operation, with the transactional enqueue of PostgreSQL, SQL Server and EF Core too.
- **The condition decides,** as for a job: `Succeeded` runs when every job of the batch succeeded, `DeadLettered` when at least one was dead-lettered, and `Finished` always. A batch continuation can have continuations of its own.
- **Counted in storage.** Each job that finishes is counted in the same atomic operation that finishes it, so a batch completes exactly once, even when its jobs finish on several servers at the same time.
- **Requeued jobs.** Running a failed job again before the batch has completed makes the batch wait for that job's new run. After the batch has completed, it does not change.
- **Limits:** from 1 to 1,000 jobs per batch, no idempotency keys on them, and no jobs added later. A job can read its batch from `JobContext.BatchId`, and a batch continuation from `JobContext.ParentBatchId`.
- **Retention:** a completed batch is kept for `CompletedBatchRetention` (7 days); its jobs follow their own retention.

A job is a class from dependency injection; a new scope is created for every run:

```csharp
public sealed class SendEmailJob : IJob<Email>
{
    private readonly IMailer _mailer;

    public SendEmailJob(IMailer mailer)
    {
        _mailer = mailer;
    }

    public Task ExecuteAsync(Email email, JobContext context, CancellationToken cancellationToken)
    {
        return _mailer.SendAsync(email, cancellationToken);
    }
}
```

Delivery is at-least-once: after a crash, a job can run again, so make jobs idempotent.

## Managing jobs
```csharp
await jobs.RequeueAsync(jobId, reason: "Fixed the SMTP settings");   // run a dead-lettered or cancelled job again
string runId = await jobs.TriggerRecurringJobAsync("nightly-report"); // an extra occurrence now; the schedule stays
await jobs.PauseRecurringJobAsync("nightly-report");                 // no occurrences until resumed
await jobs.ResumeRecurringJobAsync("nightly-report");                // missed occurrences follow the misfire policy
```

- **Requeue** starts the job again from its first attempt and keeps its last error. Continuations that it already resolved are not run again.
- **A pause** lasts across restarts, until the recurring job's schedule changes.

## Registering jobs with `[Job]`
Reference `Kairo.SourceGenerator` and mark job classes with `[Job]`. The generator writes an `AddKairoJobs()` method that registers all of them, and creates each job by calling its constructor directly, with no reflection:

```csharp
[Job("send-email", Queue = "emails", MaxAttempts = 3, TimeoutSeconds = 30)]
public sealed class SendEmailJob : IJob<Email> { ... }

services.AddKairo(kairo => kairo.UseInMemoryStorage().AddKairoJobs());
```

Use `AddJob<...>(configure: ...)` instead for options the attribute cannot express, such as `Backoff` or `RetryWhen`.

The package also checks job classes at compile time:

| Rule | Severity | Meaning |
|---|---|---|
| KAIRO001 | Error | The `[Job]` class is abstract, generic, private, or does not implement exactly one of `IJob` and `IJob<T>` |
| KAIRO002 | Error | Two jobs have the same name |
| KAIRO003 | Warning | Under Native AOT, a payload type has no `[JsonSerializable]` in any `JsonSerializerContext` |
| KAIRO004 | Error | The `[Job]` class does not have exactly one public constructor |
| KAIRO005 | Error | A constructor parameter cannot come from dependency injection (`ref`/`out`, `params`, a non-null default) |
| KAIRO006 | Error | A `[Job]` value is negative |

## Native AOT
Kairo's libraries are trim- and AOT-compatible. For an AOT app:
1. Put every payload type in a `JsonSerializerContext` and register it with `AddJsonTypeInfoResolver(...)`. KAIRO003 reports the ones you missed.
2. Prefer `[Job]` + `AddKairoJobs()`, so jobs are created without reflection.

CI publishes the sample with Native AOT, fails on any trim or AOT warning, and runs the native binary.

## PostgreSQL storage
```csharp
services.AddKairo(kairo => kairo
    .UsePostgreSqlStorage(connectionString, options => options.Schema = "kairo")
    .AddKairoJobs());
```

- **Tables are created on first use** in the `kairo` schema, from versioned scripts embedded in the package. An advisory lock makes servers that start together wait for each other. When a DBA runs the scripts instead, set `AutoMigrate = false` and give them the SQL:

  ```csharp
  string script = KairoPostgreSql.GenerateMigrationScript("kairo");               // a new database
  string upgrade = KairoPostgreSql.GenerateMigrationScript("kairo", fromVersion: 1); // only the newer migrations
  ```

  The script runs in one transaction and records the versions it applies. With `AutoMigrate = false`, the storage checks the version on first use and fails with a clear error if a migration is missing.
- **Schema name:** lowercase letters, digits and underscores, at most 57 characters, because the `LISTEN/NOTIFY` channel is `kairo_<schema>` and PostgreSQL limits channel names to 63.
- **Workers fetch jobs with `FOR UPDATE SKIP LOCKED`**, so many servers can share one database and never run the same job twice at once.
- **`LISTEN/NOTIFY` wakes idle workers** on every server as soon as a job is enqueued. PostgreSQL sends the notification only when the transaction commits.
- **Transactional enqueue:** jobs created inside `EnlistTransaction` are saved only if your transaction commits:

  ```csharp
  await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
  // ... save the order with this transaction ...
  using (KairoPostgreSql.EnlistTransaction(transaction))
  {
      await jobs.EnqueueAsync<SendOrderEmailJob, OrderId>(orderId);
  }
  await transaction.CommitAsync();   // the job exists only from here on
  ```

## SQL Server storage
```csharp
services.AddKairo(kairo => kairo
    .UseSqlServerStorage(connectionString, options => options.Schema = "kairo")
    .AddKairoJobs());
```

- **SQL Server 2014 and later, and Azure SQL.** The T-SQL uses nothing newer than SQL Server 2014 (lists are passed as table-valued parameters, not with `STRING_SPLIT`). The tests run on SQL Server 2022.
- **Tables are created on first use** in the `kairo` schema, from versioned scripts embedded in the package. `sp_getapplock` makes servers that start together wait for each other. For a DBA, `KairoSqlServer.GenerateMigrationScript("kairo")` returns the same scripts as one batch in one transaction; set `AutoMigrate = false` to use it.
- **Workers take jobs with `UPDLOCK, READPAST`**, so many servers share one database and skip the rows that others are taking. These reads also use `READCOMMITTEDLOCK`, so they stay correct when the database has `READ_COMMITTED_SNAPSHOT` on (the Azure SQL default); the tests run with it on.
- **Every row is found by a seek** (an index hint on the filtered indexes, then `FORCESEEK` on the primary key), because on SQL Server an update that scans the table locks every row it reads, and two of them deadlock. A transaction that is still chosen as a deadlock victim is run again, up to five times.
- **Ids, queues and idempotency keys are case-sensitive**, as in the other storages: their columns use the `Latin1_General_100_BIN2` collation.
- **No notifications.** SQL Server has nothing like PostgreSQL's `LISTEN/NOTIFY`, so other servers find new jobs on their next poll (`PollInterval`, 1 second); jobs created in a process still wake its own workers at once.
- **Transactional enqueue** works as with PostgreSQL, with `KairoSqlServer.EnlistTransaction(sqlTransaction)`.
- **Native AOT:** Kairo's own code is AOT-safe, but `Microsoft.Data.SqlClient` 8 still reports trim warnings (Azure authentication discovery and `System.Configuration`), so an AOT publish with warnings as errors fails. A Native AOT binary with SQL authentication does work. `Microsoft.Data.SqlClient` also needs ICU, so the app must not set `InvariantGlobalization`.

## EF Core integration
For apps that already use EF Core with PostgreSQL or SQL Server, `Kairo.EntityFrameworkCore.PostgreSql` and `Kairo.EntityFrameworkCore.SqlServer` add two things.

**Kairo's tables in your EF migrations**, so one `dotnet ef database update` sets up both:

```csharp
using Kairo.EntityFrameworkCore.PostgreSql;   // or .SqlServer

public partial class AddKairo : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateKairoSchema();
    }
}

// The EF migrations own the schema now:
kairo.UsePostgreSqlStorage(connectionString, options => options.AutoMigrate = false);
```

When a new Kairo version adds a schema version, add a migration with `CreateKairoSchema(fromVersion: N)`, where N is the version you had (`KairoPostgreSql.LatestSchemaVersion` before upgrading). With `AutoMigrate` off, the storage checks the version on first use and fails with a clear error if a migration is missing.

**Jobs in the DbContext's transaction:**

```csharp
await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();
db.Orders.Add(order);
await db.SaveChangesAsync();
using (db.Database.EnlistKairoTransaction())
{
    await jobs.EnqueueAsync<SendOrderEmailJob, int>(order.Id);
}
await transaction.CommitAsync();   // the order and the job are saved together, or not at all
```

## Redis storage
```csharp
services.AddKairo(kairo => kairo
    .UseRedisStorage("localhost:6379", options => options.Prefix = "kairo")
    .AddKairoJobs());
```

- **Atomic Lua scripts.** Every operation is one Lua script, and Redis runs a script alone, so many servers can share one Redis. They take jobs, renew leases and resolve continuations without races, and there is no locking on the client side.
- **Redis Cluster.** Every key starts with the prefix as a hash tag (`{kairo}:job:...`), so all of Kairo's keys live in one slot, and the scripts work on a cluster too. Kairo's load then sits on one node.
- **Pub/sub wakes idle workers** on every server when a job is enqueued, as `LISTEN/NOTIFY` does for PostgreSQL. StackExchange.Redis subscribes again after a lost connection.
- **Configure Redis to keep the data.** Turn on persistence (`appendonly yes`, with `appendfsync everysec` or `always`) and use `maxmemory-policy noeviction`. Without them, jobs are lost when Redis restarts or evicts keys under memory pressure.
- **Times** are kept to the microsecond, as in PostgreSQL.
- **Native AOT:** StackExchange.Redis 3 reports no trim warnings; CI runs the AOT sample on Redis.

## JSON file storage
```csharp
services.AddKairo(kairo => kairo
    .UseJsonFileStorage("data/kairo.json")
    .AddKairoJobs());
```

For one process that needs its jobs to survive a restart or a crash, without a database: a small service, a desktop app, a device.

- **How it works.** Jobs are kept in memory, as with the in-memory storage. Every change is written to a journal (`kairo.json.journal`, one JSON line per change) and flushed to disk before the call returns; calls that run at the same time share one write.
- **Compaction.** Every 10,000 lines (`CompactAfterEntries`), and when the app stops, the records are written to a new snapshot (`kairo.json`) and the journal starts over.
- **Crash-safe.**
  - The snapshot is written to a temporary file and then renamed over the old one.
  - Each journal belongs to one snapshot, so a crash in the middle of a compaction never applies a journal twice.
  - A line that a crash cut off is dropped, since its call never returned.
  - A damaged line anywhere else stops the start-up with an error, instead of losing changes silently.
- **One process per file.** The storage holds an exclusive lock on `kairo.json.lock`; a second process, or a second storage on the same path, fails at once. For several servers, use PostgreSQL or SQL Server.
- **Size.** Everything is in memory, so keep retention on. The storage suits thousands of jobs, not millions.
- **Native AOT:** the files are read and written with source-generated JSON; CI runs the AOT sample on a JSON file and checks that a finished job is still there after a restart.

## Running several servers
Servers that share one storage coordinate through it; there is nothing else to set up:

- **Each job runs on one server at a time.** A worker owns a job through a lease, which it renews while the job runs.
- **Every server sends a heartbeat** every `HeartbeatInterval` (15 seconds) to the server registry (`IJobStorage.GetServersAsync`).
- **One leader per application** schedules the recurring jobs. Leadership is a lock in storage that the leader renews with every heartbeat. When the leader stops, it gives up the lock at once; when it crashes, another server takes over after `ServerTimeout` (1 minute).
- **Dead servers are cleaned up by the leader.** A server without a heartbeat for `ServerTimeout` is removed, and the jobs it was running go to other servers right away, instead of after their lease (`LeaseDuration`, 5 minutes).

```json
{
  "Kairo": {
    "HeartbeatInterval": "00:00:15",
    "ServerTimeout": "00:01:00",
    "ApplicationName": "shop"
  }
}
```

- **The application name** defaults to the host's application name (the entry assembly name). Servers of different applications can share one storage; each application elects its own leader and schedules only its own recurring jobs.
- **During a rolling deploy,** an old leader schedules only the recurring jobs it knows. A new recurring job starts when a server of the new version leads.
- **Leadership is an optimization, not the safety net.** Each recurring tick is a compare-and-set in storage, so even two servers that briefly both think they lead never create an occurrence twice.
- **Keep the server clocks in sync (NTP).** Leases, heartbeats and leadership compare times written by different servers.
- **Tested by killing servers.** The [chaos test](chaos/README.md) runs 3 servers on PostgreSQL, SQL Server and Redis and kills one every few seconds, often the leader. It checks that no job is lost and that every recurring occurrence runs, created once.

## Retention
Finished jobs are deleted with their history once they are older than their retention, so the storage does not grow forever:

| Option | Default | Applies to |
|---|---|---|
| `SucceededJobRetention` | 1 day | Succeeded jobs |
| `CancelledJobRetention` | 1 day | Cancelled jobs, such as continuations whose condition was not met |
| `DeadLetteredJobRetention` | 30 days | Dead-lettered jobs, kept longer so their errors can be looked into |
| `CompletedBatchRetention` | 7 days | Completed batches; continuations of a batch can be created until it is deleted |

- **Keep forever:** set an option to `null` in code (`options.DeadLetteredJobRetention = null`). Configuration binding cannot set `null`, so use a very long retention there, such as `"36500.00:00:00"`.
- **Who deletes:** the leader, every `CleanupInterval` (5 minutes), in batches of 1,000.
- **Shared storage:** retention applies to the whole storage. When several applications share one, the shortest retention of their leaders wins.
- **Idempotency lasts as long as the job.** Once a job is deleted, its idempotency key can create a new job.
- **Continuations of a deleted job cannot be created.** `ContinueWithAsync` then throws, as for any unknown parent.

## Observability
Kairo publishes traces and metrics through .NET's `ActivitySource` and `Meter`, named `"Kairo"`. It does not depend on OpenTelemetry; add the names to your setup:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(KairoDiagnostics.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(KairoDiagnostics.MeterName));
```

**Traces.** Creating a job starts an `enqueue {job}` producer span. Each run is a `process {job}` consumer span whose parent is the context that created the job, even when the job runs later or on another server. The job keeps that context in storage (W3C `traceparent`). So one trace shows the HTTP request, the enqueue, every attempt, and whatever the job itself calls. The spans follow the OpenTelemetry messaging conventions (`messaging.system = kairo`, `messaging.destination.name` = queue, `messaging.message.id` = job id) and add `kairo.job.name`, `kairo.job.attempt` and `kairo.job.outcome`. A failed attempt marks its span as an error and records the exception.

**Metrics**, tagged with `kairo.job.name` and `kairo.job.queue`:

| Metric | Type | Meaning |
|---|---|---|
| `kairo.job.created` | counter | Jobs created through `IJobClient` |
| `kairo.job.processed` | counter | Finished runs, with `kairo.job.outcome`: `succeeded`, `retried`, `dead_lettered`, `released` (given back on shutdown), `lease_lost` or `throttled` (no free concurrency slot) |
| `kairo.job.duration` | histogram (s) | How long runs took, with `kairo.job.outcome` |
| `kairo.job.wait_time` | histogram (s) | Time from a job's due time to the start of its run: high values mean too few workers |
| `kairo.job.active` | up-down counter | Runs in progress |
| `kairo.job.deleted` | counter | Finished jobs deleted after their retention, tagged with `kairo.job.state` |
| `kairo.server.leader` | gauge | 1 while this server leads its application, else 0; tagged with `kairo.application` and `kairo.server.name` |

**Health check.** `KairoHealthCheck` reports whether this server's heartbeats reach the storage:

```csharp
builder.Services.AddHealthChecks().AddCheck<KairoHealthCheck>("kairo");
app.MapHealthChecks("/health");
```

- **Healthy:** the latest heartbeat succeeded.
- **Degraded:** the latest heartbeat failed, but one succeeded within `ServerTimeout`.
- **Unhealthy:** no heartbeat for longer than `ServerTimeout`, so the other servers already treat this one as dead.
- **No server in this process** (an app that only creates jobs): the check asks the storage directly.

See it all at once with the .NET Aspire sample (Docker must run):

```bash
dotnet run --project samples/Kairo.Samples.AppHost
```

It starts PostgreSQL and Redis in containers, two servers of the sample on PostgreSQL (one leads) and one on Redis, and opens the Aspire dashboard. Post to `/welcome?email=a@b.c` on a server, then follow the trace from the HTTP request to the `enqueue` and `process` spans, and the job metrics, in the dashboard. The sample sends its traces, metrics and logs over OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, as Aspire does.

## Dashboard
`Kairo.Dashboard` adds a web dashboard to an ASP.NET Core app:

```csharp
app.MapKairoDashboard("/kairo");
```

- **Layout:** a sidebar with the job counts per state and queue, a search box that opens a job or batch by id, and tabs for each view. A button collapses the sidebar to icons and another switches the theme (system, light, dark); both choices are kept in cookies. There is no script.
- **Overview:** the job count of each state, and a card for each of the busiest queues with its newest jobs by state (every count links to its jobs).
- **Jobs:** the jobs of a state and queue, newest first, page by page.
- **Job:** every field, the last error with its stack trace, the full history, the parent job or batch and the continuations.
- **Batches:** every batch with its progress (succeeded, failed, left), and each batch with its jobs.
- **Recurring** and **Servers:** the schedules with their next run, and the servers with their heartbeats and leader.
- **Actions:** *Run again* on dead-lettered and cancelled jobs; *Run now*, *Pause* and *Resume* on recurring jobs. The job history records who requeued a job when the user is signed in. Set `ReadOnly = true` to remove the actions.

It is safe by default:

- **Local requests only.** Requests from other machines get 403 until you protect the dashboard and open it up:

  ```csharp
  app.MapKairoDashboard("/kairo", options => options.LocalRequestsOnly = false)
     .RequireAuthorization("Admins");
  ```

  Behind a reverse proxy on the same machine, every request looks local: use the forwarded headers middleware, or authorization.
- **Payloads are hidden** unless `ShowPayloads` is on, because they often hold personal data.
- **Cross-site requests are refused.** The actions are form posts that must come from a dashboard page: `Sec-Fetch-Site: same-origin`, or a matching `Origin` from browsers without it. Another site cannot make a signed-in user's browser trigger them, and no antiforgery setup is needed.
- **No scripts.** The pages are server-rendered HTML. Every value from storage is HTML-encoded, and a Content Security Policy blocks scripts and framing.
- **Native AOT:** the endpoints are plain request delegates, so the dashboard works in AOT apps. CI checks this with the AOT sample.

Options: `LocalRequestsOnly`, `ReadOnly`, `ShowPayloads`, `PageSize` (10 rows a page, at most 200), `RefreshInterval` (the overview reloads every 10 seconds; `TimeSpan.Zero` turns it off), `Title` and `Accounts`.

### Accounts
The dashboard can keep its own accounts, in Kairo's storage, so every server of the application shares them:

```csharp
builder.Services.AddDataProtection();   // signs the session cookies

app.MapKairoDashboard("/kairo", options =>
{
    options.Accounts = new DashboardAccountOptions
    {
        InitialAdminPassword = builder.Configuration["KairoDashboard:AdminPassword"],   // from a secret store
    };
});
```

- **Sign in.** Every page asks to sign in. The first admin (`InitialAdminUserName`, "admin") is created when the storage has no account yet; change its password after the first sign-in.
- **Roles.** Admins run actions and manage accounts on the Users page: create, set a password, make admin or viewer, disable, delete. Viewers see every page but change nothing. At least one enabled admin always remains, and an admin cannot change or delete their own account there.
- **Passwords** are hashed with PBKDF2-HMAC-SHA512 (210,000 iterations, random salt), 8 to 128 characters. After 5 failed sign-ins in a row the account is locked for 5 minutes; the sign-in page says the same thing for a wrong name, a wrong password and a locked account.
- **Sessions** are HttpOnly cookies, signed and encrypted with Data Protection, for 8 hours (`SessionLifetime`). Changing a password, a role or the status ends the account's other sessions at once. With several servers, give them one key ring and application name (`SetApplicationName`, `PersistKeysTo...`), so a session made on one server is accepted by the others.
- Accounts do not replace `LocalRequestsOnly`: open the dashboard to other machines with `LocalRequestsOnly = false`, behind HTTPS.

## Writing a storage provider
Implement `IJobStorage` (jobs, continuations, batches, recurring jobs, locks, the server registry, listing and retention; `ContinuationRules` and `BatchRules` hold the shared logic), then run the shared conformance tests from `Kairo.Storage.Testing` against it:

```csharp
public class MyStorageConformanceTests : JobStorageConformanceTests
{
    protected override Task<IJobStorage> CreateStorageAsync() => Task.FromResult<IJobStorage>(new MyStorage());
}
```

## Testing your jobs
`Kairo.Testing` runs jobs one by one on a fake clock, without a hosted server:

```csharp
await using KairoTestHost host = KairoTestHost.Create(kairo => kairo.AddJob<SendEmailJob, Email>());
await host.Client.ScheduleAsync<SendEmailJob, Email>(email, TimeSpan.FromMinutes(5));
int runs = await host.AdvanceAsync(TimeSpan.FromMinutes(5));   // the job runs here
```

## Goals
- **Durable jobs:** fire-and-forget, delayed, recurring (cron or fluent API) and continuation jobs. Jobs get retries and a dead-letter state.
- **Reliable in a cluster:**
  - Delivery is at-least-once.
  - Jobs are owned through leases, so a crashed node's jobs are picked up again.
  - One leader schedules recurring jobs, so they are not duplicated.
- **Reflection-free:** a source generator registers jobs and payload serializers, so apps can publish with Native AOT.
- **Pluggable storage:** InMemory, PostgreSQL, SQL Server, Redis and a JSON file.
- **Observable:** OpenTelemetry traces and metrics, health checks and an embedded dashboard.

## Repository layout
| Folder | Content |
|---|---|
| `src/` | Library packages (`Kairo.*`), all trim/AOT compatible |
| `tests/` | Unit and conformance tests |
| `benchmarks/` | Storage and throughput benchmarks, and the comparison with Hangfire and Quartz.NET ([results](benchmarks/README.md)) |
| `chaos/` | The chaos test: servers killed at random on a shared storage ([results](chaos/README.md)) |
| `samples/` | Sample apps; the Minimal API sample is published with Native AOT in CI and smoke-tested with in-memory, PostgreSQL, Redis and JSON file storage (set `ConnectionStrings__Kairo` for PostgreSQL, `KairoRedis` for Redis, or `KairoJsonFile` for a JSON file). `Kairo.Samples.AppHost` runs it end to end with .NET Aspire |

## Build
Requires the .NET SDK pinned in `global.json`: 10.0.403 or later, the first SDK with the fix for the Brotli advisory GHSA-p3jp-9v83-76w9.

```bash
dotnet build Kairo.slnx
dotnet test Kairo.slnx
dotnet publish samples/Kairo.Samples.MinimalApi -r win-x64   # Native AOT check
```

Native AOT publish needs the platform toolchain: the C++ build tools on Windows, or clang on Linux.

## Releasing
1. **Version:** set `VersionPrefix` in `src/Directory.Build.props` (for example `0.2.0`).
2. **Public API:** in every package, move the lines of `PublicAPI.Unshipped.txt` to `PublicAPI.Shipped.txt`. The build fails (RS0016, RS0017) when a public member is added, changed or removed without being listed there, so every API change shows up in review.
3. **Tag:** create the tag `v0.2.0` and push it. CI checks that the tag matches `VersionPrefix`, builds, tests, packs, and publishes the packages and symbols to nuget.org. This needs the `NUGET_API_KEY` secret, and the `nuget` environment can require an approval first.

Every other CI build packs prerelease packages (`0.2.0-ci.<run>`) as a build artifact; a local `dotnet pack` gives `-dev` versions.

## Code style
Code style is defined in `.editorconfig`, and the build enforces it (`EnforceCodeStyleInBuild` with warnings as errors). Run `dotnet format Kairo.slnx` to apply the fixable rules.

## License
[MIT](LICENSE)
