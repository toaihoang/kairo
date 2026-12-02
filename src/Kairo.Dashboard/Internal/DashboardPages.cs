using System.Globalization;
using Kairo.Storage;

namespace Kairo.Dashboard.Internal;

/// <summary>
/// Renders the dashboard pages as HTML. Built once per request, with the base path that links start with.
/// </summary>
internal sealed class DashboardPages
{
    /// <summary>The states in the order the dashboard shows them: from waiting, to running, to finished.</summary>
    public static readonly JobState[] StatesInOrder = new JobState[]
    {
        JobState.Enqueued,
        JobState.Scheduled,
        JobState.Awaiting,
        JobState.Processing,
        JobState.Succeeded,
        JobState.DeadLettered,
        JobState.Cancelled,
    };

    private const string Styles = """
        :root { color-scheme: light dark; --bg: #fff; --fg: #1d2129; --muted: #6b7280; --line: #e5e7eb; --panel: #f9fafb; --accent: #2563eb; }
        @media (prefers-color-scheme: dark) { :root { --bg: #111418; --fg: #e5e7eb; --muted: #9ca3af; --line: #2a2f37; --panel: #181c22; --accent: #60a5fa; } }
        * { box-sizing: border-box; }
        body { margin: 0; font: 14px/1.5 system-ui, -apple-system, "Segoe UI", sans-serif; background: var(--bg); color: var(--fg); }
        header { display: flex; gap: 24px; align-items: center; padding: 12px 24px; border-bottom: 1px solid var(--line); }
        header strong { font-size: 16px; }
        nav a { margin-right: 16px; }
        main { padding: 24px; max-width: 1400px; }
        a { color: var(--accent); text-decoration: none; }
        a:hover { text-decoration: underline; }
        h1 { font-size: 20px; margin: 0 0 16px; }
        h2 { font-size: 16px; margin: 32px 0 12px; }
        table { border-collapse: collapse; width: 100%; }
        th, td { text-align: left; padding: 6px 10px; border-bottom: 1px solid var(--line); vertical-align: top; }
        th { font-weight: 600; color: var(--muted); }
        td.number, th.number { text-align: right; font-variant-numeric: tabular-nums; }
        .cards { display: grid; grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 12px; }
        .card { display: block; padding: 12px 16px; border: 1px solid var(--line); border-radius: 8px; background: var(--panel); color: var(--fg); }
        .card span { display: block; color: var(--muted); }
        .card b { font-size: 22px; font-variant-numeric: tabular-nums; }
        .tabs a { display: inline-block; padding: 4px 10px; margin: 0 4px 8px 0; border: 1px solid var(--line); border-radius: 999px; }
        .tabs a.current { background: var(--accent); color: var(--bg); border-color: var(--accent); }
        .state { display: inline-block; padding: 0 8px; border-radius: 999px; font-size: 12px; border: 1px solid currentColor; }
        .state-Succeeded { color: #16a34a; } .state-DeadLettered { color: #dc2626; } .state-Processing { color: #2563eb; }
        .state-Enqueued, .state-Scheduled, .state-Awaiting { color: #a16207; } .state-Cancelled { color: var(--muted); }
        .muted { color: var(--muted); }
        .error { color: #dc2626; }
        pre { padding: 12px; background: var(--panel); border: 1px solid var(--line); border-radius: 8px; overflow: auto; white-space: pre-wrap; word-break: break-word; }
        dl { display: grid; grid-template-columns: max-content 1fr; gap: 4px 24px; margin: 0; }
        dt { color: var(--muted); }
        dd { margin: 0; }
        .pager { margin-top: 12px; display: flex; gap: 16px; }
        form.filter { margin-bottom: 12px; }
        form.action { display: inline; margin: 0 4px 0 0; }
        button { font: inherit; padding: 2px 10px; border: 1px solid var(--line); border-radius: 6px; background: var(--panel); color: var(--fg); cursor: pointer; }
        button:hover { border-color: var(--accent); }
        input { font: inherit; padding: 2px 6px; }
        """;

