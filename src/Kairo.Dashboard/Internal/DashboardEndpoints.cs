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
        group.MapGet("/batches", Guard(options, routePrefix, BatchesAsync));
        group.MapGet("/batches/{id}", Guard(options, routePrefix, BatchAsync));
        group.MapPost("/jobs/{id}/requeue", GuardAction(options, routePrefix, RequeueAsync));
        group.MapPost("/recurring/{name}/trigger", GuardAction(options, routePrefix, TriggerAsync));
        group.MapPost("/recurring/{name}/pause", GuardAction(options, routePrefix, PauseAsync));
        group.MapPost("/recurring/{name}/resume", GuardAction(options, routePrefix, ResumeAsync));
        return group;
    }

    /// <summary>
    /// True when the browser says the request comes from a dashboard page: Sec-Fetch-Site is "same-origin", or,
    /// from browsers that do not send it, Origin is this site. A form that another site posts here is refused,
    /// so the actions need no antiforgery token.
    /// </summary>
    public static bool IsSameOrigin(HttpContext context)
    {
        string? fetchSite = context.Request.Headers["Sec-Fetch-Site"];
        if (!string.IsNullOrEmpty(fetchSite))
        {
            return string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase);
        }

        string? origin = context.Request.Headers.Origin;
        if (string.IsNullOrEmpty(origin))
        {
            return false;
        }

        string expected = context.Request.Scheme + "://" + context.Request.Host.Value;
        return string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase);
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

    /// <summary>The checks of every page, then, for an action, the read-only option and the origin of the request.</summary>
    private static RequestDelegate GuardAction(KairoDashboardOptions options, string routePrefix, Func<HttpContext, DashboardPages, KairoDashboardOptions, Task> handler)
    {
        return Guard(options, routePrefix, async (context, pages, guardedOptions) =>
        {
            if (guardedOptions.ReadOnly)
            {
                await WriteTextAsync(context, StatusCodes.Status403Forbidden, "The Kairo dashboard is read-only.").ConfigureAwait(false);
                return;
            }

            if (!IsSameOrigin(context))
            {
                await WriteTextAsync(context, StatusCodes.Status403Forbidden, "The request does not come from a dashboard page, so it is refused.").ConfigureAwait(false);
                return;
            }

            await handler(context, pages, guardedOptions).ConfigureAwait(false);
        });
    }

    private static async Task RequeueAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        string jobId = (string)context.Request.RouteValues["id"]!;
        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        IJobClient client = context.RequestServices.GetRequiredService<IJobClient>();

        if (await storage.GetAsync(jobId, context.RequestAborted).ConfigureAwait(false) is null)
        {
            await WriteTextAsync(context, StatusCodes.Status404NotFound, "No job has this id.").ConfigureAwait(false);
            return;
        }

        string reason = "Requeued from the dashboard" + ByUser(context) + ".";
        bool requeued = await client.RequeueAsync(jobId, reason, context.RequestAborted).ConfigureAwait(false);
        if (!requeued)
        {
            await WriteTextAsync(context, StatusCodes.Status409Conflict, "Only dead-lettered or cancelled jobs can be run again.").ConfigureAwait(false);
            return;
        }

        RedirectTo(context, pages.JobUrl(jobId));
    }

    private static async Task TriggerAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        string name = (string)context.Request.RouteValues["name"]!;
        IJobClient client = context.RequestServices.GetRequiredService<IJobClient>();

        string jobId;
        try
        {
            jobId = await client.TriggerRecurringJobAsync(name, context.RequestAborted).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            await WriteTextAsync(context, StatusCodes.Status404NotFound, "This application has no recurring job with this name.").ConfigureAwait(false);
            return;
        }
        catch (InvalidOperationException ex)
        {
            await WriteTextAsync(context, StatusCodes.Status409Conflict, ex.Message).ConfigureAwait(false);
            return;
        }

        RedirectTo(context, pages.JobUrl(jobId));
    }

    private static Task PauseAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        return SetPausedAsync(context, pages, isPaused: true);
    }

    private static Task ResumeAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        return SetPausedAsync(context, pages, isPaused: false);
    }

    private static async Task SetPausedAsync(HttpContext context, DashboardPages pages, bool isPaused)
    {
        string name = (string)context.Request.RouteValues["name"]!;
        IJobClient client = context.RequestServices.GetRequiredService<IJobClient>();

        bool changed;
        if (isPaused)
        {
            changed = await client.PauseRecurringJobAsync(name, context.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            changed = await client.ResumeRecurringJobAsync(name, context.RequestAborted).ConfigureAwait(false);
        }

        if (!changed)
        {
            await WriteTextAsync(context, StatusCodes.Status404NotFound, "No recurring job has this name.").ConfigureAwait(false);
            return;
        }

        RedirectTo(context, pages.OverviewUrl);
    }

    /// <summary>" by {name}" for a signed-in user, so the job history shows who acted; otherwise nothing.</summary>
    private static string ByUser(HttpContext context)
    {
        string? name = context.User.Identity?.Name;
        if (context.User.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(name))
        {
            return " by " + name;
        }

        return string.Empty;
    }

    /// <summary>303 See Other: after a form post, the browser loads the page with a GET.</summary>
    private static void RedirectTo(HttpContext context, string url)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = url;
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

        int? page = ReadPage(context, options);
        if (!page.HasValue)
        {
            await WriteTextAsync(context, StatusCodes.Status400BadRequest, "The page must be a positive number.").ConfigureAwait(false);
            return;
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
            Offset = (page.Value - 1) * options.PageSize,
            Limit = options.PageSize + 1,
        };
        IReadOnlyList<JobRecord> jobs = await storage.ListJobsAsync(jobQuery, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<JobCount> counts = await storage.CountJobsAsync(cancellationToken).ConfigureAwait(false);

        bool hasNextPage = jobs.Count > options.PageSize;
        List<JobRecord> shown = jobs.Take(options.PageSize).ToList();
        JobListData data = new JobListData(jobQuery, shown, counts, page.Value, hasNextPage);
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

    private static async Task BatchesAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        int? page = ReadPage(context, options);
        if (!page.HasValue)
        {
            await WriteTextAsync(context, StatusCodes.Status400BadRequest, "The page must be a positive number.").ConfigureAwait(false);
            return;
        }

        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();

        // One batch more than a page shows whether an older page exists.
        BatchQuery batchQuery = new BatchQuery { Offset = (page.Value - 1) * options.PageSize, Limit = options.PageSize + 1 };
        IReadOnlyList<BatchRecord> batches = await storage.ListBatchesAsync(batchQuery, context.RequestAborted).ConfigureAwait(false);

        bool hasNextPage = batches.Count > options.PageSize;
        List<BatchRecord> shown = batches.Take(options.PageSize).ToList();
        BatchListData data = new BatchListData(shown, page.Value, hasNextPage);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Batches(data)).ConfigureAwait(false);
    }

    private static async Task BatchAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        string batchId = (string)context.Request.RouteValues["id"]!;
        int? page = ReadPage(context, options);
        if (!page.HasValue)
        {
            await WriteTextAsync(context, StatusCodes.Status400BadRequest, "The page must be a positive number.").ConfigureAwait(false);
            return;
        }

        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        CancellationToken cancellationToken = context.RequestAborted;

        BatchRecord? batch = await storage.GetBatchAsync(batchId, cancellationToken).ConfigureAwait(false);
        if (batch is null)
        {
            await WriteTextAsync(context, StatusCodes.Status404NotFound, "No batch has this id.").ConfigureAwait(false);
            return;
        }

        JobQuery jobQuery = new JobQuery { BatchId = batchId, Offset = (page.Value - 1) * options.PageSize, Limit = options.PageSize + 1 };
        IReadOnlyList<JobRecord> jobs = await storage.ListJobsAsync(jobQuery, cancellationToken).ConfigureAwait(false);

        bool hasNextPage = jobs.Count > options.PageSize;
        List<JobRecord> shown = jobs.Take(options.PageSize).ToList();
        BatchDetailData data = new BatchDetailData(batch, shown, page.Value, hasNextPage);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Batch(data)).ConfigureAwait(false);
    }

    /// <summary>
    /// The page number in the query string: 1 when there is none, null when it is not a positive number or
    /// its offset does not fit an int.
    /// </summary>
    private static int? ReadPage(HttpContext context, KairoDashboardOptions options)
    {
        string? pageText = context.Request.Query["page"];
        if (string.IsNullOrEmpty(pageText))
        {
            return 1;
        }

        bool isNumber = int.TryParse(pageText, NumberStyles.None, CultureInfo.InvariantCulture, out int page);
        if (!isNumber || page < 1)
        {
            return null;
        }

        long offset = ((long)page - 1) * options.PageSize;
        if (offset > int.MaxValue)
        {
            return null;
        }

        return page;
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
