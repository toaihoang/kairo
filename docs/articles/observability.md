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
