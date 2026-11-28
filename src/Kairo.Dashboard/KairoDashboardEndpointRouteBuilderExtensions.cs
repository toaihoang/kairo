using Kairo.Dashboard;
using Kairo.Dashboard.Internal;
using Kairo.Storage;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the Kairo dashboard into an ASP.NET Core app.</summary>
public static class KairoDashboardEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the Kairo dashboard under <paramref name="routePrefix"/>: an overview of queues,
    /// servers and recurring jobs, the job list by state and queue, each job with its history, and actions
    /// that requeue jobs and run, pause or resume recurring jobs (unless <see cref="KairoDashboardOptions.ReadOnly"/>).
    /// </summary>
    /// <remarks>
    /// By default only local requests are served (<see cref="KairoDashboardOptions.LocalRequestsOnly"/>).
    /// To open the dashboard to others, protect it and turn that off:
    /// <code>
    /// app.MapKairoDashboard("/kairo", options => options.LocalRequestsOnly = false)
    ///    .RequireAuthorization("Admins");
    /// </code>
    /// </remarks>
    /// <returns>A builder for conventions such as <c>RequireAuthorization</c> that apply to every dashboard page.</returns>
    public static IEndpointConventionBuilder MapKairoDashboard(
        this IEndpointRouteBuilder endpoints,
        string routePrefix = "/kairo",
        Action<KairoDashboardOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(routePrefix);
        if (!routePrefix.StartsWith('/'))
        {
            throw new ArgumentException("The route prefix must start with '/'.", nameof(routePrefix));
        }

        if (endpoints.ServiceProvider.GetService<IJobStorage>() is null)
        {
            throw new InvalidOperationException("The Kairo dashboard needs Kairo: call services.AddKairo(...) first.");
        }

        KairoDashboardOptions options = new KairoDashboardOptions();
        if (configure is not null)
        {
            configure(options);
        }

        options.Validate();
        return DashboardEndpoints.Map(endpoints, routePrefix, options);
    }
}
