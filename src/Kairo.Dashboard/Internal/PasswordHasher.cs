using System.Globalization;
using System.Security.Cryptography;

namespace Kairo.Dashboard.Internal;

/// <summary>
/// Hashes passwords with PBKDF2-HMAC-SHA512, 210,000 iterations (the OWASP advice) and a random 16-byte salt. The
/// stored value names the algorithm and the iterations, "pbkdf2-sha512$210000$salt$hash", so they can grow later.
/// </summary>
internal static class PasswordHasher
{
    private const string Algorithm = "pbkdf2-sha512";
    private const int Iterations = 210_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;

    public static string Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA512, HashSize);
        return Algorithm + "$" + Iterations.ToString(CultureInfo.InvariantCulture) + "$" + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
    }

    /// <summary>True when <paramref name="password"/> matches; the comparison takes the same time whatever the bytes.</summary>
    public static bool Verify(string storedHash, string password)
    {
        string[] parts = storedHash.Split('$');
        if (parts.Length != 4 || !string.Equals(parts[0], Algorithm, StringComparison.Ordinal))
        {
            return false;
        }

        bool hasIterations = int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int iterations);
        if (!hasIterations || iterations < 1)
        {
            return false;
        }

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
