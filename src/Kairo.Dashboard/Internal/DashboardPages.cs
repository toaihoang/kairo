using System.Globalization;
using System.Net;
using Kairo.Storage;

namespace Kairo.Dashboard.Internal;

/// <summary>
/// Renders the dashboard pages as HTML. Built once per request, with the base path that links start with.
/// Every page has the same frame: a sidebar with the counts, a top bar with the search, and the view tabs.
/// There is no script: links, GET forms and POST forms do all the work, and the icons are inline SVG.
/// </summary>
internal sealed class DashboardPages
{
    /// <summary>The states in the order the dashboard shows them: from running, to waiting, to finished.</summary>
    public static readonly JobState[] StatesInOrder = new JobState[]
    {
        JobState.Processing,
        JobState.Enqueued,
        JobState.Scheduled,
        JobState.Awaiting,
        JobState.DeadLettered,
        JobState.Succeeded,
        JobState.Cancelled,
    };

    // The dark colors, used when the viewer chose dark, or follows a system in dark mode.
    private const string DarkColors = "color-scheme: dark; --app: #12151b; --side: #0f1217; --fg: #e6e8ec; --muted: #9aa1ad; --faint: #6b7280; "
        + "--line: #232833; --soft: #1a1e26; --hover: #181c23; --accent: #2bb596; --accent-fg: #06130f;";

    private const string Styles = """
        :root { color-scheme: light; --app: #ffffff; --side: #f7f8fa; --fg: #16181d; --muted: #6b7280; --faint: #9ca3af;
          --line: #e7e9ee; --soft: #f3f4f7; --hover: #f5f6f9; --accent: #12806a; --accent-fg: #ffffff;
          --blue: #2563eb; --amber: #d97706; --orange: #ea580c; --green: #16a34a; --red: #dc2626; --gray: #9ca3af; }
        """ + ":root[data-theme=\"dark\"] { " + DarkColors + " }\n"
        + "@media (prefers-color-scheme: dark) { :root:not([data-theme=\"light\"]) { " + DarkColors + " } }\n" + """
        * { box-sizing: border-box; }
        html, body { margin: 0; }
        body { font: 15px/1.5 Inter, system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; color: var(--fg); -webkit-font-smoothing: antialiased; background: var(--app); }
        a { color: inherit; text-decoration: none; }
        a:hover { color: var(--accent); }
        svg { width: 16px; height: 16px; flex: none; fill: none; stroke: currentColor; stroke-width: 1.6; stroke-linecap: round; stroke-linejoin: round; }
        code, .mono { font: 13px/1.4 ui-monospace, SFMono-Regular, Consolas, monospace; }
        .app { display: grid; grid-template-columns: 248px minmax(0, 1fr); min-height: 100vh; background: var(--app); }
        .sidebar { background: var(--side); border-right: 1px solid var(--line); padding: 16px 12px; display: flex; flex-direction: column; gap: 4px; position: sticky; top: 0; height: 100vh; overflow-y: auto; }
        .main { position: relative; }
        .topbar, .views { position: sticky; background: var(--app); z-index: 1; }
        .topbar { top: 0; }
        .views { top: 57px; }
        .brand { display: flex; align-items: center; gap: 10px; padding: 4px 8px 14px; font-weight: 650; font-size: 16px; }
        .logo { width: 24px; height: 24px; border-radius: 7px; background: var(--fg); color: var(--app); display: grid; place-items: center; }
        .logo svg { width: 14px; height: 14px; stroke-width: 2.4; }
        .side-label { font-size: 12px; font-weight: 600; color: var(--faint); text-transform: uppercase; letter-spacing: .04em; padding: 14px 8px 4px; }
        .nav-item { display: flex; align-items: center; gap: 10px; padding: 6px 8px; border-radius: 8px; color: var(--muted); font-weight: 500; }
        .nav-item:hover { background: var(--hover); color: var(--fg); }
        .nav-item.current { background: var(--app); color: var(--fg); box-shadow: 0 0 0 1px var(--line); }
        .nav-item .label { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .count { font-size: 12px; font-weight: 600; color: var(--muted); background: var(--soft); border: 1px solid var(--line); border-radius: 6px; padding: 0 6px; min-width: 20px; text-align: center; font-variant-numeric: tabular-nums; }
        .side-foot { padding: 12px 8px 0; display: flex; flex-wrap: wrap; gap: 6px; }
        .main { min-width: 0; display: flex; flex-direction: column; }
        .topbar { display: flex; align-items: center; gap: 16px; padding: 12px 24px; border-bottom: 1px solid var(--line); }
        .crumbs { display: flex; align-items: center; gap: 8px; color: var(--muted); font-weight: 500; flex: 1; min-width: 0; }
        .crumbs b { color: var(--fg); font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
        .search { display: flex; align-items: center; gap: 8px; width: 320px; max-width: 40vw; padding: 6px 10px; border: 1px solid var(--line); border-radius: 9px; background: var(--soft); color: var(--faint); }
        .search input { border: 0; outline: 0; background: transparent; color: var(--fg); font: inherit; width: 100%; }
        .pill { display: inline-flex; align-items: center; gap: 6px; font-size: 13px; font-weight: 500; color: var(--muted); border: 1px solid var(--line); border-radius: 999px; padding: 2px 10px; background: var(--app); white-space: nowrap; }
        .pill .dot { width: 6px; height: 6px; border-radius: 50%; background: var(--green); }
        .views { display: flex; gap: 4px; padding: 0 24px; border-bottom: 1px solid var(--line); overflow-x: auto; }
        .views a { display: flex; align-items: center; gap: 8px; padding: 11px 10px; color: var(--muted); font-weight: 500; border-bottom: 2px solid transparent; margin-bottom: -1px; white-space: nowrap; }
        .views a:hover { color: var(--fg); }
        .views a.current { color: var(--fg); border-bottom-color: var(--fg); }
        .content { padding: 24px; display: flex; flex-direction: column; gap: 20px; }
        .page-head { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
        .page-head h1 { font-size: 22px; font-weight: 650; margin: 0; display: flex; align-items: center; gap: 10px; min-width: 0; overflow-wrap: anywhere; }
        .page-head .sub { color: var(--muted); }
        .spacer { flex: 1; }
        .back { display: inline-flex; align-items: center; gap: 6px; color: var(--muted); font-weight: 500; }
        .stats { display: grid; grid-template-columns: repeat(auto-fit, minmax(128px, 1fr)); gap: 12px; }
        .stat { display: flex; flex-direction: column; gap: 6px; padding: 14px; border: 1px solid var(--line); border-radius: 12px; background: var(--app); }
        a.stat:hover { border-color: var(--faint); color: inherit; }
        .stat .stat-label { display: flex; align-items: center; gap: 7px; color: var(--muted); font-size: 14px; font-weight: 500; white-space: nowrap; }
        .stat b { font-size: 26px; font-weight: 650; font-variant-numeric: tabular-nums; letter-spacing: -.01em; }
        .cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(460px, 1fr)); gap: 16px; align-items: start; }
        .card { border: 1px solid var(--line); border-radius: 14px; background: var(--app); overflow: hidden; }
        .card-head { display: flex; align-items: center; gap: 10px; padding: 12px 16px; border-bottom: 1px solid var(--line); font-weight: 600; }
        .card-body { padding: 16px; }
        .qmark { width: 18px; height: 18px; border-radius: 5px; flex: none; }
        .qm-0 { background: linear-gradient(135deg, #f43f5e, #f97316); } .qm-1 { background: linear-gradient(135deg, #6366f1, #a855f7); }
        .qm-2 { background: linear-gradient(135deg, #0ea5e9, #22d3ee); } .qm-3 { background: linear-gradient(135deg, #10b981, #84cc16); }
        .qm-4 { background: linear-gradient(135deg, #f59e0b, #facc15); } .qm-5 { background: linear-gradient(135deg, #ec4899, #8b5cf6); }
        .group + .group { border-top: 1px solid var(--line); }
        .group-head { display: flex; align-items: center; gap: 8px; padding: 10px 16px 6px; color: var(--muted); }
        .group-label { font-size: 12.5px; font-weight: 600; letter-spacing: .04em; text-transform: uppercase; color: var(--fg); }
        .group-link { font-size: 13px; color: var(--muted); }
        .rows { list-style: none; margin: 0; padding: 0 8px 8px; }
        .rows.flat { padding: 0; }
        .row { display: flex; align-items: center; gap: 10px; padding: 7px 8px; border-radius: 8px; min-width: 0; }
        .row:hover { background: var(--hover); }
        .rows.flat .row { border-radius: 0; padding: 10px 16px; border-bottom: 1px solid var(--line); }
        .rows.flat .row:last-child { border-bottom: 0; }
        .row-title { font-weight: 500; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; flex: 0 0 auto; max-width: 55%; }
        .row-id { color: var(--faint); font: 12.5px ui-monospace, SFMono-Regular, Consolas, monospace; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; flex: 0 1 auto; min-width: 0; }
        .row-meta { display: inline-flex; align-items: center; gap: 4px; color: var(--muted); font-size: 13px; white-space: nowrap; }
        .row-meta svg { width: 13px; height: 13px; }
        .row-error { color: var(--red); font-size: 13px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; min-width: 0; flex: 0 1 auto; }
        .row-date { color: var(--muted); font-size: 13px; white-space: nowrap; font-variant-numeric: tabular-nums; min-width: 52px; text-align: right; }
        .chip { display: inline-flex; align-items: center; gap: 4px; font-size: 12px; font-weight: 600; color: var(--muted); border: 1px solid var(--line); border-radius: 6px; padding: 1px 7px; background: var(--soft); text-transform: uppercase; letter-spacing: .02em; white-space: nowrap; }
        .chip svg { width: 11px; height: 11px; }
        .si { display: inline-flex; color: var(--gray); }
        .si-Enqueued { color: var(--blue); } .si-Scheduled { color: var(--amber); } .si-Processing { color: var(--orange); }
        .si-Succeeded { color: var(--green); } .si-DeadLettered { color: var(--red); } .si-Awaiting, .si-Cancelled { color: var(--gray); }
        .badge { display: inline-flex; align-items: center; gap: 6px; font-size: 13px; font-weight: 600; border-radius: 999px; padding: 2px 10px 2px 7px; border: 1px solid var(--line); background: var(--soft); }
        .badge svg { width: 14px; height: 14px; }
        .badge span { color: var(--fg); }
        .av { width: 22px; height: 22px; border-radius: 50%; display: grid; place-items: center; font-size: 10.5px; font-weight: 700; color: #fff; flex: none; letter-spacing: .02em; }
        .av-empty { background: transparent; }
        .av-0 { background: linear-gradient(135deg, #f43f5e, #fb923c); } .av-1 { background: linear-gradient(135deg, #6366f1, #a855f7); }
        .av-2 { background: linear-gradient(135deg, #06b6d4, #3b82f6); } .av-3 { background: linear-gradient(135deg, #10b981, #84cc16); }
        .av-4 { background: linear-gradient(135deg, #f59e0b, #ef4444); } .av-5 { background: linear-gradient(135deg, #ec4899, #8b5cf6); }
        .toolbar { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
        .tab { display: inline-flex; align-items: center; gap: 6px; padding: 5px 10px; border: 1px solid var(--line); border-radius: 8px; color: var(--muted); font-weight: 500; background: var(--app); }
        .tab svg { width: 14px; height: 14px; }
        .tab.current { color: var(--fg); background: var(--soft); border-color: var(--faint); }
        form.filter { display: flex; align-items: center; gap: 6px; margin-left: auto; }
        input.field { font: inherit; padding: 5px 10px; border: 1px solid var(--line); border-radius: 8px; background: var(--app); color: var(--fg); width: 180px; }
        button { font: inherit; font-weight: 500; padding: 5px 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--app); color: var(--fg); cursor: pointer; }
        button:hover { border-color: var(--faint); }
        button.primary { background: var(--accent); border-color: var(--accent); color: var(--accent-fg); }
        form.action { display: inline; margin: 0; }
        .list-total { color: var(--muted); font-size: 13px; font-weight: 500; font-variant-numeric: tabular-nums; white-space: nowrap; }
        .pager { display: flex; align-items: center; justify-content: flex-end; gap: 6px; }
        .pager-label { color: var(--muted); font-size: 13px; margin-right: 4px; font-variant-numeric: tabular-nums; }
        .pager .icon-btn { border-color: var(--line); background: var(--app); }
        .pager .icon-btn.disabled { opacity: .35; pointer-events: none; }
        .detail { display: grid; grid-template-columns: minmax(0, 1fr) 320px; gap: 16px; align-items: start; }
        .stack { display: flex; flex-direction: column; gap: 16px; min-width: 0; }
        dl { display: grid; grid-template-columns: max-content 1fr; gap: 10px 16px; margin: 0; }
        dt { color: var(--muted); }
        dd { margin: 0; min-width: 0; overflow-wrap: anywhere; }
        pre { margin: 0; padding: 12px; background: var(--soft); border: 1px solid var(--line); border-radius: 10px; overflow: auto; white-space: pre-wrap; word-break: break-word; font: 13px/1.5 ui-monospace, SFMono-Regular, Consolas, monospace; }
        .timeline { list-style: none; margin: 0; padding: 0; }
        .timeline li { display: grid; grid-template-columns: 20px 1fr; gap: 10px; padding: 0 0 14px; position: relative; }
        .timeline li:not(:last-child)::before { content: ""; position: absolute; left: 7.5px; top: 20px; bottom: 2px; border-left: 1px dashed var(--line); }
        .timeline .when { color: var(--muted); font-size: 13px; margin-left: 8px; }
        .timeline p { margin: 2px 0 0; color: var(--muted); }
        .muted { color: var(--muted); }
        .error { color: var(--red); }
        .empty { padding: 28px 16px; text-align: center; color: var(--muted); }
        .progress { display: flex; width: 140px; height: 6px; border-radius: 999px; background: var(--soft); overflow: hidden; flex: none; }
        .progress .ok { background: var(--green); } .progress .bad { background: var(--red); }
        .login-body { min-height: 100vh; display: grid; place-items: center; background: var(--side); padding: 16px; }
        .login-card { width: 100%; max-width: 380px; background: var(--app); border: 1px solid var(--line); border-radius: 16px; padding: 28px; display: flex; flex-direction: column; gap: 16px; }
        .login-card h1 { margin: 0; font-size: 22px; }
        .form { display: flex; flex-direction: column; gap: 12px; }
        .form label { display: flex; flex-direction: column; gap: 6px; font-weight: 500; }
        .form input.field, .form select.field { width: 100%; }
        .form-inline { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
        select.field { font: inherit; padding: 5px 10px; border: 1px solid var(--line); border-radius: 8px; background: var(--app); color: var(--fg); }
        .alert { padding: 10px 14px; border-radius: 10px; border: 1px solid var(--line); background: var(--soft); }
        .alert.ok { border-color: color-mix(in srgb, var(--green) 40%, var(--line)); color: var(--green); }
        .alert.bad { border-color: color-mix(in srgb, var(--red) 40%, var(--line)); color: var(--red); }
        button.danger { color: var(--red); }
        .account-menu { margin-top: auto; padding-top: 12px; border-top: 1px solid var(--line); }
        .account-menu summary { list-style: none; cursor: pointer; }
        .account-menu summary::-webkit-details-marker { display: none; }
        .account-menu summary small { display: block; color: var(--faint); font-size: 12px; }
        .account-menu .chevron { display: inline-grid; color: var(--faint); transition: transform .15s; }
        .account-menu[open] .chevron { transform: rotate(180deg); }
        .submenu { display: flex; flex-direction: column; gap: 2px; margin: 4px 0 0 14px; padding-left: 8px; border-left: 1px solid var(--line); }
        .submenu form { display: contents; }
        button.nav-item { width: 100%; border: 0; background: none; text-align: left; }
        .card.narrow { max-width: 560px; }
        .collapsed .account-menu .chevron { display: none; }
        .collapsed .submenu { margin-left: 0; padding-left: 0; border-left: 0; }
        .icon-btn { display: inline-grid; place-items: center; width: 30px; height: 30px; border-radius: 8px; color: var(--muted); border: 1px solid transparent; flex: none; }
        .icon-btn:hover { background: var(--hover); color: var(--fg); border-color: var(--line); }
        .collapsed .app { grid-template-columns: 64px minmax(0, 1fr); }
        .collapsed .sidebar { padding: 16px 10px; align-items: center; }
        .collapsed .brand { padding: 4px 0 14px; }
        .collapsed .brand-name, .collapsed .nav-item .label, .collapsed .nav-item .count, .collapsed .side-label, .collapsed .side-foot { display: none; }
        .collapsed .nav-item { justify-content: center; width: 40px; padding: 8px 0; }
        .collapsed .side-gap { height: 14px; }
        @media (max-width: 960px) { .app { grid-template-columns: 1fr; } .sidebar { position: static; height: auto; } .topbar, .views { position: static; } .detail { grid-template-columns: 1fr; } .cards { grid-template-columns: 1fr; } .search { display: none; } }
        """;

