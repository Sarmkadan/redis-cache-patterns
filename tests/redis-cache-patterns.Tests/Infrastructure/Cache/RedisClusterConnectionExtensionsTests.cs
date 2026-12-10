#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using FluentAssertions;
using Moq;
using RedisCachePatterns.Infrastructure.Cache;
using StackExchange.Redis;
using Xunit;

namespace RedisCachePatterns.Tests.Infrastructure.Cache;

/// <summary>
/// Unit tests for the batched, slot-aware pattern delete in <see cref="RedisClusterConnectionExtensions"/>.
/// Redis Cluster rejects a <c>DEL</c> whose keys span slots, so these tests verify that every
/// <c>DEL</c> targets a single slot, that batches are bounded, and that the total counts only keys
/// actually removed.
/// </summary>
public class RedisClusterConnectionExtensionsTests
{
    private readonly Mock<IRedisClusterConnection> _mockCluster = new();
    private readonly Mock<IDatabase> _mockDatabase = new();
    private readonly Dictionary<string, int> _slots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keyspace = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<string[]> _deleteCalls = new();
    private readonly List<IServer> _servers = new();

    public RedisClusterConnectionExtensionsTests()
    {
        _mockCluster.Setup(c => c.GetDatabase(It.IsAny<int>())).Returns(_mockDatabase.Object);
        _mockCluster.Setup(c => c.GetSlotForKey(It.IsAny<string>()))
            .Returns((string key) => _slots[key]);
        _mockCluster.Setup(c => c.ForEachMasterAsync(It.IsAny<Func<IServer, Task>>()))
            .Returns((Func<IServer, Task> action) => Task.WhenAll(_servers.Select(action)));

        // Fake keyspace: DEL counts only keys that are still present, as Redis does.
        _mockDatabase.Setup(db => db.KeyDeleteAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .Returns((RedisKey[] keys, CommandFlags _) =>
            {
                var names = keys.Select(k => k.ToString()).ToArray();
                _deleteCalls.Add(names);
                long removed;
                lock (_keyspace)
                {
                    removed = names.Count(_keyspace.Remove);
                }

                return Task.FromResult(removed);
            });
    }

    /// <summary>
    /// Verifies that keys spread over several slots and masters are deleted with single-slot
    /// <c>DEL</c> calls, and that a key returned twice by <c>SCAN</c> is counted once.
    /// </summary>
    [Fact]
    public async Task DeleteMatchingKeysAsync_WhenKeysSpanSlotsAndMasters_NoDeleteMixesSlotsAndTotalIsCorrect()
    {
        Register("product:a", 100);
        Register("product:b", 100);
        Register("product:c", 200);
        Register("product:d", 300);
        Register("product:e", 100);
        AddMaster("product:a", "product:b", "product:c", "product:a");
        AddMaster("product:d", "product:e");

        var deleted = await RedisClusterConnectionExtensions.DeleteMatchingKeysAsync(_mockCluster.Object, "product:*");

        deleted.Should().Be(5);
        _keyspace.Should().BeEmpty();
        _deleteCalls.Should().NotBeEmpty();
        foreach (var call in _deleteCalls)
        {
            call.Select(k => _slots[k]).Distinct().Should().HaveCount(1, "a DEL must not mix hash slots");
        }
    }

    /// <summary>
    /// Verifies that a large match set is split into batches no larger than
    /// <see cref="RedisClusterConnectionExtensions.KeyBatchSize"/>, each still single-slot, and that
    /// the total equals the number of matched keys.
    /// </summary>
    [Fact]
    public async Task DeleteMatchingKeysAsync_WhenManyKeys_SendsBoundedSingleSlotBatches()
    {
        const int keyCount = 1000;
        var names = new List<string>(keyCount);
        for (var i = 0; i < keyCount; i++)
        {
            names.Add(Register($"session:{i}", slot: i % 4));
        }

        AddMaster(names.ToArray());

        var deleted = await RedisClusterConnectionExtensions.DeleteMatchingKeysAsync(_mockCluster.Object, "session:*");

        deleted.Should().Be(keyCount);
        _keyspace.Should().BeEmpty();
        _deleteCalls.Should().AllSatisfy(call =>
        {
            call.Length.Should().BeLessThanOrEqualTo(RedisClusterConnectionExtensions.KeyBatchSize);
            call.Select(k => _slots[k]).Distinct().Should().HaveCount(1, "a DEL must not mix hash slots");
        });
    }

    private string Register(string key, int slot)
    {
        _slots[key] = slot;
        lock (_keyspace)
        {
            _keyspace.Add(key);
        }

        return key;
    }

    private void AddMaster(params string[] keys)
    {
        var server = new Mock<IServer>();
        server.Setup(s => s.KeysAsync(
                It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(),
                It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
            .Returns(ToAsyncEnumerable(keys));
        _servers.Add(server.Object);
    }

    private static async IAsyncEnumerable<RedisKey> ToAsyncEnumerable(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            await Task.Yield();
            yield return key;
        }
    }
}
