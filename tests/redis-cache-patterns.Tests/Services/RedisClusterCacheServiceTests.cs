#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using RedisCachePatterns.Infrastructure.Cache;
using RedisCachePatterns.Services;
using StackExchange.Redis;
using Xunit;

namespace RedisCachePatterns.Tests.Services;

/// <summary>
/// Unit tests for the slot-aware multi-key operations of <see cref="RedisClusterCacheService"/>.
/// Redis Cluster rejects multi-key commands whose keys hash to different slots, so these tests
/// verify that <c>DEL</c> and <c>MGET</c> batches are split per hash slot.
/// </summary>
public class RedisClusterCacheServiceTests
{
    private readonly Mock<IRedisClusterConnection> _mockCluster = new();
    private readonly Mock<IDatabase> _mockDatabase = new();
    private readonly Mock<IServer> _mockServer = new();
    private readonly Mock<ILogger<RedisClusterCacheService>> _mockLogger = new();
    private readonly Dictionary<string, int> _slots = new(StringComparer.Ordinal);
    private readonly RedisClusterCacheService _sut;

    public RedisClusterCacheServiceTests()
    {
        _mockCluster.Setup(c => c.GetDatabase(It.IsAny<int>())).Returns(_mockDatabase.Object);
        _mockCluster.Setup(c => c.GetSlotForKey(It.IsAny<string>()))
            .Returns((string key) => _slots[key]);

        _mockDatabase.Setup(db => db.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(0L);

        _sut = new RedisClusterCacheService(
            _mockCluster.Object,
            new RedisCachePatterns.Configuration.ClusterConfiguration { Endpoints = ["localhost:7000"] },
            _mockLogger.Object);
    }

    #region RemoveByPatternAsync Tests

    /// <summary>
    /// Verifies that keys spread over several slots are deleted with one DEL per slot,
    /// and that no DEL mixes keys from different slots.
    /// </summary>
    [Fact]
    public async Task RemoveByPatternAsync_WhenKeysSpanSlots_IssuesOneDeletePerSlot()
    {
        // Arrange
        _slots["product:a"] = 100;
        _slots["product:b"] = 100;
        _slots["product:c"] = 200;
        SetupScanResult("product:a", "product:b", "product:c");

        // Act
        await _sut.RemoveByPatternAsync("product:*");

        // Assert
        _mockDatabase.Verify(db => db.KeyDeleteAsync(
                It.Is<RedisKey[]>(ks => SameKeys(ks, "product:a", "product:b")),
                CommandFlags.None),
            Times.Once);
        _mockDatabase.Verify(db => db.KeyDeleteAsync(
                It.Is<RedisKey[]>(ks => SameKeys(ks, "product:c")),
                CommandFlags.None),
            Times.Once);
        _mockDatabase.Verify(db => db.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()),
            Times.Exactly(2));
    }

