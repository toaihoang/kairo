# Getting started

## Install
Kairo targets .NET 10. Add the core package, a storage provider and, optionally, the source generator:

```bash
dotnet add package Kairo.Core
dotnet add package Kairo.Storage.PostgreSql     # or .SqlServer, .Redis, .JsonFile, .InMemory
dotnet add package Kairo.SourceGenerator         # [Job] registration and analyzers
```

## Write a job
A job is a class that implements `IJob`, or `IJob<TPayload>` when it receives data. Kairo creates it from dependency injection, in a new scope for every run:

```csharp
public sealed record Email(string Address);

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

`JobContext` tells the job which run this is: its id, attempt number, queue, the time it was planned for, and the recurring job or parent job it came from.

## Register Kairo
```csharp
builder.Services.AddKairo(builder.Configuration.GetSection("Kairo"), kairo => kairo
    .UsePostgreSqlStorage(builder.Configuration.GetConnectionString("Kairo")!)
    .AddJob<SendEmailJob, Email>(configure: options =>
    {
        options.MaxAttempts = 3;
        options.Timeout = TimeSpan.FromMinutes(1);
    }));
```

`AddKairo` registers `IJobClient` and a hosted server that runs jobs in the same process. Settings can come from configuration (the `"Kairo"` section) and are validated at startup.

## Create jobs
Inject `IJobClient` anywhere:

```csharp
await jobs.EnqueueAsync<SendEmailJob, Email>(new Email("a@b.c"));                              // now
await jobs.ScheduleAsync<SendEmailJob, Email>(new Email("a@b.c"), TimeSpan.FromMinutes(5));    // in 5 minutes
await jobs.ScheduleAsync<SendEmailJob, Email>(new Email("a@b.c"), tomorrowAtNine);              // at a time
await jobs.EnqueueAsync<SendEmailJob, Email>(email, new EnqueueOptions { IdempotencyKey = "welcome:" + userId });
```

An idempotency key keeps a second job from being created: the second call returns the id of the first job.

## Delivery is at-least-once
A job runs again when its server crashes or loses its lease in the middle of a run. Write jobs so that running twice does no harm: check whether the email was already sent, use upserts, or pass an idempotency key to the API you call.

## Next
- [Jobs](jobs.md): retries, timeouts, `[Job]`, continuations.
- [Recurring jobs](recurring-jobs.md): schedules, time zones, calendars.
- [Storage](storage.md): which provider to choose.
