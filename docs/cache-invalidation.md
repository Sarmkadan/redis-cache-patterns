# Cache Invalidation Strategies

This guide covers the four ways this library removes cached data:

1. **Key invalidation**: remove one exact key.
2. **Pattern invalidation**: remove every key matching a Redis glob.
3. **Tag-based invalidation**: remove every key registered under a group name.
4. **Pub/sub broadcast**: tell every node in the cluster to remove a key or pattern.

The first three are local operations on Redis. The fourth is the only one that reaches other application instances without a read from Redis.

| Strategy | Scope | API | Use when |
|---|---|---|---|
| Key | One exact key, shared Redis | `ICacheService.RemoveAsync` | You know the key, e.g. after a single-row update |
| Pattern | Glob match, shared Redis | `ICacheService.RemoveByPatternAsync`, `CacheInvalidationService.InvalidateByPatternAsync` | Keys share a prefix, e.g. `product:*` |
| Tag | Keys registered in the process-local tag index | `CacheInvalidationService.RegisterKeyWithTags` / `InvalidateByTagAsync` | One write affects many keys that have no shared prefix |
| Broadcast | Redis Pub/Sub (optional Stream fallback) | `IDistributedInvalidationBroadcaster` | Other nodes may hold local copies and must drop them |

## 1. Key invalidation

Remove a single key after the source of truth changes.

```csharp
using RedisCachePatterns.Services;

public sealed class ProductWriter
{
    private readonly ICacheService _cache;
    private readonly IProductRepository _repository;

    public ProductWriter(ICacheService cache, IProductRepository repository)
    {
        _cache = cache;
        _repository = repository;
    }

    public async Task UpdatePriceAsync(int productId, decimal price)
    {
        await _repository.UpdatePriceAsync(productId, price);
        await _cache.RemoveAsync($"product:{productId}");
    }
}
```

Alternatively, `WriteAsync` (write-through) updates the cache and the store in one call, so no explicit removal is needed. See `WriteThroughExample.md`.

## 2. Pattern invalidation

Remove every key matching a Redis glob. Use this when the keys share a prefix.

```csharp
// Direct, batched delete (single KeyDelete call for all matches):
await _cache.RemoveByPatternAsync("product:*");

// Via CacheInvalidationService: lists matches, removes them one at a time,
// and publishes a CacheInvalidatedEvent.
await _invalidationService.InvalidateByPatternAsync("product:*");
```

Notes:

- Pattern matching scans the keyspace on the Redis server. Use narrow patterns such as `product:42:*`, not `*`.
- `RemoveByPatternAsync` is the better choice for bulk removal. `InvalidateByPatternAsync` is slower because it issues one `RemoveAsync` per key, and it stops at the first error without rolling back keys already removed.

## 3. Tag-based invalidation

Tags group keys that do not share a prefix, such as a product and the category listings it appears in. Tags are kept in an in-process index held by `CacheInvalidationService`, which is registered as a singleton.

```csharp
using RedisCachePatterns.Services;

public sealed class CatalogService
{
    private readonly ICacheService _cache;
    private readonly CacheInvalidationService _invalidation;

    public CatalogService(ICacheService cache, CacheInvalidationService invalidation)
    {
        _cache = cache;
        _invalidation = invalidation;
    }

    public async Task<Product?> GetProductAsync(int productId, int categoryId)
    {
        var key = $"product:{productId}";
        var product = await _cache.GetOrLoadAsync(key, () => LoadProductAsync(productId));

        // Register the key under the tags that describe what it depends on.
        _invalidation.RegisterKeyWithTags(key, "catalog", $"category:{categoryId}");
        return product;
    }

    public async Task OnCategoryRenamedAsync(int categoryId)
    {
        // Removes every key registered under this tag, then publishes CacheInvalidatedEvent.
        await _invalidation.InvalidateByTagAsync($"category:{categoryId}");
    }

    private Task<Product> LoadProductAsync(int productId) => throw new NotImplementedException();
}
```

Inspect a tag without removing anything:

```csharp
IEnumerable<string> keys = _invalidation.GetKeysByTag("category:7");
```

