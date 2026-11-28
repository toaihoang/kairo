using System.Globalization;
using System.Net;
using Kairo.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Dashboard.Internal;

/// <summary>
/// The dashboard's endpoints. They are plain request delegates, with no parameter binding, so they
/// need no runtime code generation and work under Native AOT.
/// </summary>
internal static class DashboardEndpoints
{
    // No scripts, no frames, no outside resources: the pages only need their own inline styles.
    private const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

    private const int MaxContinuationsShown = 100;

    public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, string routePrefix, KairoDashboardOptions options)
    {
        RouteGroupBuilder group = endpoints.MapGroup(routePrefix);
        group.MapGet("/", Guard(options, routePrefix, OverviewAsync));
        group.MapGet("/jobs", Guard(options, routePrefix, JobsAsync));
        group.MapGet("/jobs/{id}", Guard(options, routePrefix, JobAsync));
        return group;
    }

    /// <summary>
    /// True for a request from this machine. A request without a remote address (some in-process
    /// hosts and test servers) is not treated as local.
    /// </summary>
    public static bool IsLocal(HttpContext context)
    {
        IPAddress? remote = context.Connection.RemoteIpAddress;
        if (remote is null)
        {
            return false;
        }

        if (IPAddress.IsLoopback(remote))
        {
            return true;
        }

        IPAddress? local = context.Connection.LocalIpAddress;
        return local is not null && remote.Equals(local);
    }

    private static RequestDelegate Guard(KairoDashboardOptions options, string routePrefix, Func<HttpContext, DashboardPages, KairoDashboardOptions, Task> handler)
    {
        return async context =>
        {
            IHeaderDictionary headers = context.Response.Headers;
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers.CacheControl = "no-store";

            if (options.LocalRequestsOnly && !IsLocal(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync(
                    "The Kairo dashboard only serves local requests. To open it from elsewhere, protect it (for example with RequireAuthorization()) and set LocalRequestsOnly to false.",
                    context.RequestAborted).ConfigureAwait(false);
                return;
            }

            DashboardPages pages = new DashboardPages(options, BasePath(context, routePrefix));
            await handler(context, pages, options).ConfigureAwait(false);
        };
    }

    private static async Task OverviewAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        TimeProvider timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
        CancellationToken cancellationToken = context.RequestAborted;
        DateTimeOffset now = timeProvider.GetUtcNow();

        IReadOnlyList<JobCount> counts = await storage.CountJobsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ServerRecord> servers = await storage.GetServersAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<RecurringJobRecord> recurringJobs = await storage.GetRecurringJobsAsync(cancellationToken).ConfigureAwait(false);

        HashSet<string> leaderIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string application in servers.Select(server => server.ApplicationName).Distinct(StringComparer.Ordinal))
        {
            string? leader = await storage.GetLockOwnerAsync(KairoLocks.Leader(application), now, cancellationToken).ConfigureAwait(false);
            if (leader is not null)
            {
                leaderIds.Add(leader);
            }
        }

        OverviewData data = new OverviewData(counts, servers, leaderIds, recurringJobs, now);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Overview(data)).ConfigureAwait(false);
    }

    private static async Task JobsAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        IQueryCollection query = context.Request.Query;

        JobState? state = null;
        string? stateText = query["state"];
        if (!string.IsNullOrEmpty(stateText))
        {
            if (!Enum.TryParse(stateText, ignoreCase: true, out JobState parsed) || !Enum.IsDefined(parsed))
            {
                await WriteTextAsync(context, StatusCodes.Status400BadRequest, "Unknown job state.").ConfigureAwait(false);
                return;
            }

            state = parsed;
        }

        int page = 1;
        string? pageText = query["page"];
        if (!string.IsNullOrEmpty(pageText))
        {
            bool isValidPage = int.TryParse(pageText, NumberStyles.None, CultureInfo.InvariantCulture, out page) && page >= 1;
            long offset = ((long)page - 1) * options.PageSize;
            if (!isValidPage || offset > int.MaxValue)
            {
                await WriteTextAsync(context, StatusCodes.Status400BadRequest, "The page must be a positive number.").ConfigureAwait(false);
                return;
            }
        }

        string? queue = query["queue"];
        if (string.IsNullOrWhiteSpace(queue))
        {
            queue = null;
        }

        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        CancellationToken cancellationToken = context.RequestAborted;

        // One job more than a page shows whether an older page exists.
        JobQuery jobQuery = new JobQuery
        {
            State = state,
            Queue = queue,
            Offset = (page - 1) * options.PageSize,
            Limit = options.PageSize + 1,
        };
        IReadOnlyList<JobRecord> jobs = await storage.ListJobsAsync(jobQuery, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<JobCount> counts = await storage.CountJobsAsync(cancellationToken).ConfigureAwait(false);

        bool hasNextPage = jobs.Count > options.PageSize;
        List<JobRecord> shown = jobs.Take(options.PageSize).ToList();
        JobListData data = new JobListData(jobQuery, shown, counts, page, hasNextPage);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Jobs(data)).ConfigureAwait(false);
    }

    private static async Task JobAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        string jobId = (string)context.Request.RouteValues["id"]!;
        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        CancellationToken cancellationToken = context.RequestAborted;

        JobRecord? job = await storage.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            await WriteTextAsync(context, StatusCodes.Status404NotFound, "No job has this id.").ConfigureAwait(false);
            return;
        }

        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync(jobId, cancellationToken).ConfigureAwait(false);
        JobQuery continuationsQuery = new JobQuery { ParentJobId = jobId, Limit = MaxContinuationsShown };
        IReadOnlyList<JobRecord> continuations = await storage.ListJobsAsync(continuationsQuery, cancellationToken).ConfigureAwait(false);

        JobDetailData data = new JobDetailData(job, history, continuations);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Job(data)).ConfigureAwait(false);
    }

    /// <summary>The path that dashboard links start with: the app's path base and the dashboard's route prefix.</summary>
    private static string BasePath(HttpContext context, string routePrefix)
    {
        string prefix = routePrefix.TrimEnd('/');
        return context.Request.PathBase.Add(new PathString(prefix)).Value ?? string.Empty;
    }

    private static Task WriteHtmlAsync(HttpContext context, int statusCode, string html)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync(html, context.RequestAborted);
    }

    private static Task WriteTextAsync(HttpContext context, int statusCode, string text)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(text, context.RequestAborted);
    }
}
