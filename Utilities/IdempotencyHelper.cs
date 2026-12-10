#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace RedisCachePatterns.Utilities;

/// <summary>
/// Idempotency helper for ensuring operations are executed only once
/// Prevents duplicate processing of requests in distributed systems
/// </summary>
public class IdempotencyHelper
{
    private readonly ConcurrentDictionary<string, IdempotencyRecord> _records = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _inFlight = new();
    private readonly TimeSpan _recordRetention;

    public IdempotencyHelper(TimeSpan? recordRetention = null)
    {
        _recordRetention = recordRetention ?? TimeSpan.FromHours(24);
    }

    /// <summary>
    /// Checks if operation with given idempotency key has been processed
    /// </summary>
    public bool IsProcessed(string idempotencyKey)
    {
        if (_records.TryGetValue(idempotencyKey, out var record))
        {
            return (DateTime.UtcNow - record.ProcessedAt) < _recordRetention;
        }
        return false;
    }

    /// <summary>
    /// Marks operation as processed and stores result for idempotent retrieval
    /// </summary>
    public void MarkAsProcessed<T>(string idempotencyKey, T result)
    {
        _records[idempotencyKey] = new IdempotencyRecord
        {
            Key = idempotencyKey,
            Result = result,
            ProcessedAt = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Gets previously stored result for idempotent operation
    /// </summary>
    public T? GetResult<T>(string idempotencyKey)
    {
        if (_records.TryGetValue(idempotencyKey, out var record)
            && (DateTime.UtcNow - record.ProcessedAt) < _recordRetention)
        {
            return (T?)record.Result;
        }
        return default;
    }

    /// <summary>
    /// Executes operation idempotently - returns cached result if key was already processed.
    /// Concurrent callers with the same key share one execution; a faulted execution is not
    /// recorded, so a later call with the same key runs the operation again.
    /// </summary>
    public async Task<T> ExecuteIdempotentlyAsync<T>(
        string idempotencyKey,
        Func<Task<T>> operation)
    {
        if (TryGetLiveRecord(idempotencyKey, out var recorded))
        {
            return (T)recorded.Result!;
        }

        var execution = _inFlight.GetOrAdd(
            idempotencyKey,
            _ => new Lazy<Task<object?>>(() => ExecuteOnceAsync(idempotencyKey, operation)));

        try
        {
            return (T)(await execution.Value)!;
        }
        finally
        {
            // Remove only this execution's slot, so a newer execution for the same key is not dropped.
            ((ICollection<KeyValuePair<string, Lazy<Task<object?>>>>)_inFlight).Remove(
                new KeyValuePair<string, Lazy<Task<object?>>>(idempotencyKey, execution));
        }
    }

    /// <summary>
    /// Cleans up expired idempotency records
    /// </summary>
    public int CleanupExpiredRecords()
    {
        var expiredKeys = _records
            .Where(x => (DateTime.UtcNow - x.Value.ProcessedAt) > _recordRetention)
            .Select(x => x.Key)
            .ToList();

        foreach (var key in expiredKeys)
        {
            _records.TryRemove(key, out _);
        }

        return expiredKeys.Count;
    }

    private async Task<object?> ExecuteOnceAsync<T>(
        string idempotencyKey,
        Func<Task<T>> operation)
    {
        // Re-check under the in-flight slot: a previous execution may have completed
        // between the fast-path check and this caller registering its slot.
        if (TryGetLiveRecord(idempotencyKey, out var recorded))
        {
            return recorded.Result;
        }

        var result = await operation();
        MarkAsProcessed(idempotencyKey, result);
        return result;
    }

    private bool TryGetLiveRecord(
        string idempotencyKey,
        [NotNullWhen(true)] out IdempotencyRecord? record)
    {
        if (_records.TryGetValue(idempotencyKey, out record)
            && (DateTime.UtcNow - record.ProcessedAt) < _recordRetention)
        {
            return true;
        }
        record = null;
        return false;
    }

    private class IdempotencyRecord
    {
        public string Key { get; set; } = string.Empty;
        public object? Result { get; set; }
        public DateTime ProcessedAt { get; set; }
    }
}
