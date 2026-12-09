#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.Extensions.Logging;
using RedisCachePatterns.Events;

namespace RedisCachePatterns.Services;

/// <summary>
/// Service for managing cache invalidation strategies and patterns.
/// Supports tag-based invalidation, pattern matching, and co-tag dependency removal.
/// </summary>
/// <remarks>
/// The tag index is held in process memory. It is not persisted to Redis and is not shared
/// between nodes, so tags registered on one instance are invisible to another. Key and pattern
/// removal go through <see cref="ICacheService"/> and therefore affect the shared Redis keyspace.
/// For cross-node delivery, use <see cref="IDistributedInvalidationBroadcaster"/>.
/// Registered as a singleton by <c>ServiceRegistration</c>.
/// </remarks>
public class CacheInvalidationService
{
    private readonly ICacheService _cacheService;
    private readonly IEventPublisher _eventPublisher;
    private readonly ILogger<CacheInvalidationService> _logger;
    private readonly Dictionary<string, HashSet<string>> _tagIndex = new();
    private readonly Lock _tagLock = new();

    /// <summary>
    /// Initializes a new instance of <see cref="CacheInvalidationService"/>.
    /// </summary>
    /// <param name="cacheService">Cache used to remove keys. Typically the decorated <see cref="ICacheService"/> chain.</param>
    /// <param name="eventPublisher">Receives a <see cref="CacheInvalidatedEvent"/> after each tag or pattern invalidation.</param>
    /// <param name="logger">Logger for invalidation diagnostics.</param>
    public CacheInvalidationService(
        ICacheService cacheService,
        IEventPublisher eventPublisher,
        ILogger<CacheInvalidationService> logger)
    {
        _cacheService = cacheService;
        _eventPublisher = eventPublisher;
        _logger = logger;
    }

    /// <summary>
    /// Registers a cache key with one or more tags for group invalidation.
    /// Thread-safe: uses lock to protect the in-memory tag index.
    /// </summary>
    /// <remarks>
    /// Registration is idempotent: registering the same key and tag twice has no further effect.
    /// Null, empty, or whitespace tags are skipped. If <paramref name="tags"/> is null or empty,
    /// the call returns without changes. The key itself is not written to Redis.
    /// </remarks>
    /// <param name="cacheKey">The cache key to track, for example <c>product:42</c>.</param>
    /// <param name="tags">Zero or more group names, for example <c>catalog</c> or <c>category:7</c>.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="cacheKey"/> is null, empty, or whitespace.</exception>
    public void RegisterKeyWithTags(string cacheKey, params string[] tags)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
        {
            throw new ArgumentException("Cache key cannot be null or whitespace", nameof(cacheKey));
        }

        if (tags is null || tags.Length == 0)
        {
            return;
        }

        lock (_tagLock)
        {
            foreach (var tag in tags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                {
                    continue;
                }

                if (!_tagIndex.TryGetValue(tag, out var keys))
                {
                    keys = new HashSet<string>();
                    _tagIndex[tag] = keys;
                }

                keys.Add(cacheKey);
            }
        }