    // Inline SVG icons, 16 x 16; strokes use the text color.
    private const string IconOverview = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><rect x=\"2\" y=\"2\" width=\"5\" height=\"5\" rx=\"1.3\"/><rect x=\"9\" y=\"2\" width=\"5\" height=\"5\" rx=\"1.3\"/><rect x=\"2\" y=\"9\" width=\"5\" height=\"5\" rx=\"1.3\"/><rect x=\"9\" y=\"9\" width=\"5\" height=\"5\" rx=\"1.3\"/></svg>";
    private const string IconJobs = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M6 4h8M6 8h8M6 12h8M2.5 4h.01M2.5 8h.01M2.5 12h.01\"/></svg>";
    private const string IconBatches = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M8 2 14 5 8 8 2 5Z\"/><path d=\"m2 8 6 3 6-3M2 11l6 3 6-3\"/></svg>";
    private const string IconRecurring = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M13.3 8A5.3 5.3 0 1 1 11.7 4.2\"/><path d=\"M13.3 2.4v2.9h-2.9\"/></svg>";
    private const string IconServers = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><rect x=\"2\" y=\"2.5\" width=\"12\" height=\"4.5\" rx=\"1.2\"/><rect x=\"2\" y=\"9\" width=\"12\" height=\"4.5\" rx=\"1.2\"/><path d=\"M4.6 4.75h.01M4.6 11.25h.01\"/></svg>";
    private const string IconSearch = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"7\" cy=\"7\" r=\"4.5\"/><path d=\"m10.5 10.5 3 3\"/></svg>";
    private const string IconHash = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M6.5 2 5 14M11 2 9.5 14M2.5 5.8h11M2 10.2h11\"/></svg>";
    private const string IconBack = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M13 8H3M7 4 3 8l4 4\"/></svg>";
    private const string IconSidebar = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><rect x=\"2\" y=\"2.5\" width=\"12\" height=\"11\" rx=\"2\"/><path d=\"M6 2.5v11\"/></svg>";
    private const string IconSun = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"2.8\"/><path d=\"M8 1.5v1.4M8 13.1v1.4M1.5 8h1.4M13.1 8h1.4M3.4 3.4l1 1M11.6 11.6l1 1M3.4 12.6l1-1M11.6 4.4l1-1\"/></svg>";
    private const string IconMoon = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M13.5 9.6A5.6 5.6 0 0 1 6.4 2.5 5.6 5.6 0 1 0 13.5 9.6Z\"/></svg>";
    private const string IconMonitor = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><rect x=\"1.8\" y=\"2.5\" width=\"12.4\" height=\"8.5\" rx=\"1.5\"/><path d=\"M5.5 13.8h5M8 11v2.8\"/></svg>";
    private const string IconPrevious = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"m10 3.5-4.5 4.5 4.5 4.5\"/></svg>";
    private const string IconNext = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"m6 3.5 4.5 4.5-4.5 4.5\"/></svg>";
    private const string IconUsers = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"6\" cy=\"5.5\" r=\"2.5\"/><path d=\"M1.8 13.5c.6-2.3 2.2-3.5 4.2-3.5s3.6 1.2 4.2 3.5M10.5 3.2a2.5 2.5 0 0 1 0 4.6M12 10.2c1.1.5 1.9 1.6 2.2 3.3\"/></svg>";
    private const string IconSignOut = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M6.5 2.5H3.5a1 1 0 0 0-1 1v9a1 1 0 0 0 1 1h3M10.5 11l3-3-3-3M13.5 8H6\"/></svg>";
    private const string IconKey = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"5.5\" cy=\"10.5\" r=\"3\"/><path d=\"m7.7 8.3 5.8-5.8M11.5 4.5l1.5 1.5M10 6l1.2 1.2\"/></svg>";
    private const string IconUser = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"5.5\" r=\"2.8\"/><path d=\"M2.8 14c.7-2.6 2.6-4 5.2-4s4.5 1.4 5.2 4\"/></svg>";
    private const string IconChevron = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"m4 6 4 4 4-4\"/></svg>";
    private const string IconLogo = "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"4.8\"/><path d=\"M8 5.5V8l1.8 1.2\"/></svg>";

