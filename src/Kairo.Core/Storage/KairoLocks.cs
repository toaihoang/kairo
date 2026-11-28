namespace Kairo.Storage;

/// <summary>The names of the locks that Kairo takes with <see cref="IJobStorage.TryAcquireLockAsync"/>.</summary>
public static class KairoLocks
{
    /// <summary>The lock that the leader of an application's servers holds.</summary>
    public static string Leader(string applicationName)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationName);
        return "leader:" + applicationName;
    }
}
