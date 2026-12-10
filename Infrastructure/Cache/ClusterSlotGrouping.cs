#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using StackExchange.Redis;

namespace RedisCachePatterns.Infrastructure.Cache;

/// <summary>
/// Groups keys by Redis Cluster hash slot so that each group can be sent as one multi-key
/// command (<c>DEL</c>, <c>MGET</c>) without being rejected with <c>CROSSSLOT</c>.
/// </summary>
internal static class ClusterSlotGrouping
{
    /// <summary>
    /// Removes duplicate keys (ordinal comparison) and groups the remainder by hash slot.
    /// Keys that share a slot (e.g. via a hash tag) land in the same group.
    /// </summary>
    /// <param name="cluster">The cluster used to compute hash slots.</param>
    /// <param name="keys">The keys to group. May contain duplicates.</param>
    /// <returns>One group per distinct slot, each holding only keys from that slot.</returns>
    internal static IGrouping<int, string>[] GroupKeysBySlot(IRedisClusterConnection cluster, IEnumerable<string> keys) =>
        keys.Distinct(StringComparer.Ordinal)
            .GroupBy(cluster.GetSlotForKey)
            .ToArray();
}