    /// <summary>
    /// Verifies that when the scan matches nothing, no DEL is sent at all.
    /// </summary>
    [Fact]
    public async Task RemoveByPatternAsync_WhenNoKeysMatch_DoesNotIssueDelete()
    {
        // Arrange
        SetupScanResult();

        // Act
        await _sut.RemoveByPatternAsync("product:*");

        // Assert
        _mockDatabase.Verify(db => db.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()),
            Times.Never);
    }

    #endregion

    #region GetManyAsync Tests

    /// <summary>
    /// Verifies that values from several slot batches are mapped back to the correct keys,
    /// missing keys map to null, and the result keeps the caller's key order.
    /// </summary>
    [Fact]
    public async Task GetManyAsync_WhenKeysSpanSlots_MapsValuesToCorrectKeys()
    {
        // Arrange
        string[] keys = ["product:a", "product:b", "product:miss", "product:c"];
        _slots["product:a"] = 100;
        _slots["product:b"] = 200;
        _slots["product:miss"] = 100;
        _slots["product:c"] = 300;
        SetupMget(missingKeys: "product:miss");

        // Act
        var result = await _sut.GetManyAsync<string>(keys);

        // Assert
        result.Keys.Should().Equal(keys);
        result["product:a"].Should().Be("product:a");
        result["product:b"].Should().Be("product:b");
        result["product:c"].Should().Be("product:c");
        result["product:miss"].Should().BeNull();
    }

    /// <summary>
    /// Verifies that one MGET is sent per slot group, with each key appearing in exactly one batch.
    /// </summary>
    [Fact]
    public async Task GetManyAsync_WhenKeysSpanSlots_IssuesOneMgetPerSlot()
    {
        // Arrange
        string[] keys = ["product:a", "product:b", "product:c"];
        _slots["product:a"] = 100;
        _slots["product:b"] = 100;
        _slots["product:c"] = 200;
        SetupMget();

        // Act
        await _sut.GetManyAsync<string>(keys);

        // Assert
        _mockDatabase.Verify(db => db.StringGetAsync(
                It.Is<RedisKey[]>(ks => SameKeys(ks, "product:a", "product:b")),
                CommandFlags.None),
            Times.Once);
        _mockDatabase.Verify(db => db.StringGetAsync(
                It.Is<RedisKey[]>(ks => SameKeys(ks, "product:c")),
                CommandFlags.None),
            Times.Once);
        _mockDatabase.Verify(db => db.StringGetAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()),
            Times.Exactly(2));
    }

    /// <summary>
    /// Verifies that an empty key collection returns an empty result without touching Redis.
    /// </summary>
    [Fact]
    public async Task GetManyAsync_WhenKeysEmpty_ReturnsEmptyWithoutRedisCalls()
    {
        // Act
        var result = await _sut.GetManyAsync<string>(Array.Empty<string>());

        // Assert
        result.Should().BeEmpty();
        _mockDatabase.Verify(db => db.StringGetAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()),
            Times.Never);
    }

    #endregion

    #region GetKeysByPatternAsync Tests

    /// <summary>
    /// Verifies that a key reported by two masters during slot migration is returned only once.
    /// </summary>
    [Fact]
    public async Task GetKeysByPatternAsync_WhenMastersReturnOverlappingKeys_ReturnsEachKeyOnce()
    {
        // Arrange
        var serverA = new Mock<IServer>();
        var serverB = new Mock<IServer>();
        serverA.Setup(s => s.KeysAsync(
                It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(),
                It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
            .Returns(ToAsync(new RedisKey[] { "product:a", "product:b" }));
        serverB.Setup(s => s.KeysAsync(
                It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(),
                It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
            .Returns(ToAsync(new RedisKey[] { "product:b", "product:c" }));

        _mockCluster.Setup(c => c.ForEachMasterAsync(It.IsAny<Func<IServer, Task>>()))
            .Returns((Func<IServer, Task> action) => Task.WhenAll(action(serverA.Object), action(serverB.Object)));

        // Act
        var result = (await _sut.GetKeysByPatternAsync("product:*")).ToArray();

        // Assert
        result.Should().HaveCount(3);
        result.Should().BeEquivalentTo(new[] { "product:a", "product:b", "product:c" });
    }

    #endregion

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Configures the mocked cluster so that a pattern scan over every master returns <paramref name="keys"/>.
    /// </summary>
    private void SetupScanResult(params string[] keys)
    {
        _mockServer.Setup(s => s.KeysAsync(
                It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(),
                It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
            .Returns(ToAsync(keys.Select(k => (RedisKey)k)));

        _mockCluster.Setup(c => c.ForEachMasterAsync(It.IsAny<Func<IServer, Task>>()))
            .Returns((Func<IServer, Task> action) => action(_mockServer.Object));
    }

    /// <summary>
    /// Configures StringGetAsync to answer each batch from its own keys: every key returns its
    /// JSON-serialized name, except <paramref name="missingKeys"/> which return null.
    /// </summary>
    private void SetupMget(string? missingKeys = null)
    {
        _mockDatabase.Setup(db => db.StringGetAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .Returns((RedisKey[] batch, CommandFlags _) =>
            {
                RedisValue[] values = batch
                    .Select(k => k.ToString() == missingKeys
                        ? RedisValue.Null
                        : (RedisValue)JsonSerializer.Serialize(k.ToString()))
                    .ToArray();
                return Task.FromResult(values);
            });
    }

    private static bool SameKeys(RedisKey[] actual, params string[] expected) =>
        actual.Select(k => k.ToString()).OrderBy(k => k, StringComparer.Ordinal)
            .SequenceEqual(expected.OrderBy(k => k, StringComparer.Ordinal), StringComparer.Ordinal);

    private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
    }
}