    private readonly KairoDashboardOptions _options;
    private readonly string _basePath;
    private readonly DashboardPreferences _preferences;
    private readonly string _currentUrl;
    private readonly UserRecord? _viewer;

    public DashboardPages(KairoDashboardOptions options, string basePath, DashboardPreferences preferences, string currentUrl, UserRecord? viewer)
    {
        _options = options;
        _basePath = basePath;
        _preferences = preferences;
        _currentUrl = currentUrl;
        _viewer = viewer;
    }

    /// <summary>The signed-in account, or null without accounts.</summary>
    public UserRecord? Viewer => _viewer;

    public string AccountUrl => _basePath + "/account";

    public string PasswordUrl => _basePath + "/account/password";

    public string UsersUrl => _basePath + "/users";

    /// <summary>
    /// Whether the viewer may run actions: not on a read-only dashboard, and with accounts only as an admin.
    /// </summary>
    private bool CanAct => !_options.ReadOnly && (_viewer is null || _viewer.Role == UserRole.Admin);

    private bool IsAdmin => _viewer is not null && _viewer.Role == UserRole.Admin;

    /// <summary>The path that dashboard links start with: the app's path base and the dashboard's route prefix.</summary>
    public string BasePath => _basePath;

    public string OverviewUrl => _basePath + "/";

    public string RecurringUrl => _basePath + "/recurring";

    public string ServersUrl => _basePath + "/servers";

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

        BeginPage(html, "Overview", View.Overview, data.Shell, refresh);
        long total = data.Shell.Counts.Sum(count => count.Count);
        html.Raw("<div class=\"page-head\"><h1>Overview</h1><span class=\"sub\">").Number(total).Raw(total == 1 ? " job" : " jobs").Raw(", the newest of each state by queue</span></div>");

        html.Raw("<div class=\"stats\">");
        foreach (JobState state in StatesInOrder)
        {
            long count = data.Shell.Counts.Where(entry => entry.State == state).Sum(entry => entry.Count);
            html.Raw("<a class=\"stat\" href=\"").Text(JobsUrl(state, queue: null, page: 1)).Raw("\"><span class=\"stat-label\">")
                .Raw(StateIcon(state)).Text(StateLabel(state)).Raw("</span><b>").Number(count).Raw("</b></a>");
        }

        html.Raw("</div>");

        if (data.Queues.Count == 0)
        {
            html.Raw("<div class=\"card\"><div class=\"empty\">No jobs yet. Jobs show up here by queue as soon as they are created.</div></div>");
        }
        else
        {
            html.Raw("<div class=\"cards\">");
            foreach (QueueCard card in data.Queues)
            {
                RenderQueueCard(html, card, data.Shell.Now);
            }

            html.Raw("</div>");
        }

