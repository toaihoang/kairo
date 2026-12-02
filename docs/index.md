---
_layout: landing
---

# Kairo

Kairo is a background job scheduler for .NET 10. Its name comes from the Greek *kairos*, "the right moment".

```csharp
builder.Services.AddKairo(kairo => kairo
    .UsePostgreSqlStorage(connectionString)
    .AddJob<SendEmailJob, Email>()
    .AddRecurringJob<CleanupJob>("cleanup", schedule => schedule.DailyAt(2, 30).InTimeZone("Asia/Ho_Chi_Minh")));

await jobs.EnqueueAsync<SendEmailJob, Email>(new Email("a@b.c"));
```

## What it does
- **Durable jobs:** run now, later, on a schedule, or after another job, with retries and a dead-letter state.
- **Safe in a cluster:** jobs are owned through leases, so a crashed server's jobs run again; one leader schedules recurring jobs; storage locks enforce concurrency limits across servers.
- **Reflection-free:** a source generator registers jobs, so apps can publish with Native AOT.
- **Your storage:** PostgreSQL, SQL Server, Redis, a JSON file or memory, behind one contract that every provider passes the same tests for.
- **Observable:** OpenTelemetry traces and metrics, a health check and a web dashboard.

## Where to start
- [Getting started](articles/getting-started.md): install, write a job and run it.
- [How it works](articles/how-it-works.md): leases, the job life cycle and why each job runs once at a time.
- [API reference](api/index.md): every public type, from the XML docs.
