namespace Kairo.Dashboard;

/// <summary>
/// Turns on the dashboard's own accounts (see <see cref="KairoDashboardOptions.Accounts"/>): every page asks to sign
/// in, admins run actions and manage the accounts, and viewers only look. The accounts are kept in Kairo's storage,
/// so every server of the application shares them.
/// </summary>
/// <remarks>
/// Sessions are cookies protected with ASP.NET Core Data Protection: call <c>services.AddDataProtection()</c>, and
/// when the dashboard runs on several servers, give them the same key ring and application name, so a session made
/// on one server is accepted on the others.
/// </remarks>
public sealed class DashboardAccountOptions
{
    /// <summary>The shortest password the dashboard accepts.</summary>
    public const int MinimumPasswordLength = 8;

    /// <summary>The longest password the dashboard accepts.</summary>
    public const int MaximumPasswordLength = 128;

    /// <summary>The name of the first admin account.</summary>
    public string InitialAdminUserName { get; set; } = "admin";

    /// <summary>
    /// The password of the first admin account, which is created when the storage has no account yet. Read it from a
    /// secret store, never from source code, and change it after the first sign-in. When it is not set and no account
    /// exists, nobody can sign in.
    /// </summary>
    public string? InitialAdminPassword { get; set; }

    /// <summary>How long a session lasts after signing in.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(8);

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(InitialAdminUserName);
        if (InitialAdminPassword is not null && InitialAdminPassword.Length < MinimumPasswordLength)
        {
            throw new ArgumentException($"InitialAdminPassword must have at least {MinimumPasswordLength} characters.", nameof(InitialAdminPassword));
        }

        if (SessionLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(SessionLifetime), SessionLifetime, "SessionLifetime must be greater than zero.");
        }
    }
}