    private readonly KairoDashboardOptions _options;
    private readonly string _basePath;

    public DashboardPages(KairoDashboardOptions options, string basePath)
    {
        _options = options;
        _basePath = basePath;
    }

    public static string StateLabel(JobState state)
    {
        if (state == JobState.DeadLettered)
        {
            return "Dead-lettered";
        }

        return state.ToString();
    }

    public string Overview(OverviewData data)
    {
        Html html = new Html();
        string? refresh = null;
        if (_options.RefreshInterval > TimeSpan.Zero)
        {
            refresh = ((int)Math.Ceiling(_options.RefreshInterval.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        BeginPage(html, "Overview", refresh);
        html.Raw("<h1>Overview</h1>");

        html.Raw("<div class=\"cards\">");
        foreach (JobState state in StatesInOrder)
        {
            long total = data.Counts.Where(count => count.State == state).Sum(count => count.Count);
            html.Raw("<a class=\"card\" href=\"").Text(JobsUrl(state, queue: null, page: 1)).Raw("\"><span>")
                .Text(StateLabel(state)).Raw("</span><b>").Number(total).Raw("</b></a>");
        }

        html.Raw("</div>");

        RenderQueues(html, data.Counts);
        RenderServers(html, data);
        RenderRecurringJobs(html, data.RecurringJobs);

        EndPage(html);
        return html.ToString();
    }

    public string Jobs(JobListData data)
    {
        Html html = new Html();
        BeginPage(html, "Jobs", refreshSeconds: null);
        html.Raw("<h1>Jobs</h1>");

        // One tab per state, with the counts of the selected queue.
        html.Raw("<div class=\"tabs\">");
        long all = data.Counts.Where(count => data.Query.Queue is null || count.Queue == data.Query.Queue).Sum(count => count.Count);
        TabLink(html, JobsUrl(state: null, data.Query.Queue, page: 1), "All", all, isCurrent: !data.Query.State.HasValue);
        foreach (JobState state in StatesInOrder)
        {
            long count = data.Counts
                .Where(entry => entry.State == state && (data.Query.Queue is null || entry.Queue == data.Query.Queue))
                .Sum(entry => entry.Count);
            TabLink(html, JobsUrl(state, data.Query.Queue, page: 1), StateLabel(state), count, isCurrent: data.Query.State == state);
        }

        html.Raw("</div>");

        // A plain GET form: the browser builds the query string, no script needed.
        html.Raw("<form class=\"filter\" method=\"get\" action=\"").Text(_basePath + "/jobs").Raw("\">");
        if (data.Query.State.HasValue)
        {
            html.Raw("<input type=\"hidden\" name=\"state\" value=\"").Text(data.Query.State.Value.ToString()).Raw("\">");
        }

        html.Raw("<label>Queue <input name=\"queue\" value=\"").Text(data.Query.Queue).Raw("\"></label> <button type=\"submit\">Filter</button>");
        if (data.Query.Queue is not null)
        {
            html.Raw(" ").Link(JobsUrl(data.Query.State, queue: null, page: 1), "Clear");
        }

        html.Raw("</form>");

        RenderJobTable(html, data.Jobs, emptyText: "No jobs match.");

        html.Raw("<div class=\"pager\">");
        if (data.Page > 1)
        {
            html.Link(JobsUrl(data.Query.State, data.Query.Queue, data.Page - 1), "Newer");
        }

        if (data.HasNextPage)
        {
            html.Link(JobsUrl(data.Query.State, data.Query.Queue, data.Page + 1), "Older");
        }

        html.Raw("</div>");

        EndPage(html);
        return html.ToString();
    }

    public string Job(JobDetailData data)
    {
        JobRecord job = data.Job;
        Html html = new Html();
        BeginPage(html, "Job " + job.Id, refreshSeconds: null);
        html.Raw("<h1>").Text(job.Name).Raw(" ").Raw(StateBadge(job.State)).Raw("</h1>");
        if (!_options.ReadOnly && (job.State == JobState.DeadLettered || job.State == JobState.Cancelled))
        {
            ActionButton(html, JobUrl(job.Id) + "/requeue", "Run again");
        }

        html.Raw("<dl>");
        Field(html, "Id").Text(job.Id).Raw("</dd>");
        Field(html, "Queue").Link(JobsUrl(state: null, job.Queue, page: 1), job.Queue).Raw("</dd>");
        Field(html, "Attempt").Text(job.Attempt.ToString(CultureInfo.InvariantCulture)).Raw(" of ").Text(job.MaxAttempts.ToString(CultureInfo.InvariantCulture)).Raw("</dd>");
        Field(html, "Created").Time(job.CreatedAt).Raw("</dd>");
        Field(html, "Due").Time(job.DueAt).Raw("</dd>");
        Field(html, "Completed").Time(job.CompletedAt).Raw("</dd>");
        if (job.LeaseOwner is not null)
        {
            Field(html, "Running on").Text(job.LeaseOwner).Raw(" until ").Time(job.LeaseExpiresAt).Raw("</dd>");
        }

        if (job.ParentJobId is not null)
        {
            Field(html, "Continues after").Link(JobUrl(job.ParentJobId), job.ParentJobId).Raw(" when it ").Text(DescribeCondition(job.ContinueWhen)).Raw("</dd>");
        }

        if (job.ParentBatchId is not null)
        {
            Field(html, "Continues after batch").Link(BatchUrl(job.ParentBatchId, page: 1), job.ParentBatchId).Raw(" when it ").Text(DescribeBatchCondition(job.ContinueWhen)).Raw("</dd>");
        }

        if (job.BatchId is not null)
        {
            Field(html, "Batch").Link(BatchUrl(job.BatchId, page: 1), job.BatchId).Raw("</dd>");
        }

        if (job.RecurringJobName is not null)
        {
            Field(html, "Recurring job").Text(job.RecurringJobName).Raw("</dd>");
        }

        if (job.IdempotencyKey is not null)
        {
            Field(html, "Idempotency key").Text(job.IdempotencyKey).Raw("</dd>");
        }

        if (job.TraceParent is not null)
        {
            Field(html, "Trace").Raw("<code>").Text(job.TraceParent).Raw("</code></dd>");
        }

        html.Raw("</dl>");

        html.Raw("<h2>Payload</h2>");
        if (job.Payload is null)
        {
            html.Raw("<p class=\"muted\">None.</p>");
        }
        else if (_options.ShowPayloads)
        {
            html.Raw("<pre>").Text(job.Payload).Raw("</pre>");
        }
        else
        {
            html.Raw("<p class=\"muted\">Hidden. Set ShowPayloads in the dashboard options to show payloads.</p>");
        }

        if (job.LastError is not null)
        {
            html.Raw("<h2>Last error</h2><p class=\"error\"><b>").Text(job.LastError.Type).Raw("</b>: ").Text(job.LastError.Message).Raw("</p>");
            if (job.LastError.Details is not null)
            {
                html.Raw("<pre>").Text(job.LastError.Details).Raw("</pre>");
            }
        }

        html.Raw("<h2>History</h2><table><thead><tr><th>Time</th><th>State</th><th>Server</th><th>Reason</th></tr></thead><tbody>");
        foreach (JobHistoryEntry entry in data.History)
        {
            html.Raw("<tr><td>").Time(entry.At).Raw("</td><td>").Raw(StateBadge(entry.State)).Raw("</td><td>").Text(entry.Owner).Raw("</td><td>").Text(entry.Reason);
            if (entry.Error is not null)
            {
                html.Raw(" <span class=\"error\">").Text(entry.Error.Type).Raw(": ").Text(entry.Error.Message).Raw("</span>");
            }

            html.Raw("</td></tr>");
        }

        html.Raw("</tbody></table>");

        if (data.Continuations.Count > 0)
        {
            html.Raw("<h2>Continuations</h2>");
            RenderJobTable(html, data.Continuations, emptyText: string.Empty);
        }

        EndPage(html);
        return html.ToString();
    }

    public string Batches(BatchListData data)
    {
        Html html = new Html();
        BeginPage(html, "Batches", refreshSeconds: null);
        html.Raw("<h1>Batches</h1>");

        if (data.Batches.Count == 0)
        {
            html.Raw("<p class=\"muted\">No batches.</p>");
        }
        else
        {
            html.Raw("<table><thead><tr><th>Batch</th><th>Status</th><th class=\"number\">Jobs</th><th class=\"number\">Succeeded</th><th class=\"number\">Failed</th><th class=\"number\">Left</th><th>Created</th><th>Completed</th></tr></thead><tbody>");
            foreach (BatchRecord batch in data.Batches)
            {
                html.Raw("<tr><td>").Link(BatchUrl(batch.Id, page: 1), batch.Id).Raw("</td><td>").Raw(BatchBadge(batch)).Raw("</td>");
                RenderBatchCounts(html, batch);
                html.Raw("<td>").Time(batch.CreatedAt).Raw("</td><td>").Time(batch.CompletedAt).Raw("</td></tr>");
            }

            html.Raw("</tbody></table>");
        }

        RenderPager(html, data.Page, data.HasNextPage, BatchesUrl);

        EndPage(html);
        return html.ToString();
    }

    public string Batch(BatchDetailData data)
    {
        BatchRecord batch = data.Batch;
        Html html = new Html();
        BeginPage(html, "Batch " + batch.Id, refreshSeconds: null);
        html.Raw("<h1>Batch ").Raw(BatchBadge(batch)).Raw("</h1>");

        html.Raw("<dl>");
        Field(html, "Id").Text(batch.Id).Raw("</dd>");
        Field(html, "Jobs").Number(batch.JobCount).Raw("</dd>");
        Field(html, "Succeeded").Number(batch.SucceededCount).Raw("</dd>");
        Field(html, "Failed").Number(batch.FailedCount).Raw("</dd>");
        Field(html, "Left").Number(JobsLeft(batch)).Raw("</dd>");
        Field(html, "Created").Time(batch.CreatedAt).Raw("</dd>");
        Field(html, "Completed").Time(batch.CompletedAt).Raw("</dd>");
        html.Raw("</dl>");

        html.Raw("<h2>Jobs</h2>");
        RenderJobTable(html, data.Jobs, emptyText: "The jobs of this batch were deleted after their retention.");
        RenderPager(html, data.Page, data.HasNextPage, page => BatchUrl(batch.Id, page));

        EndPage(html);
        return html.ToString();
    }

    public string BatchesUrl(int page)
    {
        return AddPage(_basePath + "/batches", page);
    }

    public string BatchUrl(string batchId, int page)
    {
        return AddPage(_basePath + "/batches/" + Uri.EscapeDataString(batchId), page);
    }

    public string JobsUrl(JobState? state, string? queue, int page)
    {
        List<string> parameters = new List<string>();
        if (state.HasValue)
        {
            parameters.Add("state=" + Uri.EscapeDataString(state.Value.ToString()));
        }

        if (queue is not null)
        {
            parameters.Add("queue=" + Uri.EscapeDataString(queue));
        }

        if (page > 1)
        {
            parameters.Add("page=" + page.ToString(CultureInfo.InvariantCulture));
        }

        string url = _basePath + "/jobs";
        if (parameters.Count > 0)
        {
            url += "?" + string.Join("&", parameters);
        }

        return url;
    }

    public string OverviewUrl => _basePath + "/";

    public string JobUrl(string jobId)
    {
        return _basePath + "/jobs/" + Uri.EscapeDataString(jobId);
    }

    private static string StateBadge(JobState state)
    {
        // The state name is an enum value, never data from storage, so it is safe as markup.
        return "<span class=\"state state-" + state.ToString() + "\">" + StateLabel(state) + "</span>";
    }

    private static string DescribeCondition(ContinueWhen continueWhen)
    {
        if (continueWhen == ContinueWhen.DeadLettered)
        {
            return "is dead-lettered";
        }

        if (continueWhen == ContinueWhen.Finished)
        {
            return "finishes";
        }

        return "succeeds";
    }

    private static string DescribeBatchCondition(ContinueWhen continueWhen)
    {
        if (continueWhen == ContinueWhen.DeadLettered)
        {
            return "has a failed job";
        }

        if (continueWhen == ContinueWhen.Finished)
        {
            return "completes";
        }

        return "succeeds, every job";
    }

    /// <summary>Running while jobs are left, then Succeeded or Failed; styled like the job states.</summary>
    private static string BatchBadge(BatchRecord batch)
    {
        // Fixed words and classes, never data from storage, so they are safe as markup.
        if (!batch.CompletedAt.HasValue)
        {
            return "<span class=\"state state-Processing\">Running</span>";
        }

        if (batch.FailedCount == 0)
        {
            return "<span class=\"state state-Succeeded\">Succeeded</span>";
        }

        return "<span class=\"state state-DeadLettered\">Failed</span>";
    }

    private static int JobsLeft(BatchRecord batch)
    {
        return batch.JobCount - batch.SucceededCount - batch.FailedCount;
    }

    private static void RenderBatchCounts(Html html, BatchRecord batch)
    {
        html.Raw("<td class=\"number\">").Number(batch.JobCount).Raw("</td><td class=\"number\">").Number(batch.SucceededCount)
            .Raw("</td><td class=\"number\">").Number(batch.FailedCount).Raw("</td><td class=\"number\">").Number(JobsLeft(batch)).Raw("</td>");
    }

    /// <summary>Newer and Older links around the current page; <paramref name="pageUrl"/> builds the link of a page.</summary>
    private static void RenderPager(Html html, int page, bool hasNextPage, Func<int, string> pageUrl)
    {
        html.Raw("<div class=\"pager\">");
        if (page > 1)
        {
            html.Link(pageUrl(page - 1), "Newer");
        }

        if (hasNextPage)
        {
            html.Link(pageUrl(page + 1), "Older");
        }

        html.Raw("</div>");
    }

    private static string AddPage(string url, int page)
    {
        if (page <= 1)
        {
            return url;
        }

        return url + "?page=" + page.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A button that posts to <paramref name="action"/>; the endpoint redirects back to a page.</summary>
    private static void ActionButton(Html html, string action, string label)
    {
        html.Raw("<form class=\"action\" method=\"post\" action=\"").Text(action).Raw("\"><button type=\"submit\">").Text(label).Raw("</button></form>");
    }

    private static Html Field(Html html, string name)
    {
        return html.Raw("<dt>").Text(name).Raw("</dt><dd>");
    }

    private static void TabLink(Html html, string href, string label, long count, bool isCurrent)
    {
        html.Raw("<a href=\"").Text(href).Raw("\"");
        if (isCurrent)
        {
            html.Raw(" class=\"current\"");
        }

        html.Raw(">").Text(label).Raw(" ").Number(count).Raw("</a>");
    }

    private static string Ago(DateTimeOffset time, DateTimeOffset now)
    {
        TimeSpan elapsed = now - time;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        if (elapsed.TotalSeconds < 60)
        {
            return ((int)elapsed.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s ago";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return ((int)elapsed.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m ago";
        }

        return ((int)elapsed.TotalHours).ToString(CultureInfo.InvariantCulture) + "h ago";
    }

    private void RenderQueues(Html html, IReadOnlyList<JobCount> counts)
    {
        html.Raw("<h2>Queues</h2>");
        List<string> queues = counts.Select(count => count.Queue).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (queues.Count == 0)
        {
            html.Raw("<p class=\"muted\">No jobs yet.</p>");
            return;
        }

        html.Raw("<table><thead><tr><th>Queue</th>");
        foreach (JobState state in StatesInOrder)
        {
            html.Raw("<th class=\"number\">").Text(StateLabel(state)).Raw("</th>");
        }

        html.Raw("</tr></thead><tbody>");
        foreach (string queue in queues)
        {
            html.Raw("<tr><td>").Link(JobsUrl(state: null, queue, page: 1), queue).Raw("</td>");
            foreach (JobState state in StatesInOrder)
            {
                long count = counts.Where(entry => entry.Queue == queue && entry.State == state).Sum(entry => entry.Count);
                html.Raw("<td class=\"number\">");
                if (count == 0)
                {
                    html.Raw("<span class=\"muted\">0</span>");
                }
                else
                {
                    html.Link(JobsUrl(state, queue, page: 1), count.ToString("N0", CultureInfo.InvariantCulture));
                }

                html.Raw("</td>");
            }

            html.Raw("</tr>");
        }

        html.Raw("</tbody></table>");
    }

    private static void RenderServers(Html html, OverviewData data)
    {
        html.Raw("<h2>Servers</h2>");
        if (data.Servers.Count == 0)
        {
            html.Raw("<p class=\"muted\">No server is running.</p>");
            return;
        }

        html.Raw("<table><thead><tr><th>Server</th><th>Application</th><th>Queues</th><th class=\"number\">Workers</th><th>Started</th><th>Heartbeat</th><th>Leader</th></tr></thead><tbody>");
        foreach (ServerRecord server in data.Servers)
        {
            html.Raw("<tr><td>").Text(server.Name).Raw("</td><td>").Text(server.ApplicationName).Raw("</td><td>")
                .Text(string.Join(", ", server.Queues)).Raw("</td><td class=\"number\">").Number(server.WorkerCount).Raw("</td><td>")
                .Time(server.StartedAt).Raw("</td><td>").Text(Ago(server.HeartbeatAt, data.Now)).Raw("</td><td>");
            if (data.LeaderIds.Contains(server.Id))
            {
                html.Raw("Leader");
            }

            html.Raw("</td></tr>");
        }

        html.Raw("</tbody></table>");
    }

    private void RenderRecurringJobs(Html html, IReadOnlyList<RecurringJobRecord> recurringJobs)
    {
        html.Raw("<h2>Recurring jobs</h2>");
        if (recurringJobs.Count == 0)
        {
            html.Raw("<p class=\"muted\">None.</p>");
            return;
        }

        html.Raw("<table><thead><tr><th>Name</th><th>Job</th><th>Schedule</th><th>Time zone</th><th>Next run</th><th>Last job</th>");
        if (!_options.ReadOnly)
        {
            html.Raw("<th></th>");
        }

        html.Raw("</tr></thead><tbody>");
        foreach (RecurringJobRecord recurring in recurringJobs)
        {
            html.Raw("<tr><td>").Text(recurring.Name);
            if (recurring.IsPaused)
            {
                html.Raw(" <span class=\"muted\">(paused)</span>");
            }

            html.Raw("</td><td>").Text(recurring.JobName).Raw("</td><td><code>").Text(recurring.Cron).Raw("</code></td><td>")
                .Text(recurring.TimeZoneId ?? "UTC").Raw("</td><td>").Time(recurring.NextRunAt).Raw("</td><td>");
            if (recurring.LastJobId is not null)
            {
                html.Link(JobUrl(recurring.LastJobId), recurring.LastJobId);
            }

            html.Raw("</td>");
            if (!_options.ReadOnly)
            {
                string recurringUrl = _basePath + "/recurring/" + Uri.EscapeDataString(recurring.Name);
                html.Raw("<td>");
                ActionButton(html, recurringUrl + "/trigger", "Run now");
                if (recurring.IsPaused)
                {
                    ActionButton(html, recurringUrl + "/resume", "Resume");
                }
                else
                {
                    ActionButton(html, recurringUrl + "/pause", "Pause");
                }

                html.Raw("</td>");
            }

            html.Raw("</tr>");
        }

        html.Raw("</tbody></table>");
    }

    private void RenderJobTable(Html html, IReadOnlyList<JobRecord> jobs, string emptyText)
    {
        if (jobs.Count == 0)
        {
            html.Raw("<p class=\"muted\">").Text(emptyText).Raw("</p>");
            return;
        }

        html.Raw("<table><thead><tr><th>Job</th><th>Name</th><th>Queue</th><th>State</th><th class=\"number\">Attempt</th><th>Created</th><th>Due</th><th>Last error</th></tr></thead><tbody>");
        foreach (JobRecord job in jobs)
        {
            html.Raw("<tr><td>").Link(JobUrl(job.Id), job.Id).Raw("</td><td>").Text(job.Name).Raw("</td><td>").Text(job.Queue).Raw("</td><td>")
                .Raw(StateBadge(job.State)).Raw("</td><td class=\"number\">").Text(job.Attempt.ToString(CultureInfo.InvariantCulture))
                .Raw("/").Text(job.MaxAttempts.ToString(CultureInfo.InvariantCulture)).Raw("</td><td>").Time(job.CreatedAt).Raw("</td><td>")
                .Time(job.DueAt).Raw("</td><td>");
            if (job.LastError is not null)
            {
                html.Raw("<span class=\"error\">").Text(Shorten(job.LastError.Message, 120)).Raw("</span>");
            }

            html.Raw("</td></tr>");
        }

        html.Raw("</tbody></table>");
    }

    private static string Shorten(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, maxLength), "\u2026");
    }

    private void BeginPage(Html html, string title, string? refreshSeconds)
    {
        html.Raw("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        if (refreshSeconds is not null)
        {
            html.Raw("<meta http-equiv=\"refresh\" content=\"").Text(refreshSeconds).Raw("\">");
        }

        html.Raw("<title>").Text(title).Raw(" - ").Text(_options.Title).Raw("</title><style>").Raw(Styles).Raw("</style></head><body>");
        html.Raw("<header><strong>").Text(_options.Title).Raw("</strong><nav>")
            .Link(_basePath + "/", "Overview").Link(JobsUrl(state: null, queue: null, page: 1), "Jobs")
            .Link(JobsUrl(JobState.DeadLettered, queue: null, page: 1), "Dead-lettered")
            .Link(BatchesUrl(page: 1), "Batches")
            .Raw("</nav></header><main>");
    }

    private static void EndPage(Html html)
    {
        html.Raw("</main></body></html>");
    }
}

/// <summary>What the overview page shows.</summary>
internal sealed record OverviewData(
    IReadOnlyList<JobCount> Counts,
    IReadOnlyList<ServerRecord> Servers,
    IReadOnlySet<string> LeaderIds,
    IReadOnlyList<RecurringJobRecord> RecurringJobs,
    DateTimeOffset Now);

/// <summary>What one page of the job list shows.</summary>
internal sealed record JobListData(JobQuery Query, IReadOnlyList<JobRecord> Jobs, IReadOnlyList<JobCount> Counts, int Page, bool HasNextPage);

/// <summary>What the page of one job shows.</summary>
internal sealed record JobDetailData(JobRecord Job, IReadOnlyList<JobHistoryEntry> History, IReadOnlyList<JobRecord> Continuations);

/// <summary>What one page of the batch list shows.</summary>
internal sealed record BatchListData(IReadOnlyList<BatchRecord> Batches, int Page, bool HasNextPage);

/// <summary>What the page of one batch shows: the batch and one page of its jobs.</summary>
internal sealed record BatchDetailData(BatchRecord Batch, IReadOnlyList<JobRecord> Jobs, int Page, bool HasNextPage);
