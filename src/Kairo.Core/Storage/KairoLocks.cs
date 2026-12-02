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

        string storedKey = key;
        if (key.Length > MaxPlainKeyLength)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
            storedKey = Convert.ToHexString(hash);
        }

        return "concurrency:" + jobName + ":" + storedKey + ":" + slot.ToString(CultureInfo.InvariantCulture);
    }
}
