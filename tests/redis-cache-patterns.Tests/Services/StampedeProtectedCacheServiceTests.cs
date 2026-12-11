#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using RedisCachePatterns.Domain;
using RedisCachePatterns.Services;
using Xunit;

namespace RedisCachePatterns.Tests.Services;

/// <summary>
/// Unit tests for <see cref="StampedeProtectedCacheService"/> run against an in-memory
/// <see cref="ICacheService"/>. Concurrency is driven by <see cref="TaskCompletionSource"/>
/// gates rather than delays; the timeout used in a few places only bounds how long a test
/// waits before failing and never decides the outcome.
/// </summary>
public class StampedeProtectedCacheServiceTests
{
    private const string Key = "product:7";
    private const string Value = "widget";
    private const int ConcurrentCallers = 50;
    private static readonly TimeSpan SlidingExpiration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureBound = TimeSpan.FromSeconds(10);

    private readonly Mock<ILogger<StampedeProtectedCacheService>> _mockLogger = new();

    /// <summary>
    /// Verifies that 50 concurrent callers on a cold key run the loader exactly once and all receive its value.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentColdMiss_RunsLoaderOnceAndAllCallersGetValue(bool sliding)
    {
        var cache = new InMemoryCacheService();
        var sut = CreateSut(cache);
        var loadCount = 0;
        // Hold the loader until every caller has read the cache, so they all overlap on the key.
        var allCallersReadCache = cache.WaitForReadsAsync(ConcurrentCallers);
        Func<Task<string>> loadFn = async () =>
        {
            Interlocked.Increment(ref loadCount);
            await allCallersReadCache;
            return Value;
        };

        var calls = Enumerable.Range(0, ConcurrentCallers)
            .Select(_ => LoadAsync(sut, sliding, Key, loadFn))
            .ToArray();
        var results = await Task.WhenAll(calls).WaitAsync(FailureBound);

        results.Should().HaveCount(ConcurrentCallers);
        results.Should().AllBeEquivalentTo(Value);
        loadCount.Should().Be(1);
        GetLockCount(sut).Should().Be(0);
    }

    /// <summary>
    /// Verifies that a loader exception reaches the caller that ran it and that the next caller runs the loader again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoaderException_ReachesCallerAndNextCallerRunsLoaderAgain(bool sliding)
    {
        var cache = new InMemoryCacheService();
        var sut = CreateSut(cache);
        var loadCount = 0;
        Func<Task<string>> failingLoad = () =>
        {
            loadCount++;
            return Task.FromException<string>(new InvalidOperationException("loader failed"));
        };

        Func<Task<string?>> firstCall = () => LoadAsync(sut, sliding, Key, failingLoad);
        await firstCall.Should().ThrowAsync<InvalidOperationException>().WithMessage("loader failed");
        loadCount.Should().Be(1);

        var recoveredValue = await LoadAsync(sut, sliding, Key, () =>
        {
            loadCount++;
            return Task.FromResult(Value);
        }).WaitAsync(FailureBound);

        recoveredValue.Should().Be(Value);
        loadCount.Should().Be(2);
        GetLockCount(sut).Should().Be(0);
    }

    /// <summary>
    /// Verifies that the per-key lock dictionary is empty once all callers have completed,
    /// including after a loader failure.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAllCallsComplete_KeyLockDictionaryIsEmpty(bool sliding)
    {
        var cache = new InMemoryCacheService();
        var sut = CreateSut(cache);
        var allCallersReadCache = cache.WaitForReadsAsync(ConcurrentCallers);
        Func<Task<string>> loadFn = async () =>
        {
            await allCallersReadCache;
            return Value;
        };

        var calls = Enumerable.Range(0, ConcurrentCallers)
            .Select(_ => LoadAsync(sut, sliding, Key, loadFn))
            .ToArray();
        await Task.WhenAll(calls).WaitAsync(FailureBound);
        GetLockCount(sut).Should().Be(0);

        var otherKey = "product:8";
        Func<Task<string?>> failingCall = () =>
            LoadAsync(sut, sliding, otherKey, () => Task.FromException<string>(new InvalidOperationException("boom")));
        await failingCall.Should().ThrowAsync<InvalidOperationException>();
        GetLockCount(sut).Should().Be(0);
    }

    /// <summary>
    /// Verifies that a loader blocked on one key does not prevent a different key from loading.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferentKeys_LoadInParallelWithoutBlockingEachOther(bool sliding)
    {
        var cache = new InMemoryCacheService();
        var sut = CreateSut(cache);
        var slowLoaderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowLoader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task<string>> slowLoad = async () =>
        {
            slowLoaderEntered.TrySetResult();
            await releaseSlowLoader.Task;
            return "slow";
        };

        var slowCall = LoadAsync(sut, sliding, "product:1", slowLoad);
        await slowLoaderEntered.Task.WaitAsync(FailureBound);

        // Completes only if key "product:2" does not wait on the lock held for "product:1".
        var fastResult = await LoadAsync(sut, sliding, "product:2", () => Task.FromResult("fast"))
            .WaitAsync(FailureBound);

        fastResult.Should().Be("fast");
        slowCall.IsCompleted.Should().BeFalse();

        releaseSlowLoader.SetResult();
        (await slowCall.WaitAsync(FailureBound)).Should().Be("slow");
        GetLockCount(sut).Should().Be(0);
    }

