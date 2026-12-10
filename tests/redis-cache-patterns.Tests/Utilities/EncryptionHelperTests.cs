#nullable enable
using System.Linq;
using FluentAssertions;
using RedisCachePatterns.Utilities;
using Xunit;

/// <summary>
/// Tests for the EncryptionHelper class.
/// </summary>
namespace RedisCachePatterns.Tests.Utilities;

public class EncryptionHelperTests
{
    // SHA256("hello") as published in the FIPS 180-2 reference vectors.
    private const string HelloSha256Upper = "2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824";
    private const string HelloSha256Lower = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";

    /// <summary>
    /// Tests that VerifyHash with an upper-case hex digest of the input returns true.
    /// </summary>
    [Fact]
    public void VerifyHash_WithMatchingUpperCaseHash_ReturnsTrue()
    {
        EncryptionHelper.VerifyHash("hello", HelloSha256Upper).Should().BeTrue();
    }

    /// <summary>
    /// Tests that VerifyHash with a lower-case hex digest of the input returns true.
    /// </summary>
    [Fact]
    public void VerifyHash_WithMatchingLowerCaseHash_ReturnsTrue()
    {
        EncryptionHelper.VerifyHash("hello", HelloSha256Lower).Should().BeTrue();
    }

    /// <summary>
    /// Tests that VerifyHash with a digest of different input returns false.
    /// </summary>
    [Fact]
    public void VerifyHash_WithMismatchedHash_ReturnsFalse()
    {
        EncryptionHelper.VerifyHash("world", HelloSha256Upper).Should().BeFalse();
    }

    /// <summary>
    /// Tests that VerifyHash with malformed hex or a wrong-length digest returns false instead of throwing.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("xyz")]
    [InlineData("2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B982")]
    [InlineData("2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824AA")]
    [InlineData("2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B982G")]
    public void VerifyHash_WithMalformedOrWrongLengthHex_ReturnsFalse(string hash)
    {
        EncryptionHelper.VerifyHash("hello", hash).Should().BeFalse();
    }

    /// <summary>
    /// Tests that GenerateRandomString returns the requested length using only letters and digits.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(32)]
    [InlineData(4096)]
    public void GenerateRandomString_WithRequestedLength_UsesOnlyAllowedAlphabet(int length)
    {
        const string allowed = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

        var result = EncryptionHelper.GenerateRandomString(length);

        result.Should().HaveLength(length);
        result.All(allowed.Contains).Should().BeTrue();
    }
}
