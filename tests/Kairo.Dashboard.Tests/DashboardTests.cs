using System.Globalization;
using System.Net;
using System.Security.Claims;
using Kairo.Storage;
using Kairo.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kairo.Dashboard.Tests;

/// <summary>
/// The dashboard served by a test server. A real Kairo server runs, so it is listed with its
/// leadership, but it only works on "server-queue"; the jobs that the tests store elsewhere stay as they are.
/// </summary>
public sealed class DashboardTests : IAsyncDisposable
{
    private static readonly DateTimeOffset s_now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryJobStorage _storage = new InMemoryJobStorage();
    private WebApplication? _app;

    [Fact]
    public async Task Overview_ShowsCountsAndACardPerQueue_WithItsNewestJobsByState()
    {
        await SeedAsync();
        await StartAsync();

        Page page = await GetAsync("/kairo/");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<title>Overview - Kairo</title>", page.Body, StringComparison.Ordinal);
        Assert.Contains("Dead-lettered", page.Body, StringComparison.Ordinal);
        Assert.Contains("emails", page.Body, StringComparison.Ordinal);
        Assert.Contains("reports", page.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/kairo/jobs/failed-email\"", page.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/kairo/jobs/monthly-report\"", page.Body, StringComparison.Ordinal);
        Assert.Contains("<meta http-equiv=\"refresh\" content=\"10\">", page.Body, StringComparison.Ordinal);

        // A section of a queue card links to the job list of its queue and state.
        Assert.Contains("href=\"/kairo/jobs?state=DeadLettered&amp;queue=emails\"", page.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Servers_ShowsTheServersAndTheLeader()
    {
        await StartAsync();

        Page page = await GetAsync("/kairo/servers");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("dashboard-test-server", page.Body, StringComparison.Ordinal);
        Assert.Contains("<span>Leader</span>", page.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recurring_ShowsTheSchedules()
    {
        await SeedAsync();
        await StartAsync();

        Page page = await GetAsync("/kairo/recurring");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("nightly-report", page.Body, StringComparison.Ordinal);
        Assert.Contains("0 2 * * *", page.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_OpensTheJobOrTheBatch_OrSaysThatNothingHasTheId()
    {
        await SeedAsync();
        BatchRecord batch = new BatchRecord { Id = "found-batch", CreatedAt = s_now, JobCount = 1 };
        await _storage.CreateBatchAsync(batch, new[] { NewJob("found-batch-job", "found") with { BatchId = "found-batch" } }, CancellationToken.None);
        await StartAsync();

        Page job = await GetAsync("/kairo/search?q=+failed-email+");
        Assert.Equal(HttpStatusCode.SeeOther, job.Status);
        Assert.Equal("/kairo/jobs/failed-email", job.Headers.Location.ToString());

        Page batchPage = await GetAsync("/kairo/search?q=found-batch");
        Assert.Equal("/kairo/batches/found-batch", batchPage.Headers.Location.ToString());

        Page missing = await GetAsync("/kairo/search?q=%3Cb%3Enothing%3C%2Fb%3E");
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Contains("&lt;b&gt;nothing&lt;/b&gt;", missing.Body, StringComparison.Ordinal);

        Page empty = await GetAsync("/kairo/search?q=");
        Assert.Equal("/kairo/", empty.Headers.Location.ToString());
    }

    [Fact]
    public async Task Overview_IsServed_WithAndWithoutATrailingSlash()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/kairo")).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/kairo/")).Status);
    }

    [Fact]
    public async Task Jobs_FiltersByStateAndQueue()
    {
        await SeedAsync();
        await StartAsync();

        Page deadLettered = await GetAsync("/kairo/jobs?state=DeadLettered");
        Assert.Contains("failed-email", deadLettered.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("sent-email", deadLettered.Body, StringComparison.Ordinal);
        Assert.Contains("SMTP timeout", deadLettered.Body, StringComparison.Ordinal);

        Page reports = await GetAsync("/kairo/jobs?queue=reports");
        Assert.Contains("monthly-report", reports.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("failed-email", reports.Body, StringComparison.Ordinal);

        // State names are not case-sensitive.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/kairo/jobs?state=succeeded")).Status);
    }

    [Theory]
    [InlineData("/kairo/jobs?state=Exploded")]
    [InlineData("/kairo/jobs?state=42")]
    [InlineData("/kairo/jobs?page=0")]
    [InlineData("/kairo/jobs?page=abc")]
    [InlineData("/kairo/jobs?page=99999999999")]
    public async Task Jobs_WithABadQuery_IsABadRequest(string url)
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(url)).Status);
    }

    [Fact]
    public async Task Jobs_ArePaged_NewestFirst()
    {
        for (int i = 0; i < 5; i++)
        {
            await _storage.CreateAsync(NewJob("paged-" + i, "paged") with { CreatedAt = s_now.AddMinutes(i) }, CancellationToken.None);
        }

        await StartAsync(options => options.PageSize = 2);

        Page first = await GetAsync("/kairo/jobs?queue=paged");
        Assert.Contains("paged-4", first.Body, StringComparison.Ordinal);
        Assert.Contains("paged-3", first.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("paged-2", first.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/kairo/jobs?queue=paged&amp;page=2\" rel=\"next\"", first.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("rel=\"prev\"", first.Body, StringComparison.Ordinal);
        Assert.Contains("Page 1</span>", first.Body, StringComparison.Ordinal);

        Page last = await GetAsync("/kairo/jobs?queue=paged&page=3");
        Assert.Contains("paged-0", last.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/kairo/jobs?queue=paged&amp;page=2\" rel=\"prev\"", last.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("rel=\"next\"", last.Body, StringComparison.Ordinal);
        Assert.Contains("Page 3</span>", last.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lists_ShowTenRowsAPage_ByDefault_AndNoPagerWhenAllFit()
    {
        for (int i = 0; i < 12; i++)
        {
            await _storage.CreateAsync(NewJob("many-" + i.ToString("D2", CultureInfo.InvariantCulture), "many") with { CreatedAt = s_now.AddMinutes(i) }, CancellationToken.None);
        }

        await StartAsync();

        Page first = await GetAsync("/kairo/jobs?queue=many");
        Assert.Contains("many-11", first.Body, StringComparison.Ordinal);
        Assert.Contains("many-02", first.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("many-01", first.Body, StringComparison.Ordinal);
        Assert.Contains("rel=\"next\"", first.Body, StringComparison.Ordinal);

        Assert.Contains("<span class=\"list-total\">1&#8211;10 of 12</span>", first.Body, StringComparison.Ordinal);

        Page second = await GetAsync("/kairo/jobs?queue=many&page=2");
        Assert.Contains("many-00", second.Body, StringComparison.Ordinal);
        Assert.Contains("<span class=\"list-total\">11&#8211;12 of 12</span>", second.Body, StringComparison.Ordinal);

        // A filter counts only its own jobs.
        Page succeeded = await GetAsync("/kairo/jobs?state=Succeeded&queue=many");
        Assert.Contains("Succeeded jobs", succeeded.Body, StringComparison.Ordinal);
        Assert.Contains("<span class=\"list-total\">No records</span>", succeeded.Body, StringComparison.Ordinal);

        Page servers = await GetAsync("/kairo/servers");
        Assert.DoesNotContain("class=\"pager\"", servers.Body, StringComparison.Ordinal);
        Assert.Contains("<span class=\"list-total\">1&#8211;1 of 1</span>", servers.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BatchList_WithoutACount_ShowsMoreThan_UntilTheLastPage()
    {
        for (int i = 0; i < 3; i++)
        {
            string batchId = "batch-" + i.ToString(CultureInfo.InvariantCulture);
            BatchRecord batch = new BatchRecord { Id = batchId, CreatedAt = s_now.AddMinutes(i), JobCount = 1 };
            await _storage.CreateBatchAsync(batch, new[] { NewJob(batchId + "-job", "batches") with { BatchId = batchId } }, CancellationToken.None);
        }

        await StartAsync(options => options.PageSize = 2);

        Assert.Contains("<span class=\"list-total\">1&#8211;2 of more than 2</span>", (await GetAsync("/kairo/batches")).Body, StringComparison.Ordinal);
        Assert.Contains("<span class=\"list-total\">3&#8211;3 of 3</span>", (await GetAsync("/kairo/batches?page=2")).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Job_ShowsItsFieldsErrorHistoryAndContinuations()
    {
        await SeedAsync();
        await StartAsync();

        Page failed = await GetAsync("/kairo/jobs/failed-email");
        Assert.Equal(HttpStatusCode.OK, failed.Status);
        Assert.Contains("System.TimeoutException", failed.Body, StringComparison.Ordinal);
        Assert.Contains("at Mailer.SendAsync()", failed.Body, StringComparison.Ordinal);
        Assert.Contains("Attempt 1 of 1 failed.", failed.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/kairo/jobs/alert-on-failure\"", failed.Body, StringComparison.Ordinal);

        Page continuation = await GetAsync("/kairo/jobs/alert-on-failure");
        Assert.Contains("href=\"/kairo/jobs/failed-email\"", continuation.Body, StringComparison.Ordinal);
        Assert.Contains("when it is dead-lettered", continuation.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batches_AreListedWithTheirCounts_AndEachBatchShowsItsJobs()
    {
        BatchRecord batch = new BatchRecord { Id = "import", CreatedAt = s_now, JobCount = 2 };
        await _storage.CreateBatchAsync(batch, new[] { NewJob("import-1", "import-1") with { BatchId = "import" }, NewJob("import-2", "import-2") with { BatchId = "import" } }, CancellationToken.None);
        await SucceedAsync("import-1", "import-1");
        JobRecord report = NewJob("import-report", "reports") with { State = JobState.Awaiting, ParentBatchId = "import", ContinueWhen = ContinueWhen.Succeeded };
        await _storage.CreateAsync(report, CancellationToken.None);
        await StartAsync();

        Page list = await GetAsync("/kairo/batches");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Contains("href=\"/kairo/batches/import\"", list.Body, StringComparison.Ordinal);
        Assert.Contains("Running", list.Body, StringComparison.Ordinal);

        Page detail = await GetAsync("/kairo/batches/import");
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        Assert.Contains("href=\"/kairo/jobs/import-1\"", detail.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/kairo/jobs/import-2\"", detail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("import-report", detail.Body, StringComparison.Ordinal);

        Page member = await GetAsync("/kairo/jobs/import-1");
        Assert.Contains("href=\"/kairo/batches/import\"", member.Body, StringComparison.Ordinal);

        Page continuation = await GetAsync("/kairo/jobs/import-report");
        Assert.Contains("href=\"/kairo/batches/import\"", continuation.Body, StringComparison.Ordinal);
        Assert.Contains("when it succeeds, every job", continuation.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_ThatDoesNotExist_IsNotFound_AndABadPageIsABadRequest()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync("/kairo/batches/missing")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync("/kairo/batches?page=0")).Status);
    }

    [Fact]
    public async Task LongErrors_AreShortened_WithAnEllipsis()
    {
        await _storage.CreateAsync(NewJob("long-error", "long"), CancellationToken.None);
        await FailAsync("long-error", "long", new string('x', 130));
        await StartAsync();

        Page jobs = await GetAsync("/kairo/jobs?queue=long");

        // HtmlEncoder writes the ellipsis as a character reference.
        Assert.Contains(new string('x', 120) + "&#x2026;<", jobs.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SidebarButton_CollapsesTheSidebar_AndComesBackToThePage()
    {
        await StartAsync();

        Page page = await GetAsync("/kairo/jobs");
        Assert.Contains("href=\"/kairo/prefs/sidebar?r=%2Fkairo%2Fjobs\"", page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"collapsed\"", page.Body, StringComparison.Ordinal);

        Page toggled = await GetAsync("/kairo/prefs/sidebar?r=%2Fkairo%2Fjobs%3Fstate%3DSucceeded");
        Assert.Equal(HttpStatusCode.SeeOther, toggled.Status);
        Assert.Equal("/kairo/jobs?state=Succeeded", toggled.Headers.Location.ToString());
        string cookies = toggled.Headers.SetCookie.ToString();
        Assert.Contains("kairo_sidebar=collapsed", cookies, StringComparison.Ordinal);
        Assert.Contains("path=/kairo", cookies, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookies, StringComparison.OrdinalIgnoreCase);

        Page collapsed = await GetWithCookieAsync("/kairo/jobs", "kairo_sidebar=collapsed");
        Assert.Contains("<html lang=\"en\" class=\"collapsed\">", collapsed.Body, StringComparison.Ordinal);
        Assert.Contains("Expand the sidebar", collapsed.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThemeButton_GoesFromSystem_ToLight_ToDark_AndBack()
    {
        await StartAsync();

        Assert.Contains("<html lang=\"en\">", (await GetAsync("/kairo/")).Body, StringComparison.Ordinal);
        Assert.Contains("kairo_theme=light", (await GetAsync("/kairo/prefs/theme")).Headers.SetCookie.ToString(), StringComparison.Ordinal);
        Assert.Contains("kairo_theme=dark", (await GetWithCookieAsync("/kairo/prefs/theme", "kairo_theme=light")).Headers.SetCookie.ToString(), StringComparison.Ordinal);
        Assert.Contains("kairo_theme=system", (await GetWithCookieAsync("/kairo/prefs/theme", "kairo_theme=dark")).Headers.SetCookie.ToString(), StringComparison.Ordinal);

        Assert.Contains("<html lang=\"en\" data-theme=\"dark\">", (await GetWithCookieAsync("/kairo/", "kairo_theme=dark")).Body, StringComparison.Ordinal);
        Assert.Contains("<html lang=\"en\" data-theme=\"light\" class=\"collapsed\">", (await GetWithCookieAsync("/kairo/", "kairo_theme=light; kairo_sidebar=collapsed")).Body, StringComparison.Ordinal);
        Assert.Contains("<html lang=\"en\">", (await GetWithCookieAsync("/kairo/", "kairo_theme=<b>")).Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https%3A%2F%2Fevil.example%2F")]
    [InlineData("%2F%2Fevil.example%2F")]
    [InlineData("%2F%5Cevil.example")]
    [InlineData("%2Fother-app%2Fpage")]
    [InlineData("")]
    public async Task PreferenceLinks_OnlyComeBackToDashboardPages(string returnUrl)
    {
        await StartAsync();

        Page page = await GetAsync("/kairo/prefs/sidebar?r=" + returnUrl);

        Assert.Equal(HttpStatusCode.SeeOther, page.Status);
        Assert.Equal("/kairo/", page.Headers.Location.ToString());
    }

    [Fact]
    public async Task Job_ThatDoesNotExist_IsNotFound()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync("/kairo/jobs/missing")).Status);
    }

    [Fact]
    public async Task Payloads_AreHidden_UnlessShowPayloadsIsOn()
    {
        await _storage.CreateAsync(NewJob("with-payload", "emails") with { Payload = "{\"email\":\"a@b.c\"}" }, CancellationToken.None);

        await StartAsync();
        Page hidden = await GetAsync("/kairo/jobs/with-payload");
        Assert.DoesNotContain("a@b.c", hidden.Body, StringComparison.Ordinal);
        Assert.Contains("Hidden", hidden.Body, StringComparison.Ordinal);
        await StopAsync();

        await StartAsync(options => options.ShowPayloads = true);
        Page shown = await GetAsync("/kairo/jobs/with-payload");
        Assert.Contains("a@b.c", shown.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValuesFromStorage_AreHtmlEncoded()
    {
        JobRecord hostile = NewJob("hostile", "<b>queue</b>") with { Payload = "<script>alert(1)</script>" };
        await _storage.CreateAsync(hostile, CancellationToken.None);
        await FailAsync("hostile", "<b>queue</b>", "<img src=x onerror=alert(1)>");

        await StartAsync(options => options.ShowPayloads = true);
        Page job = await GetAsync("/kairo/jobs/hostile");
        Page overview = await GetAsync("/kairo/");

        foreach (string body in new[] { job.Body, overview.Body })
        {
            Assert.DoesNotContain("<script>", body, StringComparison.Ordinal);
            Assert.DoesNotContain("<img", body, StringComparison.Ordinal);
            Assert.DoesNotContain("<b>queue</b>", body, StringComparison.Ordinal);
        }

        Assert.Contains("&lt;script&gt;", job.Body, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;queue&lt;/b&gt;", overview.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoteRequests_AreForbidden_UnlessLocalRequestsOnlyIsOff()
    {
        await StartAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/kairo/", IPAddress.Parse("203.0.113.5"))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/kairo/jobs/missing", remote: null)).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/kairo/", IPAddress.IPv6Loopback)).Status);
        await StopAsync();

        await StartAsync(options => options.LocalRequestsOnly = false);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/kairo/", IPAddress.Parse("203.0.113.5"))).Status);
    }

    [Fact]
    public async Task EveryResponse_HasSecurityHeaders()
    {
        await StartAsync();

        foreach (Page page in new[] { await GetAsync("/kairo/"), await GetAsync("/kairo/jobs/missing"), await GetAsync("/kairo/", IPAddress.Parse("203.0.113.5")) })
        {
            Assert.Contains("default-src 'none'", page.Headers.ContentSecurityPolicy.ToString(), StringComparison.Ordinal);
            Assert.Equal("nosniff", page.Headers.XContentTypeOptions.ToString());
            Assert.Equal("no-store", page.Headers.CacheControl.ToString());
        }
    }

    [Fact]
    public async Task Links_StartWithThePathBaseAndThePrefix()
    {
        await SeedAsync();
        await StartAsync(pathBase: "/admin", routePrefix: "/jobs-dashboard");

        Page page = await GetAsync("/admin/jobs-dashboard/");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("href=\"/admin/jobs-dashboard/jobs?state=DeadLettered\"", page.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeadLetteredJob_CanBeRunAgain_FromItsPage()
    {
        await SeedAsync();
        await StartAsync();

        Page before = await GetAsync("/kairo/jobs/failed-email");
        Assert.Contains("action=\"/kairo/jobs/failed-email/requeue\"", before.Body, StringComparison.Ordinal);

        Page result = await PostFromDashboardAsync("/kairo/jobs/failed-email/requeue");

        Assert.Equal(HttpStatusCode.SeeOther, result.Status);
        Assert.Equal("/kairo/jobs/failed-email", result.Headers.Location.ToString());
        JobRecord? job = await _storage.GetAsync("failed-email", CancellationToken.None);
        Assert.Equal(JobState.Enqueued, job!.State);
        Assert.Equal(0, job.Attempt);
        IReadOnlyList<JobHistoryEntry> history = await _storage.GetHistoryAsync("failed-email", CancellationToken.None);
        Assert.Equal("Requeued from the dashboard.", history[history.Count - 1].Reason);
    }

    [Fact]
    public async Task Requeue_RecordsTheSignedInUser()
    {
        await SeedAsync();
        await StartAsync();
        ClaimsPrincipal alice = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "alice") }, "Test"));

        await PostFromDashboardAsync("/kairo/jobs/failed-email/requeue", alice);

        IReadOnlyList<JobHistoryEntry> history = await _storage.GetHistoryAsync("failed-email", CancellationToken.None);
        Assert.Equal("Requeued from the dashboard by alice.", history[history.Count - 1].Reason);
    }

    [Fact]
    public async Task SucceededJob_CannotBeRunAgain()
    {
        await SeedAsync();
        await StartAsync();

        Page page = await GetAsync("/kairo/jobs/sent-email");
        Assert.DoesNotContain("/requeue", page.Body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Conflict, (await PostFromDashboardAsync("/kairo/jobs/sent-email/requeue")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PostFromDashboardAsync("/kairo/jobs/missing/requeue")).Status);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData("Origin", "http://evil.example")]
    [InlineData("Origin", "null")]
    [InlineData(null, null)]
    public async Task Actions_FromAnotherSite_AreRefused(string? header, string? value)
    {
        await SeedAsync();
        await StartAsync();
        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (header is not null)
        {
            headers[header] = value!;
        }

        Page result = await SendAsync(HttpMethods.Post, "/kairo/jobs/failed-email/requeue", IPAddress.Loopback, headers, user: null);

        Assert.Equal(HttpStatusCode.Forbidden, result.Status);
        Assert.Equal(JobState.DeadLettered, (await _storage.GetAsync("failed-email", CancellationToken.None))!.State);
    }

    [Fact]
    public async Task Actions_FromABrowserWithoutSecFetchSite_AreAccepted_WhenTheOriginMatches()
    {
        await SeedAsync();
        await StartAsync();
        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Origin"] = "http://localhost" };

        Page result = await SendAsync(HttpMethods.Post, "/kairo/jobs/failed-email/requeue", IPAddress.Loopback, headers, user: null);

        Assert.Equal(HttpStatusCode.SeeOther, result.Status);
    }

    [Fact]
    public async Task ReadOnlyDashboard_HasNoButtons_AndRefusesActions()
    {
        await SeedAsync();
        await StartAsync(options => options.ReadOnly = true, configureKairo: kairo => kairo.AddRecurringJob<NoopJob>("cleanup", schedule => schedule.Hourly()));
        await WaitForRecurringJobAsync("cleanup");

        Assert.DoesNotContain("<form class=\"action\"", (await GetAsync("/kairo/jobs/failed-email")).Body, StringComparison.Ordinal);
        Assert.DoesNotContain("<form class=\"action\"", (await GetAsync("/kairo/recurring")).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostFromDashboardAsync("/kairo/jobs/failed-email/requeue")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostFromDashboardAsync("/kairo/recurring/cleanup/trigger")).Status);
    }

    [Fact]
    public async Task Actions_FromAnotherMachine_AreRefused()
    {
        await SeedAsync();
        await StartAsync();
        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Sec-Fetch-Site"] = "same-origin" };

        Page result = await SendAsync(HttpMethods.Post, "/kairo/jobs/failed-email/requeue", IPAddress.Parse("203.0.113.5"), headers, user: null);

        Assert.Equal(HttpStatusCode.Forbidden, result.Status);
    }

    [Fact]
    public async Task RecurringJob_CanBeRunNow_Paused_AndResumed()
    {
        await StartAsync(configureKairo: kairo => kairo.AddRecurringJob<NoopJob>("cleanup", schedule => schedule.Hourly()));
        await WaitForRecurringJobAsync("cleanup");

        Page recurring = await GetAsync("/kairo/recurring");
        Assert.Contains("action=\"/kairo/recurring/cleanup/trigger\"", recurring.Body, StringComparison.Ordinal);
        Assert.Contains("action=\"/kairo/recurring/cleanup/pause\"", recurring.Body, StringComparison.Ordinal);

        Page triggered = await PostFromDashboardAsync("/kairo/recurring/cleanup/trigger");
        Assert.Equal(HttpStatusCode.SeeOther, triggered.Status);
        string jobUrl = triggered.Headers.Location.ToString();
        Assert.StartsWith("/kairo/jobs/", jobUrl, StringComparison.Ordinal);
        JobRecord? job = await _storage.GetAsync(jobUrl.Substring("/kairo/jobs/".Length), CancellationToken.None);
        Assert.Equal("cleanup", job!.RecurringJobName);

        Page paused = await PostFromDashboardAsync("/kairo/recurring/cleanup/pause");
        Assert.Equal(HttpStatusCode.SeeOther, paused.Status);
        Assert.Equal("/kairo/recurring", paused.Headers.Location.ToString());
        Assert.True((await _storage.GetRecurringAsync("cleanup", CancellationToken.None))!.IsPaused);
        Assert.Contains("action=\"/kairo/recurring/cleanup/resume\"", (await GetAsync("/kairo/recurring")).Body, StringComparison.Ordinal);

        await PostFromDashboardAsync("/kairo/recurring/cleanup/resume");
        Assert.False((await _storage.GetRecurringAsync("cleanup", CancellationToken.None))!.IsPaused);
    }

    [Fact]
    public async Task RecurringJob_OfAnotherApplication_CannotBeRunNow()
    {
        await SeedAsync();
        await StartAsync();

        // nightly-report is stored, but this application does not register it.
        Assert.Equal(HttpStatusCode.NotFound, (await PostFromDashboardAsync("/kairo/recurring/nightly-report/trigger")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PostFromDashboardAsync("/kairo/recurring/missing/pause")).Status);
    }

    [Fact]
    public void MapKairoDashboard_ChecksItsArguments()
    {
        WebApplicationBuilder withoutKairo = WebApplication.CreateSlimBuilder();
        withoutKairo.WebHost.UseTestServer();
        using WebApplication bare = withoutKairo.Build();
        Assert.Throws<InvalidOperationException>(() => bare.MapKairoDashboard());

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKairo(kairo => kairo.UseInMemoryStorage());
        using WebApplication app = builder.Build();
        Assert.Throws<ArgumentException>(() => app.MapKairoDashboard("kairo"));
        Assert.Throws<ArgumentOutOfRangeException>(() => app.MapKairoDashboard("/kairo", options => options.PageSize = KairoDashboardOptions.MaxPageSize + 1));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    /// <summary>Jobs in several queues and states, a continuation and a recurring job.</summary>
    private async Task SeedAsync()
    {
        await _storage.CreateAsync(NewJob("sent-email", "emails"), CancellationToken.None);
        await SucceedAsync("sent-email", "emails");

        await _storage.CreateAsync(NewJob("failed-email", "emails"), CancellationToken.None);
        JobRecord alert = NewJob("alert-on-failure", "emails") with { State = JobState.Awaiting, ParentJobId = "failed-email", ContinueWhen = ContinueWhen.DeadLettered };
        await _storage.CreateAsync(alert, CancellationToken.None);
        await FailAsync("failed-email", "emails", "SMTP timeout");

        await _storage.CreateAsync(NewJob("monthly-report", "reports") with { State = JobState.Scheduled, DueAt = s_now.AddDays(1) }, CancellationToken.None);

        RecurringJobRecord recurring = new RecurringJobRecord
        {
            Name = "nightly-report",
            JobName = "report",
            Cron = "0 2 * * *",
            NextRunAt = s_now.AddHours(14),
            UpdatedAt = s_now,
        };
        await _storage.SaveRecurringAsync(recurring, CancellationToken.None);
    }

    private async Task SucceedAsync(string jobId, string queue)
    {
        await _storage.AcquireAsync(new AcquireRequest(new[] { queue }, 1, "seeder", s_now, TimeSpan.FromMinutes(1)), CancellationToken.None);
        await _storage.TransitionAsync(new JobTransition { JobId = jobId, Owner = "seeder", NewState = JobState.Succeeded, Now = s_now }, CancellationToken.None);
    }

    private async Task FailAsync(string jobId, string queue, string message)
    {
        await _storage.AcquireAsync(new AcquireRequest(new[] { queue }, 1, "seeder", s_now, TimeSpan.FromMinutes(1)), CancellationToken.None);
        JobTransition failure = new JobTransition
        {
            JobId = jobId,
            Owner = "seeder",
            NewState = JobState.DeadLettered,
            Now = s_now,
            Error = new JobError("System.TimeoutException", message, "at Mailer.SendAsync()"),
            Reason = "Attempt 1 of 1 failed.",
        };
        Assert.True(await _storage.TransitionAsync(failure, CancellationToken.None));
    }

    private static JobRecord NewJob(string id, string queue)
    {
        return new JobRecord
        {
            Id = id,
            Name = "send-email",
            Queue = queue,
            State = JobState.Enqueued,
            CreatedAt = s_now,
            DueAt = s_now,
            MaxAttempts = 1,
        };
    }

    private async Task StartAsync(
        Action<KairoDashboardOptions>? configure = null,
        string? pathBase = null,
        string routePrefix = "/kairo",
        Action<KairoBuilder>? configureKairo = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddKairo(kairo =>
        {
            kairo.UseStorage(serviceProvider => _storage);
            if (configureKairo is not null)
            {
                configureKairo(kairo);
            }
        });
        builder.Services.Configure<KairoOptions>(options =>
            {
                options.ServerName = "dashboard-test-server";
                options.ApplicationName = "dashboard-tests";
                options.Queues = new Dictionary<string, QueueOptions>(StringComparer.Ordinal) { ["server-queue"] = new QueueOptions() };

                // The seeded jobs finished long ago; the leader would delete them right away.
                options.SucceededJobRetention = null;
                options.CancelledJobRetention = null;
                options.DeadLetteredJobRetention = null;
            });

        WebApplication app = builder.Build();
        if (pathBase is not null)
        {
            app.UsePathBase(pathBase);
            app.UseRouting();
        }

        app.MapKairoDashboard(routePrefix, configure);
        await app.StartAsync();
        _app = app;

        // Wait until the server has registered and taken the leadership.
        using CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await _storage.GetLockOwnerAsync(KairoLocks.Leader("dashboard-tests"), DateTimeOffset.UtcNow, CancellationToken.None) is null)
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    private async Task StopAsync()
    {
        if (_app is null)
        {
            return;
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    private Task<Page> GetAsync(string url)
    {
        return GetAsync(url, IPAddress.Loopback);
    }

    private Task<Page> GetAsync(string url, IPAddress? remote)
    {
        return SendAsync(HttpMethods.Get, url, remote, headers: null, user: null);
    }

    /// <summary>A form post from a dashboard page, as a browser sends it.</summary>
    private Task<Page> GetWithCookieAsync(string url, string cookie)
    {
        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Cookie"] = cookie };
        return SendAsync(HttpMethods.Get, url, IPAddress.Loopback, headers, user: null);
    }

    private Task<Page> PostFromDashboardAsync(string url, ClaimsPrincipal? user = null)
    {
        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Sec-Fetch-Site"] = "same-origin" };
        return SendAsync(HttpMethods.Post, url, IPAddress.Loopback, headers, user);
    }

    private async Task<Page> SendAsync(string method, string url, IPAddress? remote, Dictionary<string, string>? headers, ClaimsPrincipal? user)
    {
        TestServer server = _app!.GetTestServer();
        string path = url;
        string query = string.Empty;
        int questionMark = url.IndexOf('?', StringComparison.Ordinal);
        if (questionMark >= 0)
        {
            path = url.Substring(0, questionMark);
            query = url.Substring(questionMark);
        }

        HttpContext context = await server.SendAsync(request =>
        {
            request.Request.Method = method;
            request.Request.Path = path;
            request.Request.QueryString = new QueryString(query);
            request.Request.Host = new HostString("localhost");
            request.Connection.RemoteIpAddress = remote;
            if (headers is not null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                {
                    request.Request.Headers[header.Key] = header.Value;
                }
            }

            if (user is not null)
            {
                request.User = user;
            }
        });

        using StreamReader reader = new StreamReader(context.Response.Body);
        string body = await reader.ReadToEndAsync();
        return new Page((HttpStatusCode)context.Response.StatusCode, body, context.Response.Headers);
    }

    /// <summary>Waits until the running server has stored the recurring job declared in code.</summary>
    private async Task WaitForRecurringJobAsync(string name)
    {
        using CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await _storage.GetRecurringAsync(name, CancellationToken.None) is null)
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    private sealed record Page(HttpStatusCode Status, string Body, IHeaderDictionary Headers);
}

/// <summary>A job that does nothing, for recurring jobs the tests run from the dashboard.</summary>
public sealed class NoopJob : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
