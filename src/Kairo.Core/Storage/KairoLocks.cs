using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kairo.Storage;

/// <summary>The names of the locks that Kairo takes with <see cref="IJobStorage.TryAcquireLockAsync"/>.</summary>
public static class KairoLocks
{
    // Longer keys are replaced by their SHA-256, so a name always fits the storages' 300-character lock names.
    private const int MaxPlainKeyLength = 64;

    /// <summary>The lock that the leader of an application's servers holds.</summary>
    public static string Leader(string applicationName)
    {
        ArgumentException.ThrowIfNullOrEmpty(applicationName);
        return "leader:" + applicationName;
    }

    /// <summary>
    /// One of the slots of a concurrency limit (see <see cref="JobOptions.LimitConcurrency(int)"/>): a running job
    /// holds one slot, so a limit of N has the slots 0 to N - 1. <paramref name="key"/> is empty for a limit on the
    /// whole job type.
    /// </summary>
    public static string ConcurrencySlot(string jobName, string key, int slot)
    {
        ArgumentException.ThrowIfNullOrEmpty(jobName);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegative(slot);

        return "concurrency:" + jobName + ":" + StoredKey(key) + ":" + slot.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// One of the permits of a rate limit (see <see cref="JobOptions.LimitRate(int, TimeSpan, int)"/>): a starting run
    /// takes a permit until it expires, so a burst of N has the permits 0 to N - 1. <paramref name="key"/> is empty for
    /// a limit on the whole job type.
    /// </summary>
    public static string RatePermit(string jobName, string key, int permit)
    {
        ArgumentException.ThrowIfNullOrEmpty(jobName);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegative(permit);

        return "rate:" + jobName + ":" + StoredKey(key) + ":" + permit.ToString(CultureInfo.InvariantCulture);
    }

    private static string StoredKey(string key)
    {
        if (key.Length <= MaxPlainKeyLength)
        {
            return key;
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash);
    }
}
