#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using RedisCachePatterns.Domain;
using RedisCachePatterns.Exceptions;
using RedisCachePatterns.Infrastructure.Cache;
using RedisCachePatterns.Services;
using StackExchange.Redis;
using Xunit;

namespace RedisCachePatterns.Tests.Services;

/// <summary>
/// Unit tests for <see cref="RedisClusterCacheService"/> lock scripts, write-through failure
/// handling, key and pattern validation, and policy-driven expirations. Uses Moq for the cluster
/// connection and database; no Redis instance is required.
/// </summary>
public class RedisClusterCacheServiceBehaviorTests
{
    private readonly Mock<IRedisClusterConnection> _mockCluster = new();
    private readonly Mock<IDatabase> _mockDatabase = new();
    private readonly Mock<ILogger<RedisClusterCacheService>> _mockLogger = new();

    public RedisClusterCacheServiceBehaviorTests()
    {
        _mockCluster.Setup(c => c.GetDatabase(It.IsAny<int>())).Returns(_mockDatabase.Object);
    }

    /// <summary>
    /// Creates the service under test. Jitter is disabled so that effective expirations equal the
    /// configured values exactly.
    /// </summary>
    private RedisClusterCacheService CreateSut() =>
        new(
            _mockCluster.Object,
            new RedisCachePatterns.Configuration.ClusterConfiguration { Endpoints = ["localhost:7000"] },
            _mockLogger.Object,
            ttlJitterPercentage: 0);

    private static T Prop<T>(object parameters, string name) =>
        (T)parameters.GetType().GetProperty(name)!.GetValue(parameters)!;

    #region Lock scripts

    /// <summary>
    /// Verifies that ReleaseLockAsync evaluates the compare-and-delete script with the lock key in
    /// KEYS[1] and the owner token in ARGV[1], and returns true when the script reports success.
    /// </summary>
    [Fact]
    public async Task ReleaseLockAsync_WhenOwnerMatches_EvaluatesScriptWithKeyAndTokenAndReturnsTrue()
    {
        const string lockKey = "distributed:lock:resource1";
        const string lockValue = "owner-token-123";

        LuaScript? script = null;
        object? parameters = null;
        _mockDatabase.Setup(db => db.ScriptEvaluateAsync(
                It.IsAny<LuaScript>(), It.IsAny<object>(), It.IsAny<CommandFlags>()))
            .Callback<LuaScript, object?, CommandFlags>((s, p, _) => { script = s; parameters = p; })
            .ReturnsAsync(RedisResult.Create(1));

        var result = await CreateSut().ReleaseLockAsync(lockKey, lockValue);

        result.Should().BeTrue();
        script.Should().NotBeNull();
        script!.ExecutableScript.Should().Contain("KEYS[1]").And.Contain("ARGV[1]");
        Prop<RedisKey[]>(parameters!, "keys").Should().ContainSingle()
            .Which.ToString().Should().Be(lockKey);
        Prop<RedisValue[]>(parameters!, "args").Should().ContainSingle()
            .Which.ToString().Should().Be(lockValue);
    }

