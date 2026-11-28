using Kairo.Internal;
using Kairo.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Kairo;

/// <summary>
/// Reports whether this process's Kairo server can reach its storage. Register it with
/// <c>services.AddHealthChecks().AddCheck&lt;KairoHealthCheck&gt;("kairo")</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Healthy: the latest heartbeat reached the storage.</item>
/// <item>Degraded: the latest heartbeat failed, but one succeeded within <see cref="KairoOptions.ServerTimeout"/>.</item>
/// <item>Unhealthy (the registration's failure status): no heartbeat succeeded within <see cref="KairoOptions.ServerTimeout"/>,
/// so the other servers already treat this one as dead and run its jobs.</item>
/// </list>
/// In a process that only creates jobs and runs no server, the check asks the storage directly.
/// </remarks>
public sealed class KairoHealthCheck : IHealthCheck
{
    private readonly ServerCoordinator _coordinator;
    private readonly RunningJobs _runningJobs;
    private readonly KairoServerContext _server;
    private readonly IJobStorage _storage;
    private readonly TimeProvider _timeProvider;

    internal KairoHealthCheck(
        ServerCoordinator coordinator,
        RunningJobs runningJobs,
        KairoServerContext server,
        IJobStorage storage,
        TimeProvider timeProvider)
    {
        _coordinator = coordinator;
        _runningJobs = runningJobs;
        _server = server;
        _storage = storage;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc/>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        HealthStatus failureStatus = context.Registration.FailureStatus;

        Dictionary<string, object> data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["server"] = _server.Options.ServerName,
            ["application"] = _server.ApplicationName,
        };

        HeartbeatStatus status = _coordinator.Status;
        if (!status.IsRunning)
        {
            return await CheckStorageAsync(failureStatus, data, cancellationToken).ConfigureAwait(false);
        }

        data["is_leader"] = _coordinator.IsLeader;
        data["running_jobs"] = _runningJobs.Count;

        if (!status.LastSuccessAt.HasValue)
        {
            if (status.LastError is null)
            {
                return HealthCheckResult.Healthy("The Kairo server is starting.", data);
            }

            return new HealthCheckResult(failureStatus, "No heartbeat of the Kairo server has reached the storage yet.", status.LastError, data);
        }

        data["last_heartbeat"] = status.LastSuccessAt.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        TimeSpan sinceLastSuccess = _timeProvider.GetUtcNow() - status.LastSuccessAt.Value;
        if (sinceLastSuccess > _server.Options.ServerTimeout)
        {
            string description = $"No heartbeat has reached the storage for {sinceLastSuccess}; the other servers treat this server as dead.";
            return new HealthCheckResult(failureStatus, description, status.LastError, data);
        }

        if (status.LastError is not null)
        {
            return HealthCheckResult.Degraded("The latest heartbeat failed; the server keeps trying.", status.LastError, data);
        }

        return HealthCheckResult.Healthy("The Kairo server is running.", data);
    }

    /// <summary>For a process without a running server: a cheap read shows whether the storage answers.</summary>
    private async Task<HealthCheckResult> CheckStorageAsync(HealthStatus failureStatus, Dictionary<string, object> data, CancellationToken cancellationToken)
    {
        try
        {
            await _storage.GetServersAsync(cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy("No Kairo server runs in this process; the storage is reachable.", data);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Any storage failure means unhealthy; the exception goes into the result.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new HealthCheckResult(failureStatus, "The Kairo storage is not reachable.", ex, data);
        }
    }
}