    private StampedeProtectedCacheService CreateSut(ICacheService cache) =>
        new(cache, _mockLogger.Object);

    private static Task<string?> LoadAsync(
        StampedeProtectedCacheService sut,
        bool sliding,
        string key,
        Func<Task<string>> loadFn) =>
        sliding
            ? sut.GetOrLoadWithSlidingExpirationAsync(key, loadFn, SlidingExpiration)
            : sut.GetOrLoadAsync(key, loadFn);

    private static int GetLockCount(StampedeProtectedCacheService sut)
    {
        var field = typeof(StampedeProtectedCacheService).GetField(
            "_keyLocks", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull("the per-key lock dictionary is expected to exist");
        return ((ICollection)field!.GetValue(sut)!).Count;
    }

    /// <summary>
    /// Minimal in-memory <see cref="ICacheService"/>. Only the members the decorator delegates to
    /// for reads and writes are implemented; everything else throws.
    /// </summary>
    private sealed class InMemoryCacheService : ICacheService
    {
        private readonly ConcurrentDictionary<string, object?> _values = new(StringComparer.Ordinal);
        private readonly object _sync = new();
        private readonly List<(int Target, TaskCompletionSource Signal)> _readWaiters = new();
        private int _reads;

        /// <summary>
        /// Returns a task that completes once <see cref="GetAsync{T}"/> has been called at least <paramref name="count"/> times.
        /// </summary>
        public Task WaitForReadsAsync(int count)
        {
            lock (_sync)
            {
                if (_reads >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _readWaiters.Add((count, signal));
                return signal.Task;
            }
        }

        public Task<T?> GetAsync<T>(string key)
        {
            lock (_sync)
            {
                _reads++;
                for (var i = _readWaiters.Count - 1; i >= 0; i--)
                {
                    if (_reads >= _readWaiters[i].Target)
                    {
                        _readWaiters[i].Signal.TrySetResult();
                        _readWaiters.RemoveAt(i);
                    }
                }
            }

            return Task.FromResult(_values.TryGetValue(key, out var stored) ? (T?)stored : default);
        }

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task<T?> GetOrLoadAsync<T>(string key, Func<Task<T>> loadFn, TimeSpan? expiration = null) =>
            throw new NotSupportedException();

        public Task<T?> GetWithSlidingExpirationAsync<T>(string key, TimeSpan slidingExpiration) =>
            throw new NotSupportedException();

        public Task<T?> GetOrLoadWithSlidingExpirationAsync<T>(string key, Func<Task<T>> loadFn, TimeSpan slidingExpiration) =>
            throw new NotSupportedException();

        public Task<T?> GetOrLoadWithEarlyExpirationAsync<T>(string key, Func<Task<T>> loadFn, TimeSpan expiration, double beta = 1.0) =>
            throw new NotSupportedException();

        public Task<CacheKeyMetadata?> GetKeyMetadataAsync(string key) => throw new NotSupportedException();

        public Task<T> WriteAsync<T>(string key, T value, Func<Task<T>> persistFn, TimeSpan? expiration = null) =>
            throw new NotSupportedException();

        public Task RemoveAsync(string key) => throw new NotSupportedException();

        public Task RemoveByPatternAsync(string pattern) => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string key) => throw new NotSupportedException();

        public Task<TimeSpan?> GetExpirationAsync(string key) => throw new NotSupportedException();

        public Task<IEnumerable<string>> GetKeysByPatternAsync(string pattern) => throw new NotSupportedException();

        public Task<Dictionary<string, T?>> GetManyAsync<T>(IEnumerable<string> keys) => throw new NotSupportedException();

        public Task<bool> AcquireLockAsync(string lockKey, string lockValue, TimeSpan duration) => throw new NotSupportedException();

        public Task<bool> ReleaseLockAsync(string lockKey, string lockValue) => throw new NotSupportedException();

        public Task<bool> RenewLockAsync(string lockKey, string lockValue, TimeSpan newDuration) => throw new NotSupportedException();

        public Task FlushAsync() => throw new NotSupportedException();

        public Task<CacheStatistics> GetStatisticsAsync() => throw new NotSupportedException();

        public ValueTask SetPolicyAsync(CachePolicy policy) => throw new NotSupportedException();

        public ValueTask<CachePolicy?> GetPolicyAsync(string key) => throw new NotSupportedException();
    }
}
