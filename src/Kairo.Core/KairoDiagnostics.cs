namespace Kairo;

/// <summary>
/// The names under which Kairo publishes traces and metrics, for OpenTelemetry or any other listener:
/// <code>
/// builder.Services.AddOpenTelemetry()
///     .WithTracing(tracing => tracing.AddSource(KairoDiagnostics.ActivitySourceName))
///     .WithMetrics(metrics => metrics.AddMeter(KairoDiagnostics.MeterName));
/// </code>
/// </summary>
/// <remarks>
/// Traces: an "enqueue {job}" producer span when a job is created, and a "process {job}" consumer span
/// for every run, whose parent is the context that created the job, even when it runs on another server.
/// Metrics: kairo.job.created, kairo.job.processed, kairo.job.duration, kairo.job.wait_time,
/// kairo.job.active and kairo.server.leader.
/// </remarks>
public static class KairoDiagnostics
{
    /// <summary>The name of Kairo's <see cref="System.Diagnostics.ActivitySource"/>.</summary>
    public const string ActivitySourceName = "Kairo";

    /// <summary>The name of Kairo's <see cref="System.Diagnostics.Metrics.Meter"/>.</summary>
    public const string MeterName = "Kairo";
}