    /// <summary>
    /// Verifies that ReleaseLockAsync returns false when the script reports a value mismatch
    /// (the lock is held by another token), so the caller cannot release someone else's lock.
    /// </summary>
    [Fact]
    public async Task ReleaseLockAsync_WhenValueMismatch_ReturnsFalse()
    {
        _mockDatabase.Setup(db => db.ScriptEvaluateAsync(
                It.IsAny<LuaScript>(), It.IsAny<object>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisResult.Create(0));

        var result = await CreateSut().ReleaseLockAsync("distributed:lock:resource1", "my-token");

        result.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that RenewLockAsync evaluates the compare-and-expire script with the lock key in
    /// KEYS[1], the owner token in ARGV[1] and the new TTL in ARGV[2], and returns true on success.
    /// </summary>
    [Fact]
    public async Task RenewLockAsync_WhenOwnerMatches_EvaluatesScriptWithKeyTokenAndTtlAndReturnsTrue()
    {
        const string lockKey = "distributed:lock:resource1";
        const string lockValue = "owner-token-123";

        LuaScript? script = null;
        object? parameters = null;
        _mockDatabase.Setup(db => db.ScriptEvaluateAsync(
                It.IsAny<LuaScript>(), It.IsAny<object>(), It.IsAny<CommandFlags>()))
            .Callback<LuaScript, object?, CommandFlags>((s, p, _) => { script = s; parameters = p; })
            .ReturnsAsync(RedisResult.Create(1));

        var result = await CreateSut().RenewLockAsync(lockKey, lockValue, TimeSpan.FromSeconds(30));

        result.Should().BeTrue();
        script!.ExecutableScript.Should().Contain("KEYS[1]").And.Contain("ARGV[1]").And.Contain("ARGV[2]");
        Prop<RedisKey[]>(parameters!, "keys").Should().ContainSingle()
            .Which.ToString().Should().Be(lockKey);
        Prop<RedisValue[]>(parameters!, "args")[0].ToString().Should().Be(lockValue);
    }

    /// <summary>
    /// Verifies that RenewLockAsync passes the requested duration to the script as milliseconds
    /// (ARGV[2] is consumed by PEXPIRE), including fractional seconds.
    /// </summary>
    [Fact]
    public async Task RenewLockAsync_WhenDurationGiven_PassesTtlInMilliseconds()
    {
        object? parameters = null;
        _mockDatabase.Setup(db => db.ScriptEvaluateAsync(
                It.IsAny<LuaScript>(), It.IsAny<object>(), It.IsAny<CommandFlags>()))
            .Callback<LuaScript, object?, CommandFlags>((_, p, _) => parameters = p)
            .ReturnsAsync(RedisResult.Create(1));

        await CreateSut().RenewLockAsync("distributed:lock:resource1", "owner", TimeSpan.FromMilliseconds(1500));

        var ttlArg = Prop<RedisValue[]>(parameters!, "args")[1];
        ((long)ttlArg).Should().Be(1500);
    }

    /// <summary>
    /// Verifies that RenewLockAsync returns false when the script reports a value mismatch, so a
    /// holder whose lock was taken over cannot extend it.
    /// </summary>
    [Fact]
    public async Task RenewLockAsync_WhenValueMismatch_ReturnsFalse()
    {
        _mockDatabase.Setup(db => db.ScriptEvaluateAsync(
                It.IsAny<LuaScript>(), It.IsAny<object>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisResult.Create(0));

        var result = await CreateSut().RenewLockAsync("distributed:lock:resource1", "stale-token", TimeSpan.FromSeconds(5));

        result.Should().BeFalse();
    }

    #endregion

    #region Write-through

    /// <summary>
    /// Verifies that when the database persist succeeds but the cache write throws, WriteAsync
    /// deletes the cache key to avoid stale reads and surfaces a CacheException.
    /// </summary>
    [Fact]
    public async Task WriteAsync_WhenCacheWriteFailsAfterPersist_DeletesKeyAndThrowsCacheException()
    {
        const string key = "product:1";
        var persistCalls = 0;
        _mockDatabase.Setup(db => db.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>()))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "cluster down"));

        Func<Task> act = () => CreateSut().WriteAsync(key, "value", () =>
        {
            persistCalls++;
            return Task.FromResult("value");
        });

        await act.Should().ThrowAsync<CacheException>();
        persistCalls.Should().Be(1, "the database persist must run exactly once before the cache write");
        _mockDatabase.Verify(db => db.KeyDeleteAsync(key, CommandFlags.None), Times.Once);
    }

    /// <summary>
    /// Verifies that WriteAsync does not call the persist function when the key is invalid, so no
    /// database write happens for a request that cannot be cached.
    /// </summary>
    [Fact]
    public async Task WriteAsync_WhenKeyInvalid_ThrowsBeforePersisting()
    {
        var persistCalls = 0;

        Func<Task> act = () => CreateSut().WriteAsync(" ", "value", () =>
        {
            persistCalls++;
            return Task.FromResult("value");
        });

        await act.Should().ThrowAsync<ArgumentException>();
        persistCalls.Should().Be(0);
    }

    #endregion

    #region Validation

