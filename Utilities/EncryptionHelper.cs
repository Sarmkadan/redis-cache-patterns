#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Security.Cryptography;
using System.Text;

namespace RedisCachePatterns.Utilities;

/// <summary>
/// Encryption and hashing utilities for securing sensitive data
/// Provides SHA256 hashing and basic encryption/decryption operations
/// </summary>
public static class EncryptionHelper
{
    /// <summary>
    /// Creates SHA256 hash of input string
    /// </summary>
    public static string HashSha256(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using (var sha256 = SHA256.Create())
        {
            var hashedBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(hashedBytes);
        }
    }

    /// <summary>
    /// Verifies string against SHA256 hash
    /// </summary>
    /// <param name="hash">Expected SHA256 digest as hexadecimal text (either letter case).</param>
    /// <returns>
    /// <c>false</c> when <paramref name="hash"/> is not valid hexadecimal or does not
    /// decode to 32 bytes; otherwise a constant-time comparison of the digests.
    /// </returns>
    public static bool VerifyHash(string input, string hash)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(hash);

        byte[] expected;
        try
        {
            expected = Convert.FromHexString(hash);
        }
        catch (FormatException)
        {
            return false;
        }

        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>
    /// Creates MD5 hash (use only for non-security-critical operations like cache keys)
    /// </summary>
    public static string HashMd5(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using (var md5 = System.Security.Cryptography.MD5.Create())
        {
            var hashedBytes = md5.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(hashedBytes);
        }
    }

    /// <summary>
    /// Generates cryptographically secure random bytes
    /// </summary>
    public static byte[] GenerateRandomBytes(int length)
    {
        using (var rng = RandomNumberGenerator.Create())
        {
            var bytes = new byte[length];
            rng.GetBytes(bytes);
            return bytes;
        }
    }

    /// <summary>
    /// Generates cryptographically secure random string
    /// </summary>
    public static string GenerateRandomString(int length = 32)
    {
        const string validChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return new string(RandomNumberGenerator.GetItems(validChars.AsSpan(), length));
    }

    /// <summary>
    /// Masks sensitive data for logging (e.g., "pa****rd")
    /// </summary>
    public static string MaskSensitiveData(string data, int visibleChars = 2)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (string.IsNullOrEmpty(data) || data.Length <= visibleChars)
        {
            return new string('*', Math.Max(data?.Length ?? 0, 4));
        }

        var visible = data[..visibleChars];
        var masked = new string('*', data.Length - visibleChars);
        return visible + masked;
    }
}