Important limitations:

- **The index is local to one process.** A tag registered on node A is unknown to node B, and the index is lost on restart. Tag invalidation therefore does not reach other nodes by itself. Combine it with the broadcast strategy below, or use pattern or key invalidation when the scope must be cluster-wide.
- **Removing a tag does not clean up the other tags.** After `InvalidateByTagAsync("category:7")`, the removed keys may still appear under `catalog`. Removing a missing key is a no-op, so this is harmless, but `GetKeysByTag("catalog")` can return stale keys.
- **Dependency removal is co-tag removal.** `InvalidateWithDependenciesAsync(key)` removes `key` plus every key that shares any tag with it. It is not an explicit dependency graph.

## 4. Pub/sub broadcast

When several application instances keep local copies of the same data, a removal on one instance must reach the others. `DistributedInvalidationBroadcaster` publishes invalidation messages to a Redis Pub/Sub channel (default `cache:invalidation:broadcast`, configurable through `DistributedInvalidationOptions.PubSubChannel`). Each subscribed node removes the affected key or pattern locally when the message arrives.

Register the services with the distributed invalidation extension method in `Configuration/ServiceRegistration.cs` (`AddDistributedInvalidation`). Then, at startup on every node:

```csharp
using RedisCachePatterns.Services;

public sealed class InvalidationListenerHost : IHostedService
{
    private readonly IDistributedInvalidationBroadcaster _broadcaster;

    public InvalidationListenerHost(IDistributedInvalidationBroadcaster broadcaster)
    {
        _broadcaster = broadcaster;
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        _broadcaster.SubscribeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
```

To publish after a write:

```csharp
using RedisCachePatterns.Domain;
using RedisCachePatterns.Services;

// Single key
await _broadcaster.BroadcastAsync(
    "product:42",
    InvalidationReason.DataUpdate,
    source: nameof(ProductService));

// Pattern
await _broadcaster.BroadcastPatternAsync(
    "product:*",
    InvalidationReason.ManualPurge,
    source: "AdminEndpoint");
```

Operational details:

- **Self-suppression.** Each broadcaster instance has an ID and ignores its own messages, so the origin node does not invalidate twice.
- **Stream fallback.** When `DistributedInvalidationOptions.UseStreamFallback` is `true` (the default) and an `IRedisStreamInvalidationService` is supplied, messages are also written to a Redis Stream. Nodes that were offline can then read the Stream and catch up. Pub/Sub alone is fire-and-forget.
- **Reconnect safety.** When the Redis connection is restored, the broadcaster increments an internal generation counter and flushes the local cache, so entries written during the outage are not served.
- **Input limits.** Keys, patterns, and payloads are bounded by `DistributedInvalidationOptions` (`MaxKeyLength`, `MaxKeyPatternLength`, `MaxPatternInvalidationBatchSize`). Oversized messages are rejected.
- **Audit.** `GetHistory()` returns recent invalidation events recorded by this node, newest first, up to `MaxHistorySize`.

## Choosing a strategy

```
Single known key, shared Redis only        -> RemoveAsync
Many keys with a common prefix             -> RemoveByPatternAsync
Keys grouped by a relationship, one node   -> RegisterKeyWithTags + InvalidateByTagAsync
Any of the above, and other nodes cache it -> add BroadcastAsync / BroadcastPatternAsync
```

Keys in Redis are shared by all nodes, so the first two strategies are already cluster-wide for the data they read from Redis. The tag strategy only knows about keys registered on the local process, so `InvalidateByTagAsync` is not cluster-wide. A node cannot broadcast keys it never registered, because `GetKeysByTag` returns only its own index. If you need a cluster-wide group removal, make the group a key prefix and use `BroadcastPatternAsync`, or store tag membership in Redis itself.

## Related

- `CacheInvalidationService.md`: API reference for the tag and pattern service.
- `DistributedInvalidationBroadcaster.md`: API reference for pub/sub broadcast.
- `WriteThroughExample.md`: avoiding invalidation altogether with write-through.
- `CacheTagService.md`: a separate tag service. Check which one fits your use case before choosing.
