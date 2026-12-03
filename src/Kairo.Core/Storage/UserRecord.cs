namespace Kairo.Storage;

/// <summary>What a dashboard account may do.</summary>
public enum UserRole
{
    /// <summary>Sees every page, but cannot run actions or manage accounts.</summary>
    Viewer = 0,

    /// <summary>Runs actions (requeue, run now, pause) and manages the accounts.</summary>
    Admin = 1,
}

/// <summary>
/// A dashboard account, kept in the storage so that every server of the application shares it. The password is
/// stored only as a salted hash.
/// </summary>
public sealed record UserRecord
{
    /// <summary>The name as it was typed when the account was created; shown in the dashboard.</summary>
    public required string UserName { get; init; }

    /// <summary>The key of the account: <see cref="UserName"/> in upper case, so names are unique whatever their case.</summary>
    public required string NormalizedUserName { get; init; }

    /// <summary>The salted hash of the password, in the dashboard's own format, which names its algorithm.</summary>
    public required string PasswordHash { get; init; }

    /// <summary>What the account may do.</summary>
    public required UserRole Role { get; init; }

    /// <summary>A disabled account cannot sign in, and its sessions end.</summary>
    public bool IsDisabled { get; init; }

    /// <summary>Failed sign-ins in a row; reset by a successful one.</summary>
    public int FailedSignInCount { get; init; }

    /// <summary>Until when sign-ins are refused after too many failures.</summary>
    public DateTimeOffset? LockedUntil { get; init; }

    /// <summary>A value that changes when the password, the role or the status changes; it ends older sessions.</summary>
    public required string SecurityStamp { get; init; }

    /// <summary>When the account was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the account last signed in; <see langword="null"/> before its first sign-in.</summary>
    public DateTimeOffset? LastSignInAt { get; init; }

    /// <summary>The <see cref="NormalizedUserName"/> of a user name.</summary>
    public static string Normalize(string userName)
    {
        ArgumentNullException.ThrowIfNull(userName);
        return userName.Trim().ToUpperInvariant();
    }
}

/// <summary>
/// Keeps the dashboard's accounts. Every Kairo storage implements it next to <see cref="IJobStorage"/>; a custom storage
/// that does not cannot be used with dashboard accounts. Every method is atomic.
/// </summary>
public interface IUserStorage
{
    /// <summary>Returns the account with this <see cref="UserRecord.NormalizedUserName"/>, or <see langword="null"/>.</summary>
    Task<UserRecord?> GetUserAsync(string normalizedUserName, CancellationToken cancellationToken);

    /// <summary>Returns every account, ordered by <see cref="UserRecord.NormalizedUserName"/>.</summary>
    Task<IReadOnlyList<UserRecord>> ListUsersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stores a new account. Returns false, and changes nothing, when an account with the same
    /// <see cref="UserRecord.NormalizedUserName"/> exists, even when two servers create it at once.
    /// </summary>
    Task<bool> CreateUserAsync(UserRecord user, CancellationToken cancellationToken);

    /// <summary>Replaces an account, matched by <see cref="UserRecord.NormalizedUserName"/>. Returns false when it does not exist.</summary>
    Task<bool> SaveUserAsync(UserRecord user, CancellationToken cancellationToken);

    /// <summary>Deletes an account. Returns false when it does not exist.</summary>
    Task<bool> DeleteUserAsync(string normalizedUserName, CancellationToken cancellationToken);
}
