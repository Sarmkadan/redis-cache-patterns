using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RedisCachePatterns.Services;

/// <summary>
/// Cache-aside with negative caching: null loader results are stored as a string sentinel
/// ("__NEGATIVE__") under the same key with a short TTL, so repeated misses for nonexistent
/// entities do not repeatedly hit the data source (cache penetration protection).
/// </summary>
public sealed class NegativeCacheService
{
    /// <summary>Sentinel stored in Redis to mark a known-missing value.</summary>
    public const string NegativeSentinel = "__NEGATIVE__";

    private readonly ICacheService _cache;
    private long _negativeHits;
    /// <summary>TTL applied to negative (sentinel) entries.</summary>
    public TimeSpan NegativeTtl { get; private set; }
    /// <summary>Count of lookups answered by a cached negative entry.</summary>
    public long NegativeHits => Interlocked.Read(ref _negativeHits);

    public NegativeCacheService(ICacheService cache, TimeSpan? negativeTtl = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (negativeTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(negativeTtl));
        }

        _cache = cache;
        NegativeTtl = negativeTtl ?? TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// Cache-aside for reference types: a single read of the raw entry decides between a negative hit
    /// (sentinel), a positive hit (deserialized to T), or a miss, in which case loadFn is called.
    /// Null results are cached as the sentinel with NegativeTtl.
    /// </summary>
    public async Task<T?> GetOrLoadWithNegativeCachingAsync<T>(string key, Func<Task<T?>> loadFn, TimeSpan? expiration = null) where T : class
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(loadFn);

        // One read: JsonElement accepts any stored JSON, so sentinel and positive entries both parse.
        var cached = await _cache.GetAsync<JsonElement?>(key);
        if (IsSentinel(cached))
        {
            Interlocked.Increment(ref _negativeHits);
            return null;
        }

        if (cached is { ValueKind: not JsonValueKind.Null } positive)
        {
            return positive.Deserialize<T>();
        }

        // Load from source
        var loadedValue = await loadFn();

        if (loadedValue == null)
        {
            // Cache the negative sentinel
            await _cache.SetAsync(key, NegativeSentinel, NegativeTtl);
            return null;
        }

        // Cache the actual value with the provided expiration or default
        await _cache.SetAsync(key, loadedValue, expiration);
        return loadedValue;
    }

    /// <summary>True if the key currently holds a negative sentinel.</summary>
    public async Task<bool> IsNegativelyCachedAsync(string key)
    {
        var value = await _cache.GetAsync<JsonElement?>(key);
        return IsSentinel(value);
    }

    private static bool IsSentinel(JsonElement? value)
    {
        return value is { ValueKind: JsonValueKind.String } element
            && element.GetString() == NegativeSentinel;
    }

    /// <summary>Explicitly mark a key as known-missing for NegativeTtl.</summary>
    public Task MarkNegativeAsync(string key)
    {
        return _cache.SetAsync(key, NegativeSentinel, NegativeTtl);
    }

    /// <summary>Removes a negative entry so the next lookup retries the loader. Returns true if one existed.</summary>
    public async Task<bool> ClearNegativeAsync(string key)
    {
        var wasNegative = await IsNegativelyCachedAsync(key);
        if (wasNegative)
        {
            await _cache.RemoveAsync(key);
        }
        return wasNegative;
    }
}
