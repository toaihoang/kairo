namespace Kairo.Dashboard;

/// <summary>Settings of the dashboard mapped with <c>MapKairoDashboard</c>.</summary>
public sealed class KairoDashboardOptions
{
    /// <summary>The largest <see cref="PageSize"/>.</summary>
    public const int MaxPageSize = 200;

    /// <summary>
    /// When true (the default), only requests from this machine are served; others get 403.
    /// Turn it off only after protecting the dashboard, for example with <c>.RequireAuthorization()</c>.
    /// Behind a reverse proxy on the same machine every request looks local, so use the forwarded
    /// headers middleware or authorization there.
    /// </summary>
    public bool LocalRequestsOnly { get; set; } = true;

    /// <summary>
    /// When true, the dashboard only shows: the buttons that requeue jobs and run, pause or resume recurring
    /// jobs are hidden, and their requests get 403.
    /// </summary>
    public bool ReadOnly { get; set; }

    /// <summary>
    /// When true, job pages show payloads. Off by default, because payloads often hold personal data
    /// such as email addresses.
    /// </summary>
    public bool ShowPayloads { get; set; }

    /// <summary>The number of rows on one page of a list (jobs, batches, recurring jobs, servers), from 1 to <see cref="MaxPageSize"/>.</summary>
    public int PageSize { get; set; } = 10;

    /// <summary>How often the overview page reloads itself; <see cref="TimeSpan.Zero"/> turns it off.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The title shown in the page header and the browser tab.</summary>
    public string Title { get; set; } = "Kairo";

    /// <summary>
    /// Turns on the dashboard's own accounts: every page asks to sign in, admins run actions and manage accounts, and
    /// viewers only look. <see langword="null"/> (the default) leaves the dashboard without accounts.
    /// </summary>
    public DashboardAccountOptions? Accounts { get; set; }

    internal void Validate()
    {
        // The job list reads one job more than a page, which must stay within JobQuery.MaxLimit.
        if (PageSize < 1 || PageSize > MaxPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(PageSize), PageSize, $"PageSize must be from 1 to {MaxPageSize}.");
        }

        if (RefreshInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RefreshInterval), RefreshInterval, "RefreshInterval must not be negative.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(Title);
        if (Accounts is not null)
        {
            Accounts.Validate();
        }
    }
}