        _logger.LogDebug("Cache key registered with tags: {Key} | Tags: {Tags}", cacheKey, string.Join(", ", tags));
    }

    /// <summary>
    /// Invalidates all cache keys associated with a tag.
    /// </summary>
    /// <remarks>
    /// The tag is removed from the index under lock, then each of its keys is removed through
    /// <see cref="ICacheService.RemoveAsync"/>. A failure on one key is logged and skipped; the
    /// remaining keys are still processed. The tag's keys are not removed from the other tags they
    /// belong to, so those sets can hold stale entries. Those entries are harmless because removing
    /// a missing key does nothing. If the tag is unknown, nothing is published.
    /// </remarks>
    /// <param name="tag">The tag whose keys should be removed.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="tag"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="tag"/> is empty.</exception>
    /// <returns>A task that completes after all removals and the <see cref="CacheInvalidatedEvent"/> have been processed.</returns>
    public async Task InvalidateByTagAsync(string tag)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        List<string> keysToRemove;
        lock (_tagLock)
        {
            if (!_tagIndex.TryGetValue(tag, out var keys))
            {
                _logger.LogDebug("No keys found for tag: {Tag}", tag);
                return;
            }

            keysToRemove = keys.ToList();
            _tagIndex.Remove(tag);
        }

        var removedCount = 0;

        foreach (var key in keysToRemove)
        {
            try
            {
                await _cacheService.RemoveAsync(key);
                removedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to invalidate key: {Key}", key);
            }
        }

        // Publish invalidation event
        await _eventPublisher.PublishAsync(new CacheInvalidatedEvent
        {
            Source = nameof(CacheInvalidationService),
            CacheKeyPattern = $"tag:{tag}",
            KeysAffected = removedCount
        });

        _logger.LogInformation("Cache invalidated by tag: {Tag} | KeysRemoved: {Count}", tag, removedCount);
    }

    /// <summary>
    /// Invalidates all cache keys matching a Redis glob pattern.
    /// </summary>
    /// <remarks>
    /// Matching keys are listed with <see cref="ICacheService.GetKeysByPatternAsync"/>, then removed
    /// one at a time with <see cref="ICacheService.RemoveAsync"/>. Unlike the tag variant, an error
    /// on any key stops the operation and propagates, so some keys may already be removed. The
    /// <c>KeysAffected</c> value in the published event is the number of matched keys, not the number
    /// confirmed removed. The tag index is not updated. For a large keyspace, prefer
    /// <see cref="ICacheService.RemoveByPatternAsync"/>, which deletes the matches in one batch.
    /// </remarks>
    /// <param name="pattern">A Redis glob pattern such as <c>product:*</c>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="pattern"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="pattern"/> is empty.</exception>
    /// <returns>A task that completes after all matched keys are processed and the event is published.</returns>
    public async Task InvalidateByPatternAsync(string pattern)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        var keys = await _cacheService.GetKeysByPatternAsync(pattern);
        var keyList = keys.ToList();

        foreach (var key in keyList)
        {
            await _cacheService.RemoveAsync(key);
        }

        // Publish invalidation event
        await _eventPublisher.PublishAsync(new CacheInvalidatedEvent
        {
            Source = nameof(CacheInvalidationService),
            CacheKeyPattern = pattern,
            KeysAffected = keyList.Count
        });

        _logger.LogInformation("Cache invalidated by pattern: {Pattern} | KeysRemoved: {Count}", pattern, keyList.Count);
    }

    /// <summary>
    /// Invalidates a cache entry and every key that shares a tag with it.
    /// </summary>
    /// <remarks>
    /// "Dependencies" here means co-tagged keys, not an explicit dependency graph. The method removes
    /// <paramref name="cacheKey"/>, then removes every other key found in any tag set that contains
    /// it. Keys are removed but not unregistered from the index. The tag index is read without taking
    /// the tag lock, so do not call this concurrently with <see cref="RegisterKeyWithTags"/>. Doing so
    /// can throw an <see cref="InvalidOperationException"/> from the enumeration.
    /// </remarks>
    /// <param name="cacheKey">The key to invalidate, together with its co-tagged keys.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="cacheKey"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="cacheKey"/> is empty.</exception>
    /// <returns>A task that completes after the key and its co-tagged keys have been removed.</returns>
    public async Task InvalidateWithDependenciesAsync(string cacheKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);
        await _cacheService.RemoveAsync(cacheKey);

        // Find and remove dependent keys (in production would maintain explicit dependency graph)
        var relatedKeys = _tagIndex.Values
            .Where(keys => keys.Contains(cacheKey))
            .SelectMany(keys => keys)
            .Distinct()
            .ToList();

        foreach (var relatedKey in relatedKeys)
        {
            if (relatedKey != cacheKey)
            {
                await _cacheService.RemoveAsync(relatedKey);
            }
        }

        _logger.LogInformation("Cache invalidated with dependencies: {Key} | RelatedKeysRemoved: {Count}",
            cacheKey, relatedKeys.Count);
    }

    /// <summary>
    /// Gets all keys currently registered under a tag.
    /// </summary>
    /// <remarks>
    /// Returns a snapshot taken under the tag lock, so later registrations or invalidations do not
    /// change the returned sequence. An unknown tag yields an empty sequence, not an exception.
    /// </remarks>
    /// <param name="tag">The tag to look up.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="tag"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="tag"/> is empty.</exception>
    /// <returns>The keys registered under <paramref name="tag"/>, or an empty sequence if there are none.</returns>
    public IEnumerable<string> GetKeysByTag(string tag)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        lock (_tagLock)
        {
            return _tagIndex.TryGetValue(tag, out var keys)
                ? keys.ToList() // Return a snapshot to avoid mutation during enumeration
                : Enumerable.Empty<string>();
        }
    }
}
