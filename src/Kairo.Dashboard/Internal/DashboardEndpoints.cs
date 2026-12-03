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

    // The overview shows the busiest queues, and the newest jobs of each state in them.
    private const int MaxQueueCards = 8;
    private const int JobsPerSection = 4;

    public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, string routePrefix, KairoDashboardOptions options)
    {
        RouteGroupBuilder group = endpoints.MapGroup(routePrefix);
        group.MapGet("/", Guard(options, routePrefix, OverviewAsync));
        group.MapGet("/jobs", Guard(options, routePrefix, JobsAsync));
        group.MapGet("/jobs/{id}", Guard(options, routePrefix, JobAsync));
        group.MapGet("/batches", Guard(options, routePrefix, BatchesAsync));
        group.MapGet("/batches/{id}", Guard(options, routePrefix, BatchAsync));
        group.MapGet("/recurring", Guard(options, routePrefix, RecurringAsync));
        group.MapGet("/servers", Guard(options, routePrefix, ServersAsync));
        group.MapGet("/search", Guard(options, routePrefix, SearchAsync));
        group.MapGet("/prefs/sidebar", Guard(options, routePrefix, ToggleSidebarAsync));
        group.MapGet("/prefs/theme", Guard(options, routePrefix, NextThemeAsync));

        if (options.Accounts is not null)
        {
            group.MapGet("/login", Guard(options, routePrefix, Access.Public, LoginPageAsync));
            group.MapPost("/login", GuardForm(options, routePrefix, Access.Public, LoginAsync));
            group.MapPost("/logout", GuardForm(options, routePrefix, Access.SignedIn, LogoutAsync));
            group.MapGet("/account", Guard(options, routePrefix, AccountAsync));
            group.MapGet("/account/password", Guard(options, routePrefix, PasswordAsync));
            group.MapPost("/account/password", GuardForm(options, routePrefix, Access.SignedIn, ChangePasswordAsync));
            group.MapGet("/users", Guard(options, routePrefix, Access.Admin, UsersAsync));
            group.MapPost("/users", GuardForm(options, routePrefix, Access.Admin, CreateUserAsync));
            group.MapPost("/users/{name}/{change}", GuardForm(options, routePrefix, Access.Admin, ChangeUserAsync));
        }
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

    /// <summary>Who may open a page: anyone (the sign-in page), a signed-in viewer, or an admin. Without accounts, anyone.</summary>
    private enum Access
    {
        Public,
        SignedIn,
        Admin,
    }

    private static RequestDelegate Guard(KairoDashboardOptions options, string routePrefix, Func<HttpContext, DashboardPages, KairoDashboardOptions, Task> handler)
    {
        return Guard(options, routePrefix, Access.SignedIn, handler);
    }

    private static RequestDelegate Guard(KairoDashboardOptions options, string routePrefix, Access access, Func<HttpContext, DashboardPages, KairoDashboardOptions, Task> handler)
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

            string basePath = BasePath(context, routePrefix);
            string currentUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;

            UserRecord? viewer = null;
            if (options.Accounts is not null && access != Access.Public)
            {
                TimeProvider timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
                viewer = await DashboardAccounts.ReadSessionAsync(context, timeProvider.GetUtcNow()).ConfigureAwait(false);
                if (viewer is null)
                {
                    await RefuseSignedOutAsync(context, basePath, currentUrl).ConfigureAwait(false);
                    return;
                }

                if (access == Access.Admin && viewer.Role != UserRole.Admin)
                {
                    await WriteTextAsync(context, StatusCodes.Status403Forbidden, "Only an admin can do this.").ConfigureAwait(false);
                    return;
                }
            }

            DashboardPages pages = new DashboardPages(options, basePath, DashboardPreferences.Read(context.Request), currentUrl, viewer);
            await handler(context, pages, options).ConfigureAwait(false);
        };
    }

    /// <summary>
    /// The checks of every page, then, for an action on jobs, the read-only option and the origin of the request.
    /// With accounts, only admins run actions.
    /// </summary>
    private static RequestDelegate GuardAction(KairoDashboardOptions options, string routePrefix, Func<HttpContext, DashboardPages, KairoDashboardOptions, Task> handler)
    {
        return GuardForm(options, routePrefix, Access.Admin, async (context, pages, guardedOptions) =>
        {
            if (guardedOptions.ReadOnly)
            {
                await WriteTextAsync(context, StatusCodes.Status403Forbidden, "The Kairo dashboard is read-only.").ConfigureAwait(false);
                return;
            }

            await handler(context, pages, guardedOptions).ConfigureAwait(false);
        });
    }

    /// <summary>The checks of every page, then the origin of the request: a form posted from another site is refused.</summary>
    private static RequestDelegate GuardForm(KairoDashboardOptions options, string routePrefix, Access access, Func<HttpContext, DashboardPages, KairoDashboardOptions, Task> handler)
    {
        return Guard(options, routePrefix, access, async (context, pages, guardedOptions) =>
        {
            if (!IsSameOrigin(context))
            {
                await WriteTextAsync(context, StatusCodes.Status403Forbidden, "The request does not come from a dashboard page, so it is refused.").ConfigureAwait(false);
                return;
            }

            await handler(context, pages, guardedOptions).ConfigureAwait(false);
        });
    }

    /// <summary>A page asks to sign in first; a form gets 403, since a redirect would lose what it sent.</summary>
    private static Task RefuseSignedOutAsync(HttpContext context, string basePath, string currentUrl)
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            RedirectTo(context, basePath + "/login?r=" + Uri.EscapeDataString(currentUrl));
            return Task.CompletedTask;
        }

        return WriteTextAsync(context, StatusCodes.Status403Forbidden, "Sign in to the dashboard first.");
    }

    private static async Task LoginPageAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        DashboardAccountOptions accounts = options.Accounts!;
        IUserStorage users = DashboardAccounts.GetStorage(context.RequestServices);
        TimeProvider timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
        await DashboardAccounts.EnsureInitialAdminAsync(users, accounts, timeProvider.GetUtcNow(), context.RequestAborted).ConfigureAwait(false);

        bool hasAccounts = (await users.ListUsersAsync(context.RequestAborted).ConfigureAwait(false)).Count > 0;
        string? returnUrl = context.Request.Query["r"];
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Login(returnUrl, hasFailed: false, hasAccounts)).ConfigureAwait(false);
    }

    private static async Task LoginAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        DashboardAccountOptions accounts = options.Accounts!;
        IFormCollection form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        string userName = form["userName"].ToString();
        string password = form["password"].ToString();
        string returnUrl = form["r"].ToString();

        IUserStorage users = DashboardAccounts.GetStorage(context.RequestServices);
        TimeProvider timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
        DateTimeOffset now = timeProvider.GetUtcNow();
        await DashboardAccounts.EnsureInitialAdminAsync(users, accounts, now, context.RequestAborted).ConfigureAwait(false);

        UserRecord? user = await DashboardAccounts.SignInAsync(users, userName, password, now, context.RequestAborted).ConfigureAwait(false);
        if (user is null)
        {
            await WriteHtmlAsync(context, StatusCodes.Status400BadRequest, pages.Login(returnUrl, hasFailed: true, hasAccounts: true)).ConfigureAwait(false);
            return;
        }

        DashboardAccounts.WriteSession(context, pages.BasePath, user, accounts, now);
        RedirectTo(context, ReturnUrl(returnUrl, pages));
    }

    private static Task LogoutAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        DashboardAccounts.ClearSession(context, pages.BasePath);
        RedirectTo(context, pages.BasePath + "/login");
        return Task.CompletedTask;
    }

    private static async Task AccountAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Account(shell)).ConfigureAwait(false);
    }

    private static async Task PasswordAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.ChangePassword(shell, ReadMessage(context))).ConfigureAwait(false);
    }

    private static async Task ChangePasswordAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        IFormCollection form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        IUserStorage users = DashboardAccounts.GetStorage(context.RequestServices);
        PasswordChange change = await DashboardAccounts.ChangeOwnPasswordAsync(
            users,
            pages.Viewer!,
            form["currentPassword"].ToString(),
            form["newPassword"].ToString(),
            form["confirmPassword"].ToString(),
            context.RequestAborted).ConfigureAwait(false);

        // The stamp changed, which ended every session of the account; this one goes on with a new cookie.
        if (change.User is not null)
        {
            TimeProvider timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
            DashboardAccounts.WriteSession(context, pages.BasePath, change.User, options.Accounts!, timeProvider.GetUtcNow());
        }

        RedirectTo(context, WithMessage(pages.PasswordUrl, change.Message));
    }

    private static async Task UsersAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        int? page = ReadPage(context, options);
        if (!page.HasValue)
        {
            await WriteTextAsync(context, StatusCodes.Status400BadRequest, "The page must be a positive number.").ConfigureAwait(false);
            return;
        }

        IUserStorage users = DashboardAccounts.GetStorage(context.RequestServices);
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        IReadOnlyList<UserRecord> all = await users.ListUsersAsync(context.RequestAborted).ConfigureAwait(false);

        List<UserRecord> shown = PageOf(all, page.Value, options.PageSize);
        bool hasNextPage = all.Count > page.Value * options.PageSize;
        UsersData data = new UsersData(shell, shown, all.Count, page.Value, hasNextPage, ReadMessage(context));
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Users(data)).ConfigureAwait(false);
    }

    private static async Task CreateUserAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        IFormCollection form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        UserRole role = UserRole.Viewer;
        if (string.Equals(form["role"].ToString(), nameof(UserRole.Admin), StringComparison.Ordinal))
        {
            role = UserRole.Admin;
        }

        IUserStorage users = DashboardAccounts.GetStorage(context.RequestServices);
        TimeProvider timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
        AccountMessage message = await DashboardAccounts.CreateUserAsync(
            users,
            form["userName"].ToString(),
            form["password"].ToString(),
            role,
            timeProvider.GetUtcNow(),
            context.RequestAborted).ConfigureAwait(false);

        RedirectTo(context, WithMessage(pages.UsersUrl, message));
    }

    /// <summary>The changes an admin makes to another account: role, status, password, or deleting it.</summary>
    private static async Task ChangeUserAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        string name = (string)context.Request.RouteValues["name"]!;
        string change = (string)context.Request.RouteValues["change"]!;
        IUserStorage users = DashboardAccounts.GetStorage(context.RequestServices);
        UserRecord actor = pages.Viewer!;
        CancellationToken cancellationToken = context.RequestAborted;

        AccountMessage message;
        if (change == "admin" || change == "viewer")
        {
            UserRole role = change == "admin" ? UserRole.Admin : UserRole.Viewer;
            message = await DashboardAccounts.SetRoleAsync(users, actor, name, role, cancellationToken).ConfigureAwait(false);
        }
        else if (change == "disable" || change == "enable")
        {
            message = await DashboardAccounts.SetDisabledAsync(users, actor, name, change == "disable", cancellationToken).ConfigureAwait(false);
        }
        else if (change == "password")
        {
            IFormCollection form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            message = await DashboardAccounts.ResetPasswordAsync(users, actor, name, form["password"].ToString(), cancellationToken).ConfigureAwait(false);
        }
        else if (change == "delete")
        {
            message = await DashboardAccounts.DeleteAsync(users, actor, name, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await WriteTextAsync(context, StatusCodes.Status404NotFound, "Unknown account change.").ConfigureAwait(false);
            return;
        }

        RedirectTo(context, WithMessage(pages.UsersUrl, message));
    }

    private static AccountMessage ReadMessage(HttpContext context)
    {
        string? text = context.Request.Query["m"];
        if (!string.IsNullOrEmpty(text) && Enum.TryParse(text, ignoreCase: false, out AccountMessage message) && Enum.IsDefined(message))
        {
            return message;
        }

        return AccountMessage.None;
    }

    private static string WithMessage(string url, AccountMessage message)
    {
        return url + "?m=" + message.ToString();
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

        RedirectTo(context, pages.RecurringUrl);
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

    /// <summary>What every page shows around its content: the counts in the sidebar, and the time.</summary>
    private static async Task<ShellData> LoadShellAsync(HttpContext context)
    {
        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        TimeProvider timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
        CancellationToken cancellationToken = context.RequestAborted;

        IReadOnlyList<JobCount> counts = await storage.CountJobsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ServerRecord> servers = await storage.GetServersAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<RecurringJobRecord> recurringJobs = await storage.GetRecurringJobsAsync(cancellationToken).ConfigureAwait(false);
        return new ShellData(counts, servers.Count, recurringJobs.Count, timeProvider.GetUtcNow());
    }

    private static async Task OverviewAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        CancellationToken cancellationToken = context.RequestAborted;
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);

        List<QueueCard> cards = new List<QueueCard>();
        foreach (string queue in BusiestQueues(shell.Counts))
        {
            List<QueueSection> sections = new List<QueueSection>();
            foreach (JobState state in DashboardPages.StatesInOrder)
            {
                long count = CountOf(shell.Counts, queue, state);
                if (count == 0)
                {
                    continue;
                }

                JobQuery sectionQuery = new JobQuery { State = state, Queue = queue, Limit = JobsPerSection };
                IReadOnlyList<JobRecord> jobs = await storage.ListJobsAsync(sectionQuery, cancellationToken).ConfigureAwait(false);
                sections.Add(new QueueSection(state, count, jobs));
            }

            cards.Add(new QueueCard(queue, TotalOf(shell.Counts, queue), sections));
        }

        OverviewData data = new OverviewData(shell, cards);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Overview(data)).ConfigureAwait(false);
    }

    /// <summary>The queues with the most jobs, up to <see cref="MaxQueueCards"/>, then by name.</summary>
    private static List<string> BusiestQueues(IReadOnlyList<JobCount> counts)
    {
        List<string> queues = counts.Select(count => count.Queue).Distinct(StringComparer.Ordinal).ToList();
        queues.Sort((first, second) =>
        {
            int byTotal = TotalOf(counts, second).CompareTo(TotalOf(counts, first));
            if (byTotal != 0)
            {
                return byTotal;
            }

            return string.CompareOrdinal(first, second);
        });

        return queues.Take(MaxQueueCards).ToList();
    }

    private static long TotalOf(IReadOnlyList<JobCount> counts, string queue)
    {
        return counts.Where(count => count.Queue == queue).Sum(count => count.Count);
    }

    private static long CountOf(IReadOnlyList<JobCount> counts, string queue, JobState state)
    {
        return counts.Where(count => count.Queue == queue && count.State == state).Sum(count => count.Count);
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
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);

        // One job more than a page shows whether an older page exists.
        JobQuery jobQuery = new JobQuery
        {
            State = state,
            Queue = queue,
            Offset = (page.Value - 1) * options.PageSize,
            Limit = options.PageSize + 1,
        };
        IReadOnlyList<JobRecord> jobs = await storage.ListJobsAsync(jobQuery, context.RequestAborted).ConfigureAwait(false);

        bool hasNextPage = jobs.Count > options.PageSize;
        List<JobRecord> shown = jobs.Take(options.PageSize).ToList();
        JobListData data = new JobListData(shell, jobQuery, shown, page.Value, hasNextPage);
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

        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        IReadOnlyList<JobHistoryEntry> history = await storage.GetHistoryAsync(jobId, cancellationToken).ConfigureAwait(false);
        JobQuery continuationsQuery = new JobQuery { ParentJobId = jobId, Limit = MaxContinuationsShown };
        IReadOnlyList<JobRecord> continuations = await storage.ListJobsAsync(continuationsQuery, cancellationToken).ConfigureAwait(false);

        JobDetailData data = new JobDetailData(shell, job, history, continuations);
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
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);

        // One batch more than a page shows whether an older page exists.
        BatchQuery batchQuery = new BatchQuery { Offset = (page.Value - 1) * options.PageSize, Limit = options.PageSize + 1 };
        IReadOnlyList<BatchRecord> batches = await storage.ListBatchesAsync(batchQuery, context.RequestAborted).ConfigureAwait(false);

        bool hasNextPage = batches.Count > options.PageSize;
        List<BatchRecord> shown = batches.Take(options.PageSize).ToList();
        BatchListData data = new BatchListData(shell, shown, page.Value, hasNextPage);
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

        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        JobQuery jobQuery = new JobQuery { BatchId = batchId, Offset = (page.Value - 1) * options.PageSize, Limit = options.PageSize + 1 };
        IReadOnlyList<JobRecord> jobs = await storage.ListJobsAsync(jobQuery, cancellationToken).ConfigureAwait(false);

        bool hasNextPage = jobs.Count > options.PageSize;
        List<JobRecord> shown = jobs.Take(options.PageSize).ToList();
        BatchDetailData data = new BatchDetailData(shell, batch, shown, page.Value, hasNextPage);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Batch(data)).ConfigureAwait(false);
    }

    private static async Task RecurringAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        int? page = ReadPage(context, options);
        if (!page.HasValue)
        {
            await WriteTextAsync(context, StatusCodes.Status400BadRequest, "The page must be a positive number.").ConfigureAwait(false);
            return;
        }

        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        IReadOnlyList<RecurringJobRecord> recurringJobs = await storage.GetRecurringJobsAsync(context.RequestAborted).ConfigureAwait(false);

        // The storage returns every recurring job; there are few, so the page is cut here.
        List<RecurringJobRecord> shown = PageOf(recurringJobs, page.Value, options.PageSize);
        bool hasNextPage = recurringJobs.Count > page.Value * options.PageSize;
        RecurringData data = new RecurringData(shell, shown, page.Value, hasNextPage);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Recurring(data)).ConfigureAwait(false);
    }

    private static async Task ServersAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        int? page = ReadPage(context, options);
        if (!page.HasValue)
        {
            await WriteTextAsync(context, StatusCodes.Status400BadRequest, "The page must be a positive number.").ConfigureAwait(false);
            return;
        }

        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        CancellationToken cancellationToken = context.RequestAborted;
        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        IReadOnlyList<ServerRecord> servers = await storage.GetServersAsync(cancellationToken).ConfigureAwait(false);

        HashSet<string> leaderIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string application in servers.Select(server => server.ApplicationName).Distinct(StringComparer.Ordinal))
        {
            string? leader = await storage.GetLockOwnerAsync(KairoLocks.Leader(application), shell.Now, cancellationToken).ConfigureAwait(false);
            if (leader is not null)
            {
                leaderIds.Add(leader);
            }
        }

        List<ServerRecord> shown = PageOf(servers, page.Value, options.PageSize);
        bool hasNextPage = servers.Count > page.Value * options.PageSize;
        ServersData data = new ServersData(shell, shown, leaderIds, page.Value, hasNextPage);
        await WriteHtmlAsync(context, StatusCodes.Status200OK, pages.Servers(data)).ConfigureAwait(false);
    }

    /// <summary>Opens the job or the batch with the id from the search box.</summary>
    private static async Task SearchAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        string? id = context.Request.Query["q"];
        if (string.IsNullOrWhiteSpace(id))
        {
            RedirectTo(context, pages.OverviewUrl);
            return;
        }

        id = id.Trim();
        IJobStorage storage = context.RequestServices.GetRequiredService<IJobStorage>();
        CancellationToken cancellationToken = context.RequestAborted;

        if (await storage.GetAsync(id, cancellationToken).ConfigureAwait(false) is not null)
        {
            RedirectTo(context, pages.JobUrl(id));
            return;
        }

        if (await storage.GetBatchAsync(id, cancellationToken).ConfigureAwait(false) is not null)
        {
            RedirectTo(context, pages.BatchUrl(id, page: 1));
            return;
        }

        ShellData shell = await LoadShellAsync(context).ConfigureAwait(false);
        await WriteHtmlAsync(context, StatusCodes.Status404NotFound, pages.NotFound(shell, id)).ConfigureAwait(false);
    }

    private static Task ToggleSidebarAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        DashboardPreferences current = DashboardPreferences.Read(context.Request);
        DashboardPreferences changed = current with { IsSidebarCollapsed = !current.IsSidebarCollapsed };
        changed.Write(context, pages.BasePath);
        RedirectTo(context, ReturnUrl(context.Request.Query["r"], pages));
        return Task.CompletedTask;
    }

    private static Task NextThemeAsync(HttpContext context, DashboardPages pages, KairoDashboardOptions options)
    {
        DashboardPreferences current = DashboardPreferences.Read(context.Request);
        DashboardPreferences changed = current with { Theme = DashboardPreferences.Next(current.Theme) };
        changed.Write(context, pages.BasePath);
        RedirectTo(context, ReturnUrl(context.Request.Query["r"], pages));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The page to go back to after a preference changed: the "r" value when it is a path of this dashboard, otherwise
    /// the overview. Anything else, such as another site, is refused, so the link cannot send a viewer away.
    /// </summary>
    private static string ReturnUrl(string? returnUrl, DashboardPages pages)
    {
        if (string.IsNullOrEmpty(returnUrl))
        {
            return pages.OverviewUrl;
        }

        bool isLocalPath = returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal) && !returnUrl.Contains('\\', StringComparison.Ordinal);
        bool isInDashboard = returnUrl.StartsWith(pages.BasePath + "/", StringComparison.Ordinal)
            || string.Equals(returnUrl, pages.BasePath, StringComparison.Ordinal);
        if (!isLocalPath || !isInDashboard)
        {
            return pages.OverviewUrl;
        }

        return returnUrl;
    }

    /// <summary>One page of a list that is read whole from storage.</summary>
    private static List<T> PageOf<T>(IReadOnlyList<T> items, int page, int pageSize)
    {
        return items.Skip((page - 1) * pageSize).Take(pageSize).ToList();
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
