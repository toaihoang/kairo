using System.Net;
using System.Text;
using Kairo.Dashboard.Internal;
using Kairo.Storage;
using Kairo.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Kairo.Dashboard.Tests;

/// <summary>Dashboard accounts: signing in, roles, managing accounts, and the sessions they end.</summary>
public sealed class AccountTests : IAsyncDisposable
{
    private const string AdminPassword = "first-admin-password";

    private readonly InMemoryJobStorage _storage = new InMemoryJobStorage();
    private WebApplication? _app;

    [Fact]
    public async Task SignedOut_PagesAskToSignIn_AndFormsAreRefused()
    {
        await StartAsync();
        Browser browser = new Browser(this);

        Response page = await browser.GetAsync("/kairo/jobs?state=Succeeded");
        Assert.Equal(HttpStatusCode.SeeOther, page.Status);
        Assert.Equal("/kairo/login?r=%2Fkairo%2Fjobs%3Fstate%3DSucceeded", page.Location);

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync("/kairo/recurring/any/pause")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync("/kairo/users", ("userName", "x"), ("password", "long-password"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/kairo/login")).Status);
    }

    [Fact]
    public async Task InitialAdmin_SignsIn_AndComesBackToTheRequestedPage()
    {
        await StartAsync();
        Browser browser = new Browser(this);

        Response signIn = await browser.SignInAsync("admin", AdminPassword, returnUrl: "/kairo/jobs");

        Assert.Equal(HttpStatusCode.SeeOther, signIn.Status);
        Assert.Equal("/kairo/jobs", signIn.Location);
        Assert.Contains("httponly", signIn.SetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/kairo", signIn.SetCookie, StringComparison.OrdinalIgnoreCase);

        Response jobs = await browser.GetAsync("/kairo/jobs");
        Assert.Equal(HttpStatusCode.OK, jobs.Status);
        Assert.Contains("<small>Admin</small>", jobs.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/kairo/users\"", jobs.Body, StringComparison.Ordinal);

        UserRecord? admin = await _storage.GetUserAsync("ADMIN", CancellationToken.None);
        Assert.NotNull(admin);
        Assert.NotNull(admin.LastSignInAt);
        Assert.DoesNotContain(AdminPassword, admin.PasswordHash, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example/")]
    [InlineData("/elsewhere")]
    public async Task SignIn_OnlyComesBackToDashboardPages(string returnUrl)
    {
        await StartAsync();

        Response signIn = await new Browser(this).SignInAsync("admin", AdminPassword, returnUrl);

        Assert.Equal("/kairo/", signIn.Location);
    }

    [Fact]
    public async Task WrongPassword_FailsWithTheSameMessageAsAnUnknownName_AndFiveFailuresLockTheAccount()
    {
        await StartAsync();
        Browser browser = new Browser(this);

        Response wrongPassword = await browser.SignInAsync("admin", "not-the-password");
        Response unknownName = await browser.SignInAsync("nobody", "not-the-password");
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.Status);
        Assert.Equal(HttpStatusCode.BadRequest, unknownName.Status);
        Assert.Contains("The user name or the password is wrong", wrongPassword.Body, StringComparison.Ordinal);
        Assert.Contains("The user name or the password is wrong", unknownName.Body, StringComparison.Ordinal);

        for (int i = 0; i < 4; i++)
        {
            await browser.SignInAsync("admin", "not-the-password");
        }

        UserRecord locked = (await _storage.GetUserAsync("ADMIN", CancellationToken.None))!;
        Assert.True(locked.LockedUntil > DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SignInAsync("admin", AdminPassword)).Status);
    }

    [Fact]
    public async Task Viewer_SeesThePages_ButRunsNoActions_AndManagesNoAccounts()
    {
        await StartAsync(configureKairo: kairo => kairo.AddRecurringJob<NoopJob>("cleanup", schedule => schedule.Hourly()));
        Browser admin = await SignedInAsync("admin", AdminPassword);
        await admin.PostAsync("/kairo/users", ("userName", "Vera"), ("password", "viewer-password"), ("role", "Viewer"));
        Browser viewer = await SignedInAsync("vera", "viewer-password");

        Response recurring = await viewer.GetAsync("/kairo/recurring");
        Assert.Equal(HttpStatusCode.OK, recurring.Status);
        Assert.DoesNotContain("<form class=\"action\"", ContentOf(recurring.Body), StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/kairo/users\"", recurring.Body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/kairo/recurring/cleanup/pause")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/kairo/users")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/kairo/users/ADMIN/delete")).Status);
    }

    [Fact]
    public async Task Admin_CreatesAndChangesAccounts_ButNotTheLastAdminOrThemselves()
    {
        await StartAsync();
        Browser admin = await SignedInAsync("admin", AdminPassword);

        Assert.Equal("/kairo/users?m=UserCreated", (await admin.PostAsync("/kairo/users", ("userName", "Bob"), ("password", "bob-password"), ("role", "Viewer"))).Location);
        Assert.Equal("/kairo/users?m=UserNameTaken", (await admin.PostAsync("/kairo/users", ("userName", "BOB"), ("password", "bob-password"), ("role", "Viewer"))).Location);
        Assert.Equal("/kairo/users?m=InvalidUserName", (await admin.PostAsync("/kairo/users", ("userName", "<b>"), ("password", "bob-password"), ("role", "Viewer"))).Location);
        Assert.Equal("/kairo/users?m=PasswordTooShort", (await admin.PostAsync("/kairo/users", ("userName", "carol"), ("password", "short"), ("role", "Viewer"))).Location);

        Response users = await admin.GetAsync("/kairo/users?m=UserCreated");
        Assert.Contains("The account was created.", users.Body, StringComparison.Ordinal);
        Assert.Contains("action=\"/kairo/users/BOB/admin\"", users.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("action=\"/kairo/users/ADMIN/", users.Body, StringComparison.Ordinal);

        Assert.Equal("/kairo/users?m=NotYourself", (await admin.PostAsync("/kairo/users/ADMIN/delete")).Location);
        Assert.Equal("/kairo/users?m=RoleChanged", (await admin.PostAsync("/kairo/users/BOB/admin")).Location);
        Assert.Equal(UserRole.Admin, (await _storage.GetUserAsync("BOB", CancellationToken.None))!.Role);

        // Bob demotes the first admin, then cannot remove himself, the last admin.
        Browser bob = await SignedInAsync("bob", "bob-password");
        Assert.Equal("/kairo/users?m=RoleChanged", (await bob.PostAsync("/kairo/users/ADMIN/viewer")).Location);
        Assert.Equal("/kairo/users?m=NotYourself", (await bob.PostAsync("/kairo/users/BOB/viewer")).Location);

        Assert.Equal("/kairo/users?m=UserDeleted", (await bob.PostAsync("/kairo/users/ADMIN/delete")).Location);
        Assert.Null(await _storage.GetUserAsync("ADMIN", CancellationToken.None));
    }

    [Fact]
    public async Task LastEnabledAdmin_CannotBeDisabledDemotedOrDeleted()
    {
        // Through the pages an admin always acts on another account, so the last admin is only at risk when two
        // admins change accounts at once; the rule is checked on its own here.
        UserRecord lastAdmin = NewUser("last", UserRole.Admin);
        UserRecord disabledAdmin = NewUser("former", UserRole.Admin) with { IsDisabled = true };
        await _storage.CreateUserAsync(lastAdmin, CancellationToken.None);
        await _storage.CreateUserAsync(disabledAdmin, CancellationToken.None);

        Assert.Equal(AccountMessage.LastAdmin, await DashboardAccounts.SetDisabledAsync(_storage, disabledAdmin, "LAST", isDisabled: true, CancellationToken.None));
        Assert.Equal(AccountMessage.LastAdmin, await DashboardAccounts.SetRoleAsync(_storage, disabledAdmin, "LAST", UserRole.Viewer, CancellationToken.None));
        Assert.Equal(AccountMessage.LastAdmin, await DashboardAccounts.DeleteAsync(_storage, disabledAdmin, "LAST", CancellationToken.None));
        Assert.Equal(UserRole.Admin, (await _storage.GetUserAsync("LAST", CancellationToken.None))!.Role);
    }

    [Fact]
    public async Task DisablingOrResettingAnAccount_EndsItsSessions()
    {
        await StartAsync();
        Browser admin = await SignedInAsync("admin", AdminPassword);
        await admin.PostAsync("/kairo/users", ("userName", "dana"), ("password", "dana-password"), ("role", "Viewer"));

        Browser dana = await SignedInAsync("dana", "dana-password");
        Assert.Equal(HttpStatusCode.OK, (await dana.GetAsync("/kairo/")).Status);

        await admin.PostAsync("/kairo/users/DANA/password", ("password", "another-password"));
        Assert.Equal(HttpStatusCode.SeeOther, (await dana.GetAsync("/kairo/")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await new Browser(this).SignInAsync("dana", "dana-password")).Status);

        Browser danaAgain = await SignedInAsync("dana", "another-password");
        await admin.PostAsync("/kairo/users/DANA/disable");
        Assert.Equal(HttpStatusCode.SeeOther, (await danaAgain.GetAsync("/kairo/")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await new Browser(this).SignInAsync("dana", "another-password")).Status);
    }

    [Fact]
    public async Task ChangePasswordMenu_OpensTheChangePasswordPage()
    {
        await StartAsync();
        Browser admin = await SignedInAsync("admin", AdminPassword);

        Response overview = await admin.GetAsync("/kairo/");
        Assert.Contains("href=\"/kairo/account/password\"", overview.Body, StringComparison.Ordinal);
        Assert.Contains("<details class=\"account-menu\"><summary", overview.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Times in UTC", overview.Body, StringComparison.Ordinal);
        Response account = await admin.GetAsync("/kairo/account");
        Assert.DoesNotContain("name=\"currentPassword\"", account.Body, StringComparison.Ordinal);

        Response password = await admin.GetAsync("/kairo/account/password");
        Assert.Equal(HttpStatusCode.OK, password.Status);
        Assert.Contains("name=\"currentPassword\"", password.Body, StringComparison.Ordinal);
        Assert.Contains("<details class=\"account-menu\" open>", password.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.SeeOther, (await new Browser(this).GetAsync("/kairo/account/password")).Status);
    }

    [Fact]
    public async Task ChangingTheOwnPassword_KeepsThisSession_AndEndsTheOthers()
    {
        await StartAsync();
        Browser here = await SignedInAsync("admin", AdminPassword);
        Browser elsewhere = await SignedInAsync("admin", AdminPassword);

        Response wrong = await here.PostAsync("/kairo/account/password", ("currentPassword", "nope-nope"), ("newPassword", "new-password-1"), ("confirmPassword", "new-password-1"));
        Assert.Equal("/kairo/account/password?m=WrongPassword", wrong.Location);
        Response differ = await here.PostAsync("/kairo/account/password", ("currentPassword", AdminPassword), ("newPassword", "new-password-1"), ("confirmPassword", "new-password-2"));
        Assert.Equal("/kairo/account/password?m=PasswordsDiffer", differ.Location);

        Response changed = await here.PostAsync("/kairo/account/password", ("currentPassword", AdminPassword), ("newPassword", "new-password-1"), ("confirmPassword", "new-password-1"));
        Assert.Equal("/kairo/account/password?m=PasswordChanged", changed.Location);
        Response message = await here.GetAsync("/kairo/account/password?m=PasswordChanged");
        Assert.Contains("class=\"alert ok\"", message.Body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await here.GetAsync("/kairo/account")).Status);
        Assert.Equal(HttpStatusCode.SeeOther, (await elsewhere.GetAsync("/kairo/account")).Status);
        Assert.Equal(HttpStatusCode.SeeOther, (await new Browser(this).SignInAsync("admin", "new-password-1")).Status);
    }

    [Fact]
    public async Task SignOut_AndATamperedSession_AskToSignInAgain()
    {
        await StartAsync();
        Browser browser = await SignedInAsync("admin", AdminPassword);

        Browser forged = new Browser(this);
        forged.Cookies["kairo_session"] = browser.Cookies["kairo_session"] + "x";
        Assert.Equal(HttpStatusCode.SeeOther, (await forged.GetAsync("/kairo/")).Status);

        Response signOut = await browser.PostAsync("/kairo/logout");
        Assert.Equal("/kairo/login", signOut.Location);
        Assert.Equal(HttpStatusCode.SeeOther, (await browser.GetAsync("/kairo/")).Status);
    }

    [Fact]
    public void Accounts_WithoutDataProtection_FailAtStartup()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddKairo(kairo => kairo.UseStorage(services => _storage));
        builder.Services.RemoveAll<IDataProtectionProvider>();
        using WebApplication app = builder.Build();

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => app.MapKairoDashboard("/kairo", options => options.Accounts = new DashboardAccountOptions { InitialAdminPassword = AdminPassword }));
        Assert.Contains("AddDataProtection", error.Message, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    /// <summary>The page without its frame, so the sign-out form in the sidebar does not count as an action.</summary>
    private static string ContentOf(string body)
    {
        int start = body.IndexOf("<main class=\"content\">", StringComparison.Ordinal);
        return body.Substring(start);
    }

    private static UserRecord NewUser(string userName, UserRole role)
    {
        return new UserRecord
        {
            UserName = userName,
            NormalizedUserName = UserRecord.Normalize(userName),
            PasswordHash = "unused",
            Role = role,
            SecurityStamp = "stamp",
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private async Task<Browser> SignedInAsync(string userName, string password)
    {
        Browser browser = new Browser(this);
        Response signIn = await browser.SignInAsync(userName, password);
        Assert.Equal(HttpStatusCode.SeeOther, signIn.Status);
        return browser;
    }

    private async Task StartAsync(Action<KairoBuilder>? configureKairo = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddKairo(kairo =>
        {
            kairo.UseStorage(services => _storage);
            if (configureKairo is not null)
            {
                configureKairo(kairo);
            }
        });

        WebApplication app = builder.Build();
        app.MapKairoDashboard("/kairo", options => options.Accounts = new DashboardAccountOptions { InitialAdminPassword = AdminPassword });
        await app.StartAsync();
        _app = app;
    }

    private sealed record Response(HttpStatusCode Status, string Body, string? Location, string SetCookie);

    /// <summary>A local browser on the dashboard's site: it keeps cookies and sends forms as a dashboard page does.</summary>
    private sealed class Browser
    {
        private readonly AccountTests _tests;

        public Browser(AccountTests tests)
        {
            _tests = tests;
        }

        public Dictionary<string, string> Cookies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public Task<Response> GetAsync(string url)
        {
            return SendAsync(HttpMethods.Get, url, form: null);
        }

        public Task<Response> PostAsync(string url, params (string Name, string Value)[] fields)
        {
            return SendAsync(HttpMethods.Post, url, fields);
        }

        public Task<Response> SignInAsync(string userName, string password, string returnUrl = "")
        {
            return PostAsync("/kairo/login", ("userName", userName), ("password", password), ("r", returnUrl));
        }

        private async Task<Response> SendAsync(string method, string url, (string Name, string Value)[]? form)
        {
            TestServer server = _tests._app!.GetTestServer();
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
                request.Connection.RemoteIpAddress = IPAddress.Loopback;
                request.Request.Headers["Sec-Fetch-Site"] = "same-origin";
                if (Cookies.Count > 0)
                {
                    request.Request.Headers.Cookie = string.Join("; ", Cookies.Select(cookie => cookie.Key + "=" + cookie.Value));
                }

                if (form is not null)
                {
                    string encoded = string.Join("&", form.Select(field => Uri.EscapeDataString(field.Name) + "=" + Uri.EscapeDataString(field.Value)));
                    request.Request.ContentType = "application/x-www-form-urlencoded";
                    request.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(encoded));
                }
            });

            string setCookie = context.Response.Headers.SetCookie.ToString();
            KeepCookies(context.Response.Headers.SetCookie);
            using StreamReader reader = new StreamReader(context.Response.Body);
            string body = await reader.ReadToEndAsync();
            string? location = context.Response.Headers.Location.ToString();
            if (location.Length == 0)
            {
                location = null;
            }

            return new Response((HttpStatusCode)context.Response.StatusCode, body, location, setCookie);
        }

        private void KeepCookies(Microsoft.Extensions.Primitives.StringValues setCookies)
        {
            foreach (string? header in setCookies)
            {
                if (header is null)
                {
                    continue;
                }

                string pair = header.Split(';')[0];
                int equals = pair.IndexOf('=', StringComparison.Ordinal);
                string name = pair.Substring(0, equals);
                string value = pair.Substring(equals + 1);
                bool isDeleted = value.Length == 0 || header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
                if (isDeleted)
                {
                    Cookies.Remove(name);
                }
                else
                {
                    Cookies[name] = value;
                }
            }
        }
    }
}