        EndPage(html);
        return html.ToString();
    }

    public string Jobs(JobListData data)
    {
        Html html = new Html();
        BeginPage(html, "Jobs", View.Jobs, data.Shell, refreshSeconds: null);

        string? queue = data.Query.Queue;
        long all = data.Shell.Counts.Where(count => queue is null || count.Queue == queue).Sum(count => count.Count);
        html.Raw("<div class=\"page-head\"><h1>Jobs</h1><span class=\"sub\">").Number(all).Raw(" jobs");
        if (queue is not null)
        {
            html.Raw(" in ").Text(queue);
        }

        html.Raw("</span></div>");

        // One tab per state, with the counts of the selected queue, then a plain GET form for the queue.
        html.Raw("<div class=\"toolbar\">");
        StateTab(html, JobsUrl(state: null, queue, page: 1), IconJobs, "All", all, isCurrent: !data.Query.State.HasValue);
        foreach (JobState state in StatesInOrder)
        {
            long count = data.Shell.Counts.Where(entry => entry.State == state && (queue is null || entry.Queue == queue)).Sum(entry => entry.Count);
            StateTab(html, JobsUrl(state, queue, page: 1), StateIcon(state), StateLabel(state), count, isCurrent: data.Query.State == state);
        }

        html.Raw("<form class=\"filter\" method=\"get\" action=\"").Text(_basePath + "/jobs").Raw("\">");
        if (data.Query.State.HasValue)
        {
            html.Raw("<input type=\"hidden\" name=\"state\" value=\"").Text(data.Query.State.Value.ToString()).Raw("\">");
        }

        html.Raw("<input class=\"field\" name=\"queue\" placeholder=\"Queue\" value=\"").Text(queue).Raw("\"><button type=\"submit\">Filter</button>");
        if (queue is not null)
        {
            html.Link(JobsUrl(data.Query.State, queue: null, page: 1), "Clear", "group-link");
        }

        html.Raw("</form></div>");

        string listTitle = "All jobs";
        if (data.Query.State.HasValue)
        {
            listTitle = StateLabel(data.Query.State.Value) + " jobs";
        }

        long matching = data.Shell.Counts
            .Where(entry => (!data.Query.State.HasValue || entry.State == data.Query.State.Value) && (queue is null || entry.Queue == queue))
            .Sum(entry => entry.Count);
        html.Raw("<div class=\"card\">");
        RenderListHead(html, listTitle, data.Page, data.Jobs.Count, matching, data.HasNextPage);
        RenderJobRows(html, data.Jobs, data.Shell.Now, flat: true, emptyText: "No jobs match.");
        html.Raw("</div>");
        RenderPager(html, data.Page, data.HasNextPage, page => JobsUrl(data.Query.State, queue, page));

        EndPage(html);
        return html.ToString();
    }

    public string Job(JobDetailData data)
    {
        JobRecord job = data.Job;
        Html html = new Html();
        BeginPage(html, "Job " + job.Id, View.Jobs, data.Shell, refreshSeconds: null);

        html.Raw("<a class=\"back\" href=\"").Text(JobsUrl(state: null, queue: null, page: 1)).Raw("\">").Raw(IconBack).Raw("Jobs</a>");
        html.Raw("<div class=\"page-head\"><h1>").Text(job.Name).Raw(StateBadge(job.State)).Raw("</h1><span class=\"spacer\"></span>");
        if (CanAct && (job.State == JobState.DeadLettered || job.State == JobState.Cancelled))
        {
            ActionButton(html, JobUrl(job.Id) + "/requeue", "Run again", isPrimary: true);
        }

        html.Raw("</div>");

        html.Raw("<div class=\"detail\"><div class=\"stack\">");

        html.Raw("<section class=\"card\"><div class=\"card-head\">Payload</div><div class=\"card-body\">");
        if (job.Payload is null)
        {
            html.Raw("<span class=\"muted\">None.</span>");
        }
        else if (_options.ShowPayloads)
        {
            html.Raw("<pre>").Text(job.Payload).Raw("</pre>");
        }
        else
        {
            html.Raw("<span class=\"muted\">Hidden. Set ShowPayloads in the dashboard options to show payloads.</span>");
        }

        html.Raw("</div></section>");

        if (job.LastError is not null)
        {
            html.Raw("<section class=\"card\"><div class=\"card-head\">Last error</div><div class=\"card-body\"><p class=\"error\"><b>")
                .Text(job.LastError.Type).Raw("</b>: ").Text(job.LastError.Message).Raw("</p>");
            if (job.LastError.Details is not null)
            {
                html.Raw("<pre>").Text(job.LastError.Details).Raw("</pre>");
            }

            html.Raw("</div></section>");
        }

        html.Raw("<section class=\"card\"><div class=\"card-head\">History</div><div class=\"card-body\"><ol class=\"timeline\">");
        foreach (JobHistoryEntry entry in data.History)
        {
            html.Raw("<li>").Raw(StateIcon(entry.State)).Raw("<div><b>").Text(StateLabel(entry.State)).Raw("</b><span class=\"when\">").Time(entry.At).Raw("</span>");
            if (entry.Owner is not null)
            {
                html.Raw("<span class=\"when\">").Text(entry.Owner).Raw("</span>");
            }

            if (entry.Reason is not null)
            {
                html.Raw("<p>").Text(entry.Reason).Raw("</p>");
            }

            if (entry.Error is not null)
            {
                html.Raw("<p class=\"error\">").Text(entry.Error.Type).Raw(": ").Text(entry.Error.Message).Raw("</p>");
            }

            html.Raw("</div></li>");
        }

        html.Raw("</ol></div></section>");

        if (data.Continuations.Count > 0)
        {
            html.Raw("<section class=\"card\"><div class=\"card-head\">Continuations<span class=\"count\">").Number(data.Continuations.Count).Raw("</span></div>");
            RenderJobRows(html, data.Continuations, data.Shell.Now, flat: true, emptyText: string.Empty);
            html.Raw("</section>");
        }

        html.Raw("</div>");
        RenderJobFacts(html, job);
        html.Raw("</div>");

        EndPage(html);
        return html.ToString();
    }

    public string Batches(BatchListData data)
    {
        Html html = new Html();
        BeginPage(html, "Batches", View.Batches, data.Shell, refreshSeconds: null);
        html.Raw("<div class=\"page-head\"><h1>Batches</h1><span class=\"sub\">Groups of jobs that finish together</span></div>");

        html.Raw("<div class=\"card\">");
        RenderListHead(html, "Batches", data.Page, data.Batches.Count, total: null, data.HasNextPage);
        if (data.Batches.Count == 0)
        {
            html.Raw("<div class=\"empty\">No batches.</div>");
        }
        else
        {
            html.Raw("<ul class=\"rows flat\">");
            foreach (BatchRecord batch in data.Batches)
            {
                html.Raw("<li class=\"row\"><span class=\"si\">").Raw(IconBatches).Raw("</span>")
                    .Link(BatchUrl(batch.Id, page: 1), batch.Id, "row-title mono").Raw(BatchBadge(batch)).Raw("<span class=\"spacer\"></span>");
                RenderProgress(html, batch);
                html.Raw("<span class=\"row-meta\">").Number(batch.SucceededCount + batch.FailedCount).Raw(" / ").Number(batch.JobCount).Raw("</span>");
                ShortTime(html, batch.CreatedAt, data.Shell.Now);
                html.Raw("</li>");
            }

            html.Raw("</ul>");
        }

        html.Raw("</div>");
        RenderPager(html, data.Page, data.HasNextPage, BatchesUrl);

        EndPage(html);
        return html.ToString();
    }

    public string Batch(BatchDetailData data)
    {
        BatchRecord batch = data.Batch;
        Html html = new Html();
        BeginPage(html, "Batch " + batch.Id, View.Batches, data.Shell, refreshSeconds: null);

        html.Raw("<a class=\"back\" href=\"").Text(BatchesUrl(page: 1)).Raw("\">").Raw(IconBack).Raw("Batches</a>");
        html.Raw("<div class=\"page-head\"><h1>Batch <span class=\"mono\">").Text(batch.Id).Raw("</span>").Raw(BatchBadge(batch)).Raw("</h1></div>");

        html.Raw("<div class=\"stats\">");
        StatTile(html, "Jobs", batch.JobCount);
        StatTile(html, "Succeeded", batch.SucceededCount);
        StatTile(html, "Failed", batch.FailedCount);
        StatTile(html, "Left", JobsLeft(batch));
        html.Raw("</div>");

        html.Raw("<div class=\"detail\"><div class=\"stack\"><section class=\"card\">");
        RenderListHead(html, "Jobs", data.Page, data.Jobs.Count, total: null, data.HasNextPage);
        RenderJobRows(html, data.Jobs, data.Shell.Now, flat: true, emptyText: "The jobs of this batch were deleted after their retention.");
        html.Raw("</section>");
        RenderPager(html, data.Page, data.HasNextPage, page => BatchUrl(batch.Id, page));
        html.Raw("</div>");

        html.Raw("<aside class=\"card\"><div class=\"card-head\">Details</div><div class=\"card-body\"><dl>");
        Field(html, "Id").Raw("<span class=\"mono\">").Text(batch.Id).Raw("</span></dd>");
        Field(html, "Progress");
        RenderProgress(html, batch);
        html.Raw("</dd>");
        Field(html, "Created").Time(batch.CreatedAt).Raw("</dd>");
        Field(html, "Completed").Time(batch.CompletedAt).Raw("</dd>");
        html.Raw("</dl></div></aside></div>");

        EndPage(html);
        return html.ToString();
    }

    public string Recurring(RecurringData data)
    {
        Html html = new Html();
        BeginPage(html, "Recurring jobs", View.Recurring, data.Shell, refreshSeconds: null);
        html.Raw("<div class=\"page-head\"><h1>Recurring jobs</h1><span class=\"sub\">The schedules of every application on this storage</span></div>");

        html.Raw("<div class=\"card\">");
        RenderListHead(html, "Recurring jobs", data.Page, data.RecurringJobs.Count, data.Shell.RecurringJobCount, data.HasNextPage);
        if (data.RecurringJobs.Count == 0)
        {
            html.Raw("<div class=\"empty\">No recurring jobs.</div>");
        }
        else
        {
            html.Raw("<ul class=\"rows flat\">");
            foreach (RecurringJobRecord recurring in data.RecurringJobs)
            {
                html.Raw("<li class=\"row\"><span class=\"si si-Scheduled\">").Raw(IconRecurring).Raw("</span><span class=\"row-title\">").Text(recurring.Name).Raw("</span>");
                if (recurring.IsPaused)
                {
                    html.Raw("<span class=\"chip\">Paused</span>");
                }

                string timeZone = "UTC";
                if (recurring.TimeZoneId is not null)
                {
                    timeZone = recurring.TimeZoneId;
                }

                html.Raw("<span class=\"row-meta\">").Text(recurring.JobName).Raw("</span><span class=\"spacer\"></span><code class=\"chip\">").Text(recurring.Cron)
                    .Raw("</code><span class=\"row-meta\">").Text(timeZone).Raw("</span><span class=\"row-meta\">next</span>");
                ShortTime(html, recurring.NextRunAt, data.Shell.Now);
                if (recurring.LastJobId is not null)
                {
                    html.Raw("<a class=\"row-meta\" href=\"").Text(JobUrl(recurring.LastJobId)).Raw("\">last job</a>");
                }

                if (CanAct)
                {
                    string recurringUrl = _basePath + "/recurring/" + Uri.EscapeDataString(recurring.Name);
                    ActionButton(html, recurringUrl + "/trigger", "Run now", isPrimary: false);
                    if (recurring.IsPaused)
                    {
                        ActionButton(html, recurringUrl + "/resume", "Resume", isPrimary: false);
                    }
                    else
                    {
                        ActionButton(html, recurringUrl + "/pause", "Pause", isPrimary: false);
                    }
                }

                html.Raw("</li>");
            }

            html.Raw("</ul>");
        }

        html.Raw("</div>");
        RenderPager(html, data.Page, data.HasNextPage, RecurringPageUrl);
        EndPage(html);
        return html.ToString();
    }

    public string Servers(ServersData data)
    {
        Html html = new Html();
        BeginPage(html, "Servers", View.Servers, data.Shell, refreshSeconds: null);
        html.Raw("<div class=\"page-head\"><h1>Servers</h1><span class=\"sub\">Servers that sent a heartbeat recently</span></div>");

        html.Raw("<div class=\"card\">");
        RenderListHead(html, "Servers", data.Page, data.Servers.Count, data.Shell.ServerCount, data.HasNextPage);
        if (data.Servers.Count == 0)
        {
            html.Raw("<div class=\"empty\">No server is running.</div>");
        }
        else
        {
            html.Raw("<ul class=\"rows flat\">");
            foreach (ServerRecord server in data.Servers)
            {
                html.Raw("<li class=\"row\">").Raw(Avatar(server.Name)).Raw("<span class=\"row-title\">").Text(server.Name).Raw("</span>");
                if (data.LeaderIds.Contains(server.Id))
                {
                    html.Raw("<span class=\"badge\"><span>Leader</span></span>");
                }

                html.Raw("<span class=\"row-meta\">").Text(server.ApplicationName).Raw("</span><span class=\"spacer\"></span>");
                foreach (string queue in server.Queues)
                {
                    QueueChip(html, queue);
                }

                html.Raw("<span class=\"row-meta\">").Number(server.WorkerCount).Raw(" workers</span><span class=\"row-meta\">started</span>");
                ShortTime(html, server.StartedAt, data.Shell.Now);
                html.Raw("<span class=\"row-meta\">heartbeat ").Text(Ago(server.HeartbeatAt, data.Shell.Now)).Raw("</span></li>");
            }

            html.Raw("</ul>");
        }

        html.Raw("</div>");
        RenderPager(html, data.Page, data.HasNextPage, ServersPageUrl);
        EndPage(html);
        return html.ToString();
    }

    /// <summary>The sign-in page: a form on its own, without the frame, since nobody is signed in yet.</summary>
    public string Login(string? returnUrl, bool hasFailed, bool hasAccounts)
    {
        Html html = new Html();
        html.Raw("<!doctype html><html lang=\"en\"");
        if (_preferences.Theme == DashboardTheme.Light)
        {
            html.Raw(" data-theme=\"light\"");
        }
        else if (_preferences.Theme == DashboardTheme.Dark)
        {
            html.Raw(" data-theme=\"dark\"");
        }

        html.Raw("><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>Sign in - ").Text(_options.Title)
            .Raw("</title><style>").Raw(Styles).Raw("</style></head><body class=\"login-body\"><main class=\"login-card\"><div class=\"brand\"><span class=\"logo\">")
            .Raw(IconLogo).Raw("</span>").Text(_options.Title).Raw("</div><h1>Sign in</h1>");

        if (hasFailed)
        {
            html.Raw("<div class=\"alert bad\">The user name or the password is wrong, or the account is locked for a few minutes.</div>");
        }

        if (!hasAccounts)
        {
            html.Raw("<div class=\"alert\">No account exists yet. Set Accounts.InitialAdminPassword in the dashboard options to create the first admin.</div>");
        }

        html.Raw("<form class=\"form\" method=\"post\" action=\"").Text(_basePath + "/login").Raw("\"><input type=\"hidden\" name=\"r\" value=\"").Text(returnUrl)
            .Raw("\"><label>User name<input class=\"field\" name=\"userName\" autocomplete=\"username\" required maxlength=\"64\" autofocus></label>")
            .Raw("<label>Password<input class=\"field\" type=\"password\" name=\"password\" autocomplete=\"current-password\" required maxlength=\"128\"></label>")
            .Raw("<button class=\"primary\" type=\"submit\">Sign in</button></form></main></body></html>");
        return html.ToString();
    }

    public string Account(ShellData shell)
    {
        UserRecord viewer = _viewer!;
        Html html = new Html();
        BeginPage(html, "Your account", View.Account, shell, refreshSeconds: null);
        html.Raw("<div class=\"page-head\"><h1>").Raw(Avatar(viewer.UserName)).Text(viewer.UserName).Raw("<span class=\"badge\"><span>").Text(viewer.Role.ToString()).Raw("</span></span></h1></div>");

        html.Raw("<section class=\"card narrow\"><div class=\"card-head\">Details</div><div class=\"card-body\"><dl>");
        Field(html, "User name").Text(viewer.UserName).Raw("</dd>");
        Field(html, "Role").Text(viewer.Role.ToString()).Raw("</dd>");
        Field(html, "Created").Time(viewer.CreatedAt).Raw("</dd>");
        Field(html, "Last sign-in").Time(viewer.LastSignInAt).Raw("</dd>");
        html.Raw("</dl></div></section>");

        EndPage(html);
        return html.ToString();
    }

    public string ChangePassword(ShellData shell, AccountMessage message)
    {
        Html html = new Html();
        BeginPage(html, "Change password", View.Password, shell, refreshSeconds: null);
        html.Raw("<div class=\"page-head\"><h1>Change password</h1><span class=\"sub\">Your other sessions end when the password changes</span></div>");
        RenderMessage(html, message);

        html.Raw("<section class=\"card narrow\"><div class=\"card-body\"><form class=\"form\" method=\"post\" action=\"")
            .Text(PasswordUrl).Raw("\">")
            .Raw("<label>Current password<input class=\"field\" type=\"password\" name=\"currentPassword\" autocomplete=\"current-password\" required maxlength=\"128\"></label>")
            .Raw("<label>New password<input class=\"field\" type=\"password\" name=\"newPassword\" autocomplete=\"new-password\" required minlength=\"")
            .Number(DashboardAccountOptions.MinimumPasswordLength).Raw("\" maxlength=\"128\"></label>")
            .Raw("<label>Repeat the new password<input class=\"field\" type=\"password\" name=\"confirmPassword\" autocomplete=\"new-password\" required maxlength=\"128\"></label>")
            .Raw("<div><button class=\"primary\" type=\"submit\">Change password</button></div></form></div></section>");

        EndPage(html);
        return html.ToString();
    }

    public string Users(UsersData data)
    {
        Html html = new Html();
        BeginPage(html, "Users", View.Users, data.Shell, refreshSeconds: null);
        html.Raw("<div class=\"page-head\"><h1>Users</h1><span class=\"sub\">Admins run actions and manage accounts; viewers only look</span></div>");
        RenderMessage(html, data.Message);

        html.Raw("<div class=\"card\">");
        RenderListHead(html, "Accounts", data.Page, data.Users.Count, data.Total, data.HasNextPage);
        html.Raw("<ul class=\"rows flat\">");
        foreach (UserRecord user in data.Users)
        {
            RenderUserRow(html, user, data.Shell.Now);
        }

        html.Raw("</ul></div>");
        RenderPager(html, data.Page, data.HasNextPage, page => AddPage(UsersUrl, page));

        html.Raw("<section class=\"card\"><div class=\"card-head\">New account</div><div class=\"card-body\"><form class=\"form-inline\" method=\"post\" action=\"")
            .Text(UsersUrl).Raw("\">")
            .Raw("<input class=\"field\" name=\"userName\" placeholder=\"User name\" aria-label=\"User name\" required maxlength=\"64\" autocomplete=\"off\">")
            .Raw("<input class=\"field\" type=\"password\" name=\"password\" placeholder=\"Password\" aria-label=\"Password\" required minlength=\"")
            .Number(DashboardAccountOptions.MinimumPasswordLength).Raw("\" maxlength=\"128\" autocomplete=\"new-password\">")
            .Raw("<select class=\"field\" name=\"role\" aria-label=\"Role\"><option value=\"Viewer\">Viewer</option><option value=\"Admin\">Admin</option></select>")
            .Raw("<button class=\"primary\" type=\"submit\">Create</button></form></div></section>");

        EndPage(html);
        return html.ToString();
    }

    private void RenderUserRow(Html html, UserRecord user, DateTimeOffset now)
    {
        bool isSelf = _viewer is not null && string.Equals(_viewer.NormalizedUserName, user.NormalizedUserName, StringComparison.Ordinal);
        html.Raw("<li class=\"row\">").Raw(Avatar(user.UserName)).Raw("<span class=\"row-title\">").Text(user.UserName).Raw("</span><span class=\"badge\"><span>")
            .Text(user.Role.ToString()).Raw("</span></span>");
        if (isSelf)
        {
            html.Raw("<span class=\"chip\">You</span>");
        }

        if (user.IsDisabled)
        {
            html.Raw("<span class=\"chip\">Disabled</span>");
        }

        if (user.LockedUntil.HasValue && user.LockedUntil.Value > now)
        {
            html.Raw("<span class=\"chip\">Locked</span>");
        }

        html.Raw("<span class=\"spacer\"></span><span class=\"row-meta\">last sign-in</span>");
        ShortTime(html, user.LastSignInAt, now);

        if (!isSelf)
        {
            string userUrl = UsersUrl + "/" + Uri.EscapeDataString(user.NormalizedUserName);
            html.Raw("<form class=\"form-inline action\" method=\"post\" action=\"").Text(userUrl + "/password")
                .Raw("\"><input class=\"field\" type=\"password\" name=\"password\" placeholder=\"New password\" aria-label=\"New password for ").Text(user.UserName)
                .Raw("\" required minlength=\"").Number(DashboardAccountOptions.MinimumPasswordLength).Raw("\" maxlength=\"128\" autocomplete=\"new-password\"><button type=\"submit\">Set password</button></form>");
            if (user.Role == UserRole.Admin)
            {
                ActionButton(html, userUrl + "/viewer", "Make viewer", isPrimary: false);
            }
            else
            {
                ActionButton(html, userUrl + "/admin", "Make admin", isPrimary: false);
            }

            if (user.IsDisabled)
            {
                ActionButton(html, userUrl + "/enable", "Enable", isPrimary: false);
            }
            else
            {
                ActionButton(html, userUrl + "/disable", "Disable", isPrimary: false);
            }

            html.Raw("<form class=\"action\" method=\"post\" action=\"").Text(userUrl + "/delete").Raw("\"><button class=\"danger\" type=\"submit\">Delete</button></form>");
        }

        html.Raw("</li>");
    }

    /// <summary>The fixed text of an account message; nothing the request sent is shown back.</summary>
    private static void RenderMessage(Html html, AccountMessage message)
    {
        if (message == AccountMessage.None)
        {
            return;
        }

        bool isGood = message is AccountMessage.UserCreated or AccountMessage.RoleChanged or AccountMessage.UserDisabled or AccountMessage.UserEnabled
            or AccountMessage.PasswordReset or AccountMessage.UserDeleted or AccountMessage.PasswordChanged;
        html.Raw(isGood ? "<div class=\"alert ok\">" : "<div class=\"alert bad\">").Text(MessageText(message)).Raw("</div>");
    }

    private static string MessageText(AccountMessage message)
    {
        switch (message)
        {
            case AccountMessage.UserCreated:
                return "The account was created.";
            case AccountMessage.RoleChanged:
                return "The role was changed; the account signs in again.";
            case AccountMessage.UserDisabled:
                return "The account was disabled; its sessions ended.";
            case AccountMessage.UserEnabled:
                return "The account was enabled.";
            case AccountMessage.PasswordReset:
                return "The password was set; the account's sessions ended.";
            case AccountMessage.UserDeleted:
                return "The account was deleted.";
            case AccountMessage.PasswordChanged:
                return "Your password was changed; your other sessions ended.";
            case AccountMessage.InvalidUserName:
                return "A user name has 1 to 64 letters, digits and . _ - @.";
            case AccountMessage.UserNameTaken:
                return "An account with this user name exists.";
            case AccountMessage.PasswordTooShort:
                return "A password has at least " + DashboardAccountOptions.MinimumPasswordLength.ToString(CultureInfo.InvariantCulture) + " characters.";
            case AccountMessage.PasswordTooLong:
                return "A password has at most " + DashboardAccountOptions.MaximumPasswordLength.ToString(CultureInfo.InvariantCulture) + " characters.";
            case AccountMessage.PasswordsDiffer:
                return "The two new passwords differ.";
            case AccountMessage.WrongPassword:
                return "The current password is wrong.";
            case AccountMessage.NotYourself:
                return "You cannot change your own role or status, or delete yourself.";
            case AccountMessage.LastAdmin:
                return "At least one enabled admin must remain.";
            case AccountMessage.UserNotFound:
                return "The account does not exist.";
            default:
                return string.Empty;
        }
    }

    public string NotFound(ShellData shell, string id)
    {
        Html html = new Html();
        BeginPage(html, "Not found", View.None, shell, refreshSeconds: null);
        html.Raw("<div class=\"card\"><div class=\"empty\">No job or batch has the id <span class=\"mono\">").Text(id).Raw("</span>.</div></div>");
        EndPage(html);
        return html.ToString();
    }

    public string RecurringPageUrl(int page)
    {
        return AddPage(RecurringUrl, page);
    }

    public string ServersPageUrl(int page)
    {
        return AddPage(ServersUrl, page);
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

    public string JobUrl(string jobId)
    {
        return _basePath + "/jobs/" + Uri.EscapeDataString(jobId);
    }

    private void RenderQueueCard(Html html, QueueCard card, DateTimeOffset now)
    {
        html.Raw("<section class=\"card\"><div class=\"card-head\"><span class=\"qmark qm-").Raw(ColorIndex(card.Queue)).Raw("\"></span>")
            .Link(JobsUrl(state: null, card.Queue, page: 1), card.Queue).Raw("<span class=\"count\">").Number(card.Total)
            .Raw("</span><span class=\"spacer\"></span>").Link(JobsUrl(state: null, card.Queue, page: 1), "All jobs", "group-link").Raw("</div>");

        foreach (QueueSection section in card.Sections)
        {
            html.Raw("<div class=\"group\"><div class=\"group-head\">").Raw(IconHash).Raw("<span class=\"group-label\">").Text(StateLabel(section.State))
                .Raw("</span><span class=\"count\">").Number(section.Count).Raw("</span><span class=\"spacer\"></span>")
                .Link(JobsUrl(section.State, card.Queue, page: 1), "View all", "group-link").Raw("</div>");
            RenderJobRows(html, section.Jobs, now, flat: false, emptyText: string.Empty);
            html.Raw("</div>");
        }

        html.Raw("</section>");
    }

    /// <summary>Jobs as rows: state icon, name, id, attempts, last error, queue, date and the server that runs it.</summary>
    private void RenderJobRows(Html html, IReadOnlyList<JobRecord> jobs, DateTimeOffset now, bool flat, string emptyText)
    {
        if (jobs.Count == 0)
        {
            if (emptyText.Length > 0)
            {
                html.Raw("<div class=\"empty\">").Text(emptyText).Raw("</div>");
            }

            return;
        }

        if (flat)
        {
            html.Raw("<ul class=\"rows flat\">");
        }
        else
        {
            html.Raw("<ul class=\"rows\">");
        }

        foreach (JobRecord job in jobs)
        {
            html.Raw("<li class=\"row\">").Raw(StateIcon(job.State)).Link(JobUrl(job.Id), job.Name, "row-title").Raw("<span class=\"row-id\">").Text(job.Id).Raw("</span>");
            if (job.Attempt > 1)
            {
                html.Raw("<span class=\"row-meta\" title=\"Attempt\">").Raw(IconRecurring).Number(job.Attempt).Raw("/").Number(job.MaxAttempts).Raw("</span>");
            }

            if (job.LastError is not null)
            {
                html.Raw("<span class=\"row-error\">").Text(Shorten(job.LastError.Message, 120)).Raw("</span>");
            }

            html.Raw("<span class=\"spacer\"></span>");
            QueueChip(html, job.Queue);

            DateTimeOffset shown = job.DueAt;
            if (job.CompletedAt.HasValue)
            {
                shown = job.CompletedAt.Value;
            }

            ShortTime(html, shown, now);
            if (job.LeaseOwner is not null)
            {
                html.Raw(Avatar(job.LeaseOwner));
            }
            else
            {
                html.Raw("<span class=\"av av-empty\"></span>");
            }

            html.Raw("</li>");
        }

        html.Raw("</ul>");
    }

    private void RenderJobFacts(Html html, JobRecord job)
    {
        html.Raw("<aside class=\"card\"><div class=\"card-head\">Details</div><div class=\"card-body\"><dl>");
        Field(html, "Id").Raw("<span class=\"mono\">").Text(job.Id).Raw("</span></dd>");
        Field(html, "Queue");
        QueueChip(html, job.Queue);
        html.Raw("</dd>");
        Field(html, "Attempt").Number(job.Attempt).Raw(" of ").Number(job.MaxAttempts).Raw("</dd>");
        Field(html, "Created").Time(job.CreatedAt).Raw("</dd>");
        Field(html, "Due").Time(job.DueAt).Raw("</dd>");
        Field(html, "Completed").Time(job.CompletedAt).Raw("</dd>");
        if (job.LeaseOwner is not null)
        {
            Field(html, "Running on").Text(job.LeaseOwner).Raw(" until ").Time(job.LeaseExpiresAt).Raw("</dd>");
        }

        if (job.ParentJobId is not null)
        {
            Field(html, "Continues after").Link(JobUrl(job.ParentJobId), job.ParentJobId, "mono").Raw(" when it ").Text(DescribeCondition(job.ContinueWhen)).Raw("</dd>");
        }

        if (job.ParentBatchId is not null)
        {
            Field(html, "Continues after batch").Link(BatchUrl(job.ParentBatchId, page: 1), job.ParentBatchId, "mono").Raw(" when it ").Text(DescribeBatchCondition(job.ContinueWhen)).Raw("</dd>");
        }

        if (job.BatchId is not null)
        {
            Field(html, "Batch").Link(BatchUrl(job.BatchId, page: 1), job.BatchId, "mono").Raw("</dd>");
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

        html.Raw("</dl></div></aside>");
    }

    private void QueueChip(Html html, string queue)
    {
        html.Raw("<a class=\"chip\" href=\"").Text(JobsUrl(state: null, queue, page: 1)).Raw("\">").Raw(IconHash).Text(queue).Raw("</a>");
    }

    private void BeginPage(Html html, string title, View view, ShellData shell, string? refreshSeconds)
    {
        html.Raw("<!doctype html><html lang=\"en\"");
        if (_preferences.Theme == DashboardTheme.Light)
        {
            html.Raw(" data-theme=\"light\"");
        }
        else if (_preferences.Theme == DashboardTheme.Dark)
        {
            html.Raw(" data-theme=\"dark\"");
        }

        if (_preferences.IsSidebarCollapsed)
        {
            html.Raw(" class=\"collapsed\"");
        }

        html.Raw("><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        if (refreshSeconds is not null)
        {
            html.Raw("<meta http-equiv=\"refresh\" content=\"").Text(refreshSeconds).Raw("\">");
        }

        html.Raw("<title>").Text(title).Raw(" - ").Text(_options.Title).Raw("</title><style>").Raw(Styles).Raw("</style></head><body><div class=\"app\">");
        RenderSidebar(html, view, shell);

        string sidebarLabel = "Collapse the sidebar";
        if (_preferences.IsSidebarCollapsed)
        {
            sidebarLabel = "Expand the sidebar";
        }

        html.Raw("<div class=\"main\"><header class=\"topbar\">");
        IconButton(html, PreferenceUrl("sidebar"), IconSidebar, sidebarLabel);
        html.Raw("<div class=\"crumbs\">").Raw(ViewIcon(view)).Text(_options.Title).Raw("<span>/</span><b>").Text(title)
            .Raw("</b></div><form class=\"search\" method=\"get\" action=\"").Text(_basePath + "/search").Raw("\">").Raw(IconSearch)
            .Raw("<input name=\"q\" placeholder=\"Open a job or batch by id\" aria-label=\"Job or batch id\"></form>");
        DashboardTheme nextTheme = DashboardPreferences.Next(_preferences.Theme);
        string themeLabel = "Theme: " + ThemeName(_preferences.Theme) + ". Switch to " + ThemeName(nextTheme);
        IconButton(html, PreferenceUrl("theme"), ThemeIcon(_preferences.Theme), themeLabel);
        if (refreshSeconds is not null)
        {
            html.Raw("<span class=\"pill\"><span class=\"dot\"></span>Live, every ").Text(refreshSeconds).Raw("s</span>");
        }

        html.Raw("</header><nav class=\"views\">");
        ViewTab(html, View.Overview, view, OverviewUrl, IconOverview, "Overview");
        ViewTab(html, View.Jobs, view, JobsUrl(state: null, queue: null, page: 1), IconJobs, "Jobs");
        ViewTab(html, View.Batches, view, BatchesUrl(page: 1), IconBatches, "Batches");
        ViewTab(html, View.Recurring, view, RecurringUrl, IconRecurring, "Recurring");
        ViewTab(html, View.Servers, view, ServersUrl, IconServers, "Servers");
        html.Raw("</nav><main class=\"content\">");
    }

    private void RenderSidebar(Html html, View view, ShellData shell)
    {
        long total = shell.Counts.Sum(count => count.Count);
        html.Raw("<aside class=\"sidebar\"><div class=\"brand\"><span class=\"logo\">").Raw(IconLogo).Raw("</span><span class=\"brand-name\">").Text(_options.Title).Raw("</span></div>");

        NavItem(html, OverviewUrl, IconOverview, "Overview", count: null, view == View.Overview);
        NavItem(html, JobsUrl(state: null, queue: null, page: 1), IconJobs, "Jobs", total, view == View.Jobs);
        NavItem(html, BatchesUrl(page: 1), IconBatches, "Batches", count: null, view == View.Batches);
        NavItem(html, RecurringUrl, IconRecurring, "Recurring jobs", shell.RecurringJobCount, view == View.Recurring);
        NavItem(html, ServersUrl, IconServers, "Servers", shell.ServerCount, view == View.Servers);
        if (IsAdmin)
        {
            NavItem(html, UsersUrl, IconUsers, "Users", count: null, view == View.Users);
        }

        html.Raw("<div class=\"side-label\">States</div>");
        foreach (JobState state in StatesInOrder)
        {
            long count = shell.Counts.Where(entry => entry.State == state).Sum(entry => entry.Count);
            NavItem(html, JobsUrl(state, queue: null, page: 1), StateIcon(state), StateLabel(state), count, isCurrent: false);
        }

        List<string> queues = shell.Counts.Select(count => count.Queue).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (queues.Count > 0)
        {
            html.Raw("<div class=\"side-label\">Queues</div>");
            foreach (string queue in queues)
            {
                long count = shell.Counts.Where(entry => entry.Queue == queue).Sum(entry => entry.Count);
                NavItem(html, JobsUrl(state: null, queue, page: 1), IconHash, queue, count, isCurrent: false);
            }
        }

        if (_viewer is not null)
        {
            RenderAccountMenu(html, view, _viewer);
        }

        if (_options.ReadOnly)
        {
            html.Raw("<div class=\"side-foot\"><span class=\"pill\">Read-only</span></div>");
        }

        html.Raw("</aside>");
    }

    /// <summary>
    /// The account at the foot of the sidebar; clicking it opens its items. A details element does this without
    /// script, and it starts open on the account's own pages.
    /// </summary>
    private void RenderAccountMenu(Html html, View view, UserRecord viewer)
    {
        bool isOnAccountPage = view == View.Account || view == View.Password;
        html.Raw("<details class=\"account-menu\"");
        if (isOnAccountPage)
        {
            html.Raw(" open");
        }

        html.Raw("><summary class=\"nav-item\" title=\"").Text(viewer.UserName).Raw("\">").Raw(Avatar(viewer.UserName)).Raw("<span class=\"label\">")
            .Text(viewer.UserName).Raw("<small>").Text(viewer.Role.ToString()).Raw("</small></span><span class=\"chevron\">").Raw(IconChevron)
            .Raw("</span></summary><div class=\"submenu\">");
        NavItem(html, AccountUrl, IconUser, "Your account", count: null, view == View.Account);
        NavItem(html, PasswordUrl, IconKey, "Change password", count: null, view == View.Password);
        html.Raw("<form method=\"post\" action=\"").Text(_basePath + "/logout").Raw("\"><button class=\"nav-item\" type=\"submit\" title=\"Sign out\">")
            .Raw(IconSignOut).Raw("<span class=\"label\">Sign out</span></button></form></div></details>");
    }

    private static void NavItem(Html html, string href, string icon, string label, long? count, bool isCurrent)
    {
        html.Raw("<a class=\"nav-item");
        if (isCurrent)
        {
            html.Raw(" current");
        }

        html.Raw("\" href=\"").Text(href).Raw("\" title=\"").Text(label).Raw("\">").Raw(icon).Raw("<span class=\"label\">").Text(label).Raw("</span>");
        if (count.HasValue)
        {
            html.Raw("<span class=\"count\">").Raw(CompactNumber(count.Value)).Raw("</span>");
        }

        html.Raw("</a>");
    }

    private static void ViewTab(Html html, View tab, View current, string href, string icon, string label)
    {
        html.Raw("<a href=\"").Text(href).Raw("\"");
        if (tab == current)
        {
            html.Raw(" class=\"current\"");
        }

        html.Raw(">").Raw(icon).Text(label).Raw("</a>");
    }

    private static void StateTab(Html html, string href, string icon, string label, long count, bool isCurrent)
    {
        html.Raw("<a class=\"tab");
        if (isCurrent)
        {
            html.Raw(" current");
        }

        html.Raw("\" href=\"").Text(href).Raw("\">").Raw(icon).Text(label).Raw("<span class=\"count\">").Number(count).Raw("</span></a>");
    }

    private static void StatTile(Html html, string label, long value)
    {
        html.Raw("<div class=\"stat\"><span class=\"stat-label\">").Text(label).Raw("</span><b>").Number(value).Raw("</b></div>");
    }

    private static string ViewIcon(View view)
    {
        switch (view)
        {
            case View.Jobs:
                return IconJobs;
            case View.Batches:
                return IconBatches;
            case View.Recurring:
                return IconRecurring;
            case View.Servers:
                return IconServers;
            case View.Users:
                return IconUsers;
            default:
                return IconOverview;
        }
    }

    /// <summary>The state icon with its color; the state name is an enum value, never data from storage.</summary>
    private static string StateIcon(JobState state)
    {
        return "<span class=\"si si-" + state.ToString() + "\" title=\"" + StateLabel(state) + "\">" + StateIconSvg(state) + "</span>";
    }

    private static string StateIconSvg(JobState state)
    {
        switch (state)
        {
            case JobState.Enqueued:
                return "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"5.5\"/><circle cx=\"8\" cy=\"8\" r=\"2.2\" fill=\"currentColor\" stroke=\"none\"/></svg>";
            case JobState.Scheduled:
                return "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"5.5\"/><path d=\"M8 5.2V8l1.9 1.3\"/></svg>";
            case JobState.Processing:
                return "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"2.6\"/><path d=\"M8 1.6v1.5M8 12.9v1.5M1.6 8h1.5M12.9 8h1.5M3.5 3.5l1 1M11.5 11.5l1 1M3.5 12.5l1-1M11.5 4.5l1-1\"/></svg>";
            case JobState.Succeeded:
                return "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"6.3\" fill=\"currentColor\" stroke=\"none\"/><path d=\"m5.3 8.2 1.8 1.8 3.6-3.7\" stroke=\"#fff\" stroke-width=\"1.8\"/></svg>";
            case JobState.DeadLettered:
                return "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M8 1.8 14.6 13.6H1.4Z\" fill=\"currentColor\" stroke=\"none\"/><path d=\"M8 6.2v3.3M8 11.6h.01\" stroke=\"#fff\" stroke-width=\"1.8\"/></svg>";
            case JobState.Cancelled:
                return "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"5.5\"/><path d=\"m4.2 11.8 7.6-7.6\"/></svg>";
            default:
                return "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><circle cx=\"8\" cy=\"8\" r=\"5.5\" stroke-dasharray=\"2 2.2\"/></svg>";
        }
    }

    private static string StateBadge(JobState state)
    {
        return "<span class=\"badge si-" + state.ToString() + "\">" + StateIconSvg(state) + "<span>" + StateLabel(state) + "</span></span>";
    }

    /// <summary>Running while jobs are left, then Succeeded or Failed; styled like the job states.</summary>
    private static string BatchBadge(BatchRecord batch)
    {
        // Fixed words and classes, never data from storage, so they are safe as markup.
        if (!batch.CompletedAt.HasValue)
        {
            return "<span class=\"badge si-Processing\">" + StateIconSvg(JobState.Processing) + "<span>Running</span></span>";
        }

        if (batch.FailedCount == 0)
        {
            return "<span class=\"badge si-Succeeded\">" + StateIconSvg(JobState.Succeeded) + "<span>Succeeded</span></span>";
        }

        return "<span class=\"badge si-DeadLettered\">" + StateIconSvg(JobState.DeadLettered) + "<span>Failed</span></span>";
    }

    private static void RenderProgress(Html html, BatchRecord batch)
    {
        double succeeded = Percent(batch.SucceededCount, batch.JobCount);
        double failed = Percent(batch.FailedCount, batch.JobCount);
        html.Raw("<span class=\"progress\" title=\"").Number(batch.SucceededCount).Raw(" succeeded, ").Number(batch.FailedCount).Raw(" failed\"><span class=\"ok\" style=\"width:")
            .Raw(succeeded.ToString("0.#", CultureInfo.InvariantCulture)).Raw("%\"></span><span class=\"bad\" style=\"width:")
            .Raw(failed.ToString("0.#", CultureInfo.InvariantCulture)).Raw("%\"></span></span>");
    }

    private static double Percent(int part, int whole)
    {
        if (whole <= 0)
        {
            return 0;
        }

        return Math.Clamp(part * 100.0 / whole, 0, 100);
    }

    private static int JobsLeft(BatchRecord batch)
    {
        return batch.JobCount - batch.SucceededCount - batch.FailedCount;
    }

    /// <summary>The initials of a server name on a color that stays the same for that name.</summary>
    private static string Avatar(string name)
    {
        return "<span class=\"av av-" + ColorIndex(name) + "\" title=\"" + WebUtility.HtmlEncode(name) + "\">" + WebUtility.HtmlEncode(Initials(name)) + "</span>";
    }

    private static string Initials(string name)
    {
        List<char> letters = new List<char>();
        bool atWordStart = true;
        foreach (char character in name)
        {
            if (!char.IsLetterOrDigit(character))
            {
                atWordStart = true;
                continue;
            }

            if (atWordStart && letters.Count < 2)
            {
                letters.Add(char.ToUpperInvariant(character));
            }

            atWordStart = false;
        }

        if (letters.Count == 0)
        {
            return "?";
        }

        return new string(letters.ToArray());
    }

    /// <summary>One of six colors, chosen from the text, so a queue or a server keeps its color.</summary>
    private static string ColorIndex(string text)
    {
        int hash = 0;
        foreach (char character in text)
        {
            hash = unchecked((hash * 31) + character);
        }

        int index = ((hash % 6) + 6) % 6;
        return index.ToString(CultureInfo.InvariantCulture);
    }

    private static string CompactNumber(long value)
    {
        if (value < 10_000)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        if (value < 1_000_000)
        {
            return (value / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        }

        return (value / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M";
    }

    /// <summary>A short time: the hour today, the day this year, or the full date; the exact time is in the title.</summary>
    private static void ShortTime(Html html, DateTimeOffset? time, DateTimeOffset now)
    {
        if (!time.HasValue)
        {
            html.Raw("<span class=\"row-date\">-</span>");
            return;
        }

        DateTimeOffset utc = time.Value.ToUniversalTime();
        DateTimeOffset utcNow = now.ToUniversalTime();
        string format = "MMM d, yyyy";
        if (utc.Date == utcNow.Date)
        {
            format = "HH:mm:ss";
        }
        else if (utc.Year == utcNow.Year)
        {
            format = "MMM d";
        }

        string iso = utc.ToString("O", CultureInfo.InvariantCulture);
        string full = utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
        html.Raw("<time class=\"row-date\" datetime=\"").Text(iso).Raw("\" title=\"").Text(full).Raw("\">")
            .Text(utc.ToString(format, CultureInfo.InvariantCulture)).Raw("</time>");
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

    /// <summary>A button that posts to <paramref name="action"/>; the endpoint redirects back to a page.</summary>
    private static void ActionButton(Html html, string action, string label, bool isPrimary)
    {
        html.Raw("<form class=\"action\" method=\"post\" action=\"").Text(action).Raw("\"><button type=\"submit\"");
        if (isPrimary)
        {
            html.Raw(" class=\"primary\"");
        }

        html.Raw(">").Text(label).Raw("</button></form>");
    }

    private static Html Field(Html html, string name)
    {
        return html.Raw("<dt>").Text(name).Raw("</dt><dd>");
    }

    /// <summary>
    /// The head of a list: its title, and on the right the rows shown and the total, such as "11–20 of 26". When the
    /// storage cannot count the rows (<paramref name="total"/> is null), the total is exact on the last page, and
    /// "more than" the rows so far on the pages before it.
    /// </summary>
    private void RenderListHead(Html html, string title, int page, int shownCount, long? total, bool hasNextPage)
    {
        html.Raw("<div class=\"card-head\">").Text(title).Raw("<span class=\"spacer\"></span><span class=\"list-total\">");
        if (shownCount == 0)
        {
            html.Raw("No records");
        }
        else
        {
            long first = ((long)(page - 1) * _options.PageSize) + 1;
            long last = first + shownCount - 1;
            html.Number(first).Raw("&#8211;").Number(last).Raw(" of ");
            if (total.HasValue)
            {
                html.Number(Math.Max(total.Value, last));
            }
            else if (hasNextPage)
            {
                html.Raw("more than ").Number(last);
            }
            else
            {
                html.Number(last);
            }
        }

        html.Raw("</span></div>");
    }

    /// <summary>
    /// The page number with a previous and a next button; a button with no page to go to is shown dimmed. Nothing
    /// is shown when everything fits on one page. <paramref name="pageUrl"/> builds the link of a page.
    /// </summary>
    private static void RenderPager(Html html, int page, bool hasNextPage, Func<int, string> pageUrl)
    {
        if (page <= 1 && !hasNextPage)
        {
            return;
        }

        html.Raw("<nav class=\"pager\" aria-label=\"Pages\"><span class=\"pager-label\">Page ").Number(page).Raw("</span>");
        PagerButton(html, page > 1, pageUrl(Math.Max(1, page - 1)), "prev", "Previous page", IconPrevious);
        PagerButton(html, hasNextPage, pageUrl(page + 1), "next", "Next page", IconNext);
        html.Raw("</nav>");
    }

    private static void PagerButton(Html html, bool isEnabled, string href, string relation, string label, string icon)
    {
        if (!isEnabled)
        {
            html.Raw("<span class=\"icon-btn disabled\" aria-hidden=\"true\">").Raw(icon).Raw("</span>");
            return;
        }

        html.Raw("<a class=\"icon-btn\" href=\"").Text(href).Raw("\" rel=\"").Raw(relation).Raw("\" title=\"").Text(label)
            .Raw("\" aria-label=\"").Text(label).Raw("\">").Raw(icon).Raw("</a>");
    }

    private static string AddPage(string url, int page)
    {
        if (page <= 1)
        {
            return url;
        }

        return url + "?page=" + page.ToString(CultureInfo.InvariantCulture);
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

    private static string Shorten(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, maxLength), "…");
    }

    private static void EndPage(Html html)
    {
        html.Raw("</main></div></div></body></html>");
    }

    /// <summary>A link that changes a display choice on the server, then comes back to this page.</summary>
    private string PreferenceUrl(string preference)
    {
        return _basePath + "/prefs/" + preference + "?r=" + Uri.EscapeDataString(_currentUrl);
    }

    private static void IconButton(Html html, string href, string icon, string label)
    {
        html.Raw("<a class=\"icon-btn\" href=\"").Text(href).Raw("\" title=\"").Text(label).Raw("\" aria-label=\"").Text(label).Raw("\">").Raw(icon).Raw("</a>");
    }

    private static string ThemeIcon(DashboardTheme theme)
    {
        switch (theme)
        {
            case DashboardTheme.Light:
                return IconSun;
            case DashboardTheme.Dark:
                return IconMoon;
            default:
                return IconMonitor;
        }
    }

    private static string ThemeName(DashboardTheme theme)
    {
        switch (theme)
        {
            case DashboardTheme.Light:
                return "light";
            case DashboardTheme.Dark:
                return "dark";
            default:
                return "system";
        }
    }

    /// <summary>The page a view tab and a sidebar item stand for.</summary>
    private enum View
    {
        None,
        Overview,
        Jobs,
        Batches,
        Recurring,
        Servers,
        Account,
        Users,
        Password,
    }
}

/// <summary>What every page shows in its frame: the job counts, how many servers and recurring jobs, and the time.</summary>
internal sealed record ShellData(IReadOnlyList<JobCount> Counts, int ServerCount, int RecurringJobCount, DateTimeOffset Now);

/// <summary>What the overview page shows: a card for each of the busiest queues.</summary>
internal sealed record OverviewData(ShellData Shell, IReadOnlyList<QueueCard> Queues);

/// <summary>A queue on the overview, with a section for each state that has jobs.</summary>
internal sealed record QueueCard(string Queue, long Total, IReadOnlyList<QueueSection> Sections);

/// <summary>The newest jobs of one state in a queue, and how many it has.</summary>
internal sealed record QueueSection(JobState State, long Count, IReadOnlyList<JobRecord> Jobs);

/// <summary>What one page of the job list shows.</summary>
internal sealed record JobListData(ShellData Shell, JobQuery Query, IReadOnlyList<JobRecord> Jobs, int Page, bool HasNextPage);

/// <summary>What the page of one job shows.</summary>
internal sealed record JobDetailData(ShellData Shell, JobRecord Job, IReadOnlyList<JobHistoryEntry> History, IReadOnlyList<JobRecord> Continuations);

/// <summary>What one page of the batch list shows.</summary>
internal sealed record BatchListData(ShellData Shell, IReadOnlyList<BatchRecord> Batches, int Page, bool HasNextPage);

/// <summary>What the page of one batch shows: the batch and one page of its jobs.</summary>
internal sealed record BatchDetailData(ShellData Shell, BatchRecord Batch, IReadOnlyList<JobRecord> Jobs, int Page, bool HasNextPage);

/// <summary>What the recurring jobs page shows.</summary>
internal sealed record RecurringData(ShellData Shell, IReadOnlyList<RecurringJobRecord> RecurringJobs, int Page, bool HasNextPage);

/// <summary>What the users page shows: one page of the accounts, how many there are, and the result of the last change.</summary>
internal sealed record UsersData(ShellData Shell, IReadOnlyList<UserRecord> Users, int Total, int Page, bool HasNextPage, AccountMessage Message);

/// <summary>What the servers page shows, with the ids of the servers that lead their application.</summary>
internal sealed record ServersData(ShellData Shell, IReadOnlyList<ServerRecord> Servers, IReadOnlySet<string> LeaderIds, int Page, bool HasNextPage);
