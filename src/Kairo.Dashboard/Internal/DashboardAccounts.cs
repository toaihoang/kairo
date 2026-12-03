using System.Globalization;
using System.Security.Cryptography;
using Kairo.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Dashboard.Internal;

/// <summary>What happened to an account request; the pages show a fixed text for each, never the request's own words.</summary>
internal enum AccountMessage
{
    None,
    UserCreated,
    RoleChanged,
    UserDisabled,
    UserEnabled,
    PasswordReset,
    UserDeleted,
    PasswordChanged,
    InvalidUserName,
    UserNameTaken,
    PasswordTooShort,
    PasswordTooLong,
    PasswordsDiffer,
    WrongPassword,
    NotYourself,
    LastAdmin,
    UserNotFound,
}

/// <summary>
/// Signs viewers in and out, and keeps the rules of the accounts: lockout after failed sign-ins, at least one enabled
/// admin, and no admin who removes their own access. A session is a cookie that Data Protection signs and encrypts:
/// the account's name, its security stamp and the end of the session. Changing the password, the role or the status
/// changes the stamp, which ends the account's other sessions at once.
/// </summary>
internal static class DashboardAccounts
{
    public const string SessionCookie = "kairo_session";
    public const int MaxFailedSignIns = 5;
    public const int MaxUserNameLength = 64;

    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);

    private const string ProtectorPurpose = "Kairo.Dashboard.Session.v1";

    // Checked against when the account does not exist, so a wrong name takes as long as a wrong password.
    private static readonly Lazy<string> s_unknownUserHash = new Lazy<string>(() => PasswordHasher.Hash(Guid.NewGuid().ToString("N")));

    /// <summary>The storage as the keeper of the accounts; every Kairo storage is one.</summary>
    public static IUserStorage GetStorage(IServiceProvider services)
    {
        IJobStorage storage = services.GetRequiredService<IJobStorage>();
        if (storage is IUserStorage users)
        {
            return users;
        }

        throw new InvalidOperationException($"Dashboard accounts need a storage that keeps accounts (IUserStorage); {storage.GetType().Name} does not.");
    }

    /// <summary>Creates the first admin when the storage has no account and the options give its password.</summary>
    public static async Task EnsureInitialAdminAsync(IUserStorage users, DashboardAccountOptions options, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (options.InitialAdminPassword is null)
        {
            return;
        }

        IReadOnlyList<UserRecord> existing = await users.ListUsersAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Count > 0)
        {
            return;
        }

        // Two servers may try at once; the storage keeps one.
        UserRecord admin = NewUser(options.InitialAdminUserName, options.InitialAdminPassword, UserRole.Admin, now);
        await users.CreateUserAsync(admin, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks a sign-in and returns the account, or null. After <see cref="MaxFailedSignIns"/> failures in a row the
    /// account refuses sign-ins for <see cref="LockoutDuration"/>, even with the right password.
    /// </summary>
    public static async Task<UserRecord?> SignInAsync(IUserStorage users, string userName, string password, DateTimeOffset now, CancellationToken cancellationToken)
    {
        UserRecord? user = await users.GetUserAsync(UserRecord.Normalize(userName), cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            PasswordHasher.Verify(s_unknownUserHash.Value, password);
            return null;
        }

        bool isLocked = user.LockedUntil.HasValue && user.LockedUntil.Value > now;
        bool isPasswordRight = PasswordHasher.Verify(user.PasswordHash, password);
        if (user.IsDisabled || isLocked)
        {
            return null;
        }

        if (!isPasswordRight)
        {
            UserRecord failed = user with { FailedSignInCount = user.FailedSignInCount + 1 };
            if (failed.FailedSignInCount >= MaxFailedSignIns)
            {
                failed = failed with { FailedSignInCount = 0, LockedUntil = now + LockoutDuration };
            }

            await users.SaveUserAsync(failed, cancellationToken).ConfigureAwait(false);
            return null;
        }

        UserRecord signedIn = user with { FailedSignInCount = 0, LockedUntil = null, LastSignInAt = now };
        await users.SaveUserAsync(signedIn, cancellationToken).ConfigureAwait(false);
        return signedIn;
    }

    public static void WriteSession(HttpContext context, string basePath, UserRecord user, DashboardAccountOptions options, DateTimeOffset now)
    {
        long expires = (now + options.SessionLifetime).ToUnixTimeSeconds();
        string payload = user.NormalizedUserName + "\n" + user.SecurityStamp + "\n" + expires.ToString(CultureInfo.InvariantCulture);
        string protectedPayload = Protector(context).Protect(payload);
        context.Response.Cookies.Append(SessionCookie, protectedPayload, CookieOptions(context, basePath));
    }

    public static void ClearSession(HttpContext context, string basePath)
    {
        context.Response.Cookies.Delete(SessionCookie, CookieOptions(context, basePath));
    }

    /// <summary>
    /// The account of the request's session, or null when there is none, it was tampered with, it ended, or its account
    /// is gone, disabled or changed since (another security stamp).
    /// </summary>
    public static async Task<UserRecord?> ReadSessionAsync(HttpContext context, DateTimeOffset now)
    {
        string? cookie = context.Request.Cookies[SessionCookie];
        if (string.IsNullOrEmpty(cookie))
        {
            return null;
        }

        string payload;
        try
        {
            payload = Protector(context).Unprotect(cookie);
        }
        catch (CryptographicException)
        {
            return null;
        }

        string[] parts = payload.Split('\n');
        if (parts.Length != 3)
        {
            return null;
        }

        bool hasExpiry = long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long expires);
        if (!hasExpiry || DateTimeOffset.FromUnixTimeSeconds(expires) <= now)
        {
            return null;
        }

        IUserStorage users = GetStorage(context.RequestServices);
        UserRecord? user = await users.GetUserAsync(parts[0], context.RequestAborted).ConfigureAwait(false);
        if (user is null || user.IsDisabled || !string.Equals(user.SecurityStamp, parts[1], StringComparison.Ordinal))
        {
            return null;
        }

        return user;
    }

    public static async Task<AccountMessage> CreateUserAsync(IUserStorage users, string userName, string password, UserRole role, DateTimeOffset now, CancellationToken cancellationToken)
    {
        AccountMessage invalid = CheckUserName(userName);
        if (invalid == AccountMessage.None)
        {
            invalid = CheckPassword(password);
        }

        if (invalid != AccountMessage.None)
        {
            return invalid;
        }

        bool created = await users.CreateUserAsync(NewUser(userName.Trim(), password, role, now), cancellationToken).ConfigureAwait(false);
        return created ? AccountMessage.UserCreated : AccountMessage.UserNameTaken;
    }

    public static async Task<AccountMessage> SetRoleAsync(IUserStorage users, UserRecord actor, string normalizedUserName, UserRole role, CancellationToken cancellationToken)
    {
        UserRecord? target = await users.GetUserAsync(normalizedUserName, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return AccountMessage.UserNotFound;
        }

        if (IsSelf(actor, target))
        {
            return AccountMessage.NotYourself;
        }

        if (role != UserRole.Admin && await IsLastEnabledAdminAsync(users, target, cancellationToken).ConfigureAwait(false))
        {
            return AccountMessage.LastAdmin;
        }

        await users.SaveUserAsync(target with { Role = role, SecurityStamp = NewStamp() }, cancellationToken).ConfigureAwait(false);
        return AccountMessage.RoleChanged;
    }

    public static async Task<AccountMessage> SetDisabledAsync(IUserStorage users, UserRecord actor, string normalizedUserName, bool isDisabled, CancellationToken cancellationToken)
    {
        UserRecord? target = await users.GetUserAsync(normalizedUserName, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return AccountMessage.UserNotFound;
        }

        if (IsSelf(actor, target))
        {
            return AccountMessage.NotYourself;
        }

        if (isDisabled && await IsLastEnabledAdminAsync(users, target, cancellationToken).ConfigureAwait(false))
        {
            return AccountMessage.LastAdmin;
        }

        UserRecord changed = target with { IsDisabled = isDisabled, SecurityStamp = NewStamp(), FailedSignInCount = 0, LockedUntil = null };
        await users.SaveUserAsync(changed, cancellationToken).ConfigureAwait(false);
        return isDisabled ? AccountMessage.UserDisabled : AccountMessage.UserEnabled;
    }

    /// <summary>An admin sets another account's password; it also ends that account's sessions and its lockout.</summary>
    public static async Task<AccountMessage> ResetPasswordAsync(IUserStorage users, UserRecord actor, string normalizedUserName, string password, CancellationToken cancellationToken)
    {
        UserRecord? target = await users.GetUserAsync(normalizedUserName, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return AccountMessage.UserNotFound;
        }

        if (IsSelf(actor, target))
        {
            return AccountMessage.NotYourself;
        }

        AccountMessage invalid = CheckPassword(password);
        if (invalid != AccountMessage.None)
        {
            return invalid;
        }

        UserRecord changed = target with { PasswordHash = PasswordHasher.Hash(password), SecurityStamp = NewStamp(), FailedSignInCount = 0, LockedUntil = null };
        await users.SaveUserAsync(changed, cancellationToken).ConfigureAwait(false);
        return AccountMessage.PasswordReset;
    }

    public static async Task<AccountMessage> DeleteAsync(IUserStorage users, UserRecord actor, string normalizedUserName, CancellationToken cancellationToken)
    {
        UserRecord? target = await users.GetUserAsync(normalizedUserName, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return AccountMessage.UserNotFound;
        }

        if (IsSelf(actor, target))
        {
            return AccountMessage.NotYourself;
        }

        if (await IsLastEnabledAdminAsync(users, target, cancellationToken).ConfigureAwait(false))
        {
            return AccountMessage.LastAdmin;
        }

        await users.DeleteUserAsync(target.NormalizedUserName, cancellationToken).ConfigureAwait(false);
        return AccountMessage.UserDeleted;
    }

    /// <summary>The signed-in viewer changes their own password; returns the changed account when it worked.</summary>
    public static async Task<PasswordChange> ChangeOwnPasswordAsync(IUserStorage users, UserRecord actor, string currentPassword, string newPassword, string confirmation, CancellationToken cancellationToken)
    {
        if (!PasswordHasher.Verify(actor.PasswordHash, currentPassword))
        {
            return new PasswordChange(AccountMessage.WrongPassword, User: null);
        }

        AccountMessage invalid = CheckPassword(newPassword);
        if (invalid != AccountMessage.None)
        {
            return new PasswordChange(invalid, User: null);
        }

        if (!string.Equals(newPassword, confirmation, StringComparison.Ordinal))
        {
            return new PasswordChange(AccountMessage.PasswordsDiffer, User: null);
        }

        UserRecord changed = actor with { PasswordHash = PasswordHasher.Hash(newPassword), SecurityStamp = NewStamp() };
        await users.SaveUserAsync(changed, cancellationToken).ConfigureAwait(false);
        return new PasswordChange(AccountMessage.PasswordChanged, changed);
    }

    /// <summary>A name of 1 to 64 letters, digits and . _ - @, so it is safe in links and in the session cookie.</summary>
    public static AccountMessage CheckUserName(string userName)
    {
        string trimmed = userName.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxUserNameLength)
        {
            return AccountMessage.InvalidUserName;
        }

        foreach (char character in trimmed)
        {
            bool isAllowed = char.IsAsciiLetterOrDigit(character) || character == '.' || character == '_' || character == '-' || character == '@';
            if (!isAllowed)
            {
                return AccountMessage.InvalidUserName;
            }
        }

        return AccountMessage.None;
    }

    public static AccountMessage CheckPassword(string password)
    {
        if (password.Length < DashboardAccountOptions.MinimumPasswordLength)
        {
            return AccountMessage.PasswordTooShort;
        }

        if (password.Length > DashboardAccountOptions.MaximumPasswordLength)
        {
            return AccountMessage.PasswordTooLong;
        }

        return AccountMessage.None;
    }

    private static UserRecord NewUser(string userName, string password, UserRole role, DateTimeOffset now)
    {
        return new UserRecord
        {
            UserName = userName,
            NormalizedUserName = UserRecord.Normalize(userName),
            PasswordHash = PasswordHasher.Hash(password),
            Role = role,
            SecurityStamp = NewStamp(),
            CreatedAt = now,
        };
    }

    private static string NewStamp()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    }

    private static bool IsSelf(UserRecord actor, UserRecord target)
    {
        return string.Equals(actor.NormalizedUserName, target.NormalizedUserName, StringComparison.Ordinal);
    }

    /// <summary>True when <paramref name="target"/> is an enabled admin and no other enabled admin exists.</summary>
    private static async Task<bool> IsLastEnabledAdminAsync(IUserStorage users, UserRecord target, CancellationToken cancellationToken)
    {
        if (target.Role != UserRole.Admin || target.IsDisabled)
        {
            return false;
        }

        IReadOnlyList<UserRecord> all = await users.ListUsersAsync(cancellationToken).ConfigureAwait(false);
        foreach (UserRecord user in all)
        {
            bool isOtherEnabledAdmin = user.Role == UserRole.Admin && !user.IsDisabled && !IsSelf(user, target);
            if (isOtherEnabledAdmin)
            {
                return false;
            }
        }

        return true;
    }

    private static IDataProtector Protector(HttpContext context)
    {
        IDataProtectionProvider provider = context.RequestServices.GetRequiredService<IDataProtectionProvider>();
        return provider.CreateProtector(ProtectorPurpose);
    }

    /// <summary>For the dashboard's paths only, never readable by scripts, and only over HTTPS when the request came that way.</summary>
    private static CookieOptions CookieOptions(HttpContext context, string basePath)
    {
        string path = basePath;
        if (path.Length == 0)
        {
            path = "/";
        }

        return new CookieOptions
        {
            Path = path,
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            IsEssential = true,
        };
    }
}

/// <summary>The result of <see cref="DashboardAccounts.ChangeOwnPasswordAsync"/>: what happened, and the changed account.</summary>
internal sealed record PasswordChange(AccountMessage Message, UserRecord? User);