    /// <summary>
    /// Verifies that cache operations reject null, empty and whitespace keys through
    /// CacheKeyValidation before any cluster call is made.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetAsync_WhenKeyNullOrWhitespace_ThrowsWithoutTouchingCluster(string? key)
    {
        Func<Task> act = () => CreateSut().GetAsync<string>(key!);

        await act.Should().ThrowAsync<ArgumentException>();
        _mockCluster.Verify(c => c.GetDatabase(It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    /// Verifies that SetAsync validates the key up front and never reaches the cluster when it is
    /// invalid.
    /// </summary>
    [Fact]
    public async Task SetAsync_WhenKeyInvalid_ThrowsWithoutTouchingCluster()
    {
        Func<Task> act = () => CreateSut().SetAsync("", "value");

        await act.Should().ThrowAsync<ArgumentException>();
        _mockCluster.Verify(c => c.GetDatabase(It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    /// Verifies that key-pattern operations reject null, empty and whitespace patterns through
    /// CacheKeyValidation.ValidatePattern without scanning any master node.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task GetKeysByPatternAsync_WhenPatternNullOrWhitespace_ThrowsWithoutScanning(string? pattern)
    {
        Func<Task> act = () => CreateSut().GetKeysByPatternAsync(pattern!);

        await act.Should().ThrowAsync<ArgumentException>();
        _mockCluster.Verify(c => c.ForEachMasterAsync(It.IsAny<Func<StackExchange.Redis.IServer, Task>>()), Times.Never);
    }

    #endregion

    #region Policy store

    /// <summary>
    /// Verifies that a policy stored with SetPolicyAsync supplies the default expiration for a
    /// SetAsync call that does not specify one.
    /// </summary>
    [Fact]
    public async Task SetAsync_WhenPolicyStored_UsesPolicyDefaultExpiration()
    {
        const string key = "product:1";
        var sut = CreateSut();
        await sut.SetPolicyAsync(new CachePolicy { Key = key, DefaultExpiration = TimeSpan.FromMinutes(5) });

        await sut.SetAsync(key, "value");

        _mockDatabase.Verify(db => db.StringSetAsync(
                key, It.IsAny<RedisValue>(), TimeSpan.FromMinutes(5)),
            Times.Once);
    }

    /// <summary>
    /// Verifies that a second SetPolicyAsync for the same key replaces the first, so subsequent
    /// writes use the updated expiration.
    /// </summary>
    [Fact]
    public async Task SetAsync_WhenPolicyUpdated_UsesLatestDefaultExpiration()
    {
        const string key = "product:1";
        var sut = CreateSut();
        await sut.SetPolicyAsync(new CachePolicy { Key = key, DefaultExpiration = TimeSpan.FromMinutes(5) });
        await sut.SetPolicyAsync(new CachePolicy { Key = key, DefaultExpiration = TimeSpan.FromMinutes(10) });

        await sut.SetAsync(key, "value");

        _mockDatabase.Verify(db => db.StringSetAsync(
                key, It.IsAny<RedisValue>(), TimeSpan.FromMinutes(10)),
            Times.Once);
        _mockDatabase.Verify(db => db.StringSetAsync(
                key, It.IsAny<RedisValue>(), TimeSpan.FromMinutes(5)),
            Times.Never);
    }

    /// <summary>
    /// Verifies that an explicit expiration passed to SetAsync takes precedence over the stored
    /// policy's default expiration.
    /// </summary>
    [Fact]
    public async Task SetAsync_WhenExplicitExpirationGiven_OverridesPolicyDefault()
    {
        const string key = "product:1";
        var sut = CreateSut();
        await sut.SetPolicyAsync(new CachePolicy { Key = key, DefaultExpiration = TimeSpan.FromMinutes(5) });

        await sut.SetAsync(key, "value", TimeSpan.FromSeconds(30));

        _mockDatabase.Verify(db => db.StringSetAsync(
                key, It.IsAny<RedisValue>(), TimeSpan.FromSeconds(30)),
            Times.Once);
    }

    /// <summary>
    /// Verifies that the policy applied to write-through persistence, so WriteAsync without an
    /// explicit expiration uses the stored default.
    /// </summary>
    [Fact]
    public async Task WriteAsync_WhenPolicyStored_UsesPolicyDefaultExpiration()
    {
        const string key = "product:2";
        var sut = CreateSut();
        await sut.SetPolicyAsync(new CachePolicy { Key = key, DefaultExpiration = TimeSpan.FromMinutes(2) });

        await sut.WriteAsync(key, "value", () => Task.FromResult("value"));

        _mockDatabase.Verify(db => db.StringSetAsync(
                key, It.IsAny<RedisValue>(), TimeSpan.FromMinutes(2)),
            Times.Once);
    }

    #endregion
}
