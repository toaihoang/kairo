using Microsoft.AspNetCore.Http;

namespace Kairo.Dashboard.Internal;

/// <summary>The color theme of the dashboard: the system's, or always light or dark.</summary>
internal enum DashboardTheme
{
    System,
    Light,
    Dark,
}

/// <summary>
/// The viewer's display choices, kept in cookies: whether the sidebar is collapsed, and the theme. The links that
/// change them go through the server, since the pages have no script.
/// </summary>
internal sealed record DashboardPreferences(bool IsSidebarCollapsed, DashboardTheme Theme)
{
    public const string SidebarCookie = "kairo_sidebar";
    public const string ThemeCookie = "kairo_theme";

    private const string Collapsed = "collapsed";

    public static DashboardPreferences Read(HttpRequest request)
    {
        string? sidebar = request.Cookies[SidebarCookie];
        bool isSidebarCollapsed = string.Equals(sidebar, Collapsed, StringComparison.Ordinal);

        DashboardTheme theme = DashboardTheme.System;
        string? themeText = request.Cookies[ThemeCookie];
        if (themeText is not null && Enum.TryParse(themeText, ignoreCase: true, out DashboardTheme parsed) && Enum.IsDefined(parsed))
        {
            theme = parsed;
        }

        return new DashboardPreferences(isSidebarCollapsed, theme);
    }

    /// <summary>The theme after <paramref name="theme"/> in the cycle System, Light, Dark.</summary>
    public static DashboardTheme Next(DashboardTheme theme)
    {
        switch (theme)
        {
            case DashboardTheme.System:
                return DashboardTheme.Light;
            case DashboardTheme.Light:
                return DashboardTheme.Dark;
            default:
                return DashboardTheme.System;
        }
    }

    /// <summary>Stores the choices for a year, for the dashboard's paths only, never sent to scripts or other sites.</summary>
    public void Write(HttpContext context, string basePath)
    {
        CookieOptions options = new CookieOptions
        {
            Path = CookiePath(basePath),
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            MaxAge = TimeSpan.FromDays(365),
            IsEssential = true,
        };

        string sidebar = "expanded";
        if (IsSidebarCollapsed)
        {
            sidebar = Collapsed;
        }

        context.Response.Cookies.Append(SidebarCookie, sidebar, options);
        context.Response.Cookies.Append(ThemeCookie, Theme.ToString().ToLowerInvariant(), options);
    }

    private static string CookiePath(string basePath)
    {
        if (basePath.Length == 0)
        {
            return "/";
        }

        return basePath;
    }
}
