# Observability and the dashboard

## Traces and metrics
Kairo publishes traces and metrics through .NET's `ActivitySource` and `Meter`, both named `"Kairo"`. It does not depend on OpenTelemetry; add the names to your setup:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(KairoDiagnostics.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(KairoDiagnostics.MeterName));
```

**Traces.** Creating a job starts an `enqueue {job}` span. Each run is a `process {job}` span whose parent is the context that created the job, even when the job runs later or on another server, because the job keeps that context in the storage (W3C `traceparent`). One trace shows the HTTP request, the enqueue, every attempt, and what the job calls. The spans follow the OpenTelemetry messaging conventions.

**Metrics**, tagged with `kairo.job.name` and `kairo.job.queue`:

| Metric | Type | Meaning |
|---|---|---|
| `kairo.job.created` | counter | Jobs created through `IJobClient` |
| `kairo.job.processed` | counter | Finished runs, by `kairo.job.outcome`: `succeeded`, `retried`, `dead_lettered`, `released`, `lease_lost` or `throttled` |
| `kairo.job.duration` | histogram (s) | How long runs took |
| `kairo.job.wait_time` | histogram (s) | From a job's due time to the start of its run: high values mean too few workers |
| `kairo.job.active` | up-down counter | Runs in progress |
| `kairo.job.deleted` | counter | Finished jobs deleted after their retention |
| `kairo.server.leader` | gauge | 1 while this server leads its application |

## In the Aspire dashboard
See it all at once with the .NET Aspire sample (Docker must run):

```bash
dotnet run --project samples/Kairo.Samples.AppHost
```

It starts PostgreSQL and Redis in containers, two servers of the sample on PostgreSQL (one leads) and one on Redis, and opens the Aspire dashboard. Post to `/welcome?email=a@b.c` on a server, then follow the trace from the HTTP request to the `enqueue` and `process` spans, and the job metrics, in the dashboard. The sample sends its traces, metrics and logs over OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, as Aspire does.

## Health check
```csharp
builder.Services.AddHealthChecks().AddCheck<KairoHealthCheck>("kairo");
app.MapHealthChecks("/health");
```

Healthy when the latest heartbeat reached the storage; degraded when it failed but one succeeded within `ServerTimeout`; unhealthy after that, when the other servers already treat this one as dead.

## Dashboard
`Kairo.Dashboard` adds a web dashboard to an ASP.NET Core app:

```csharp
app.MapKairoDashboard("/kairo");
```

- **Pages:** job counts per state and queue, the servers and the leader, recurring jobs, job lists, and each job with its error, history, parent and continuations.
- **Actions:** run a dead-lettered or cancelled job again; run, pause or resume a recurring job. `ReadOnly = true` removes them.

It is safe by default:

- **Local requests only,** until you protect it:

  ```csharp
  app.MapKairoDashboard("/kairo", options => options.LocalRequestsOnly = false)
     .RequireAuthorization("Admins");
  ```

- **Payloads are hidden** unless `ShowPayloads` is on, because they often hold personal data.
- **Cross-site requests are refused,** and the pages are server-rendered HTML with no scripts, under a Content Security Policy.
- It works in Native AOT apps.

## Dashboard accounts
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
