#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Text.Json;
using FluentAssertions;
using Moq;
using RedisCachePatterns.Services;
using Xunit;

namespace RedisCachePatterns.Tests.Services;

/// <summary>
/// Unit tests for <see cref="NegativeCacheService"/>.
/// </summary>
public class NegativeCacheServiceTests
{
    private const string Key = "product:42";

    private readonly Mock<ICacheService> _mockCache = new();
    private readonly TimeSpan _negativeTtl = TimeSpan.FromSeconds(30);
    private readonly NegativeCacheService _sut;

    /// <summary>
    /// Initializes the service under test with a mocked cache and a known negative TTL.
    /// </summary>
    public NegativeCacheServiceTests()
    {
        _sut = new NegativeCacheService(_mockCache.Object, _negativeTtl);
    }

    /// <summary>
    /// Verifies that a positive hit reads the entry once, returns the deserialized value and loads nothing.
    /// </summary>
    [Fact]
    public async Task GetOrLoadWithNegativeCachingAsync_WhenPositiveHit_ReadsCacheOnceAndReturnsValue()
    {
        var stored = new TestItem { Id = 42, Name = "Widget" };
        _mockCache.Setup(c => c.GetAsync<JsonElement?>(Key))
            .ReturnsAsync(JsonSerializer.SerializeToElement(stored));
        var loaderCalled = false;

        var result = await _sut.GetOrLoadWithNegativeCachingAsync<TestItem>(Key, () =>
        {
            loaderCalled = true;
            return Task.FromResult<TestItem?>(null);
        });

        result.Should().NotBeNull();
        result!.Id.Should().Be(42);
        result.Name.Should().Be("Widget");
        loaderCalled.Should().BeFalse();
        _mockCache.Verify(c => c.GetAsync<It.IsAnyType>(It.IsAny<string>()), Times.Once);
        _sut.NegativeHits.Should().Be(0);
    }

    /// <summary>
    /// Verifies that a null loader result is stored as the negative sentinel with the configured negative TTL.
    /// </summary>
    [Fact]
    public async Task GetOrLoadWithNegativeCachingAsync_WhenLoaderReturnsNull_StoresSentinelWithNegativeTtl()
    {
        _mockCache.Setup(c => c.GetAsync<JsonElement?>(Key)).ReturnsAsync((JsonElement?)null);

        var result = await _sut.GetOrLoadWithNegativeCachingAsync<TestItem>(Key, () => Task.FromResult<TestItem?>(null));

        result.Should().BeNull();
        _mockCache.Verify(c => c.SetAsync(Key, NegativeCacheService.NegativeSentinel, _negativeTtl), Times.Once);
    }

    /// <summary>
    /// Verifies that a cached sentinel short-circuits the loader and increments the negative-hit counter.
    /// </summary>
    [Fact]
    public async Task GetOrLoadWithNegativeCachingAsync_WhenSentinelCached_IncrementsNegativeHits()
    {
        _mockCache.Setup(c => c.GetAsync<JsonElement?>(Key))
            .ReturnsAsync(JsonSerializer.SerializeToElement(NegativeCacheService.NegativeSentinel));
        var loaderCalled = false;

        var result = await _sut.GetOrLoadWithNegativeCachingAsync<TestItem>(Key, () =>
        {
            loaderCalled = true;
            return Task.FromResult<TestItem?>(new TestItem());
        });

        result.Should().BeNull();
        loaderCalled.Should().BeFalse();
        _sut.NegativeHits.Should().Be(1);
        _mockCache.Invocations.Should().NotContain(i => i.Method.Name == nameof(ICacheService.SetAsync));
    }

    /// <summary>
    /// Verifies that IsNegativelyCachedAsync reports true only for the sentinel and not for a positive entry.
    /// </summary>
    [Fact]
    public async Task IsNegativelyCachedAsync_WhenPositiveEntryCached_ReturnsFalse()
    {
        _mockCache.Setup(c => c.GetAsync<JsonElement?>(Key))
            .ReturnsAsync(JsonSerializer.SerializeToElement(new TestItem { Id = 1 }));

        var isNegative = await _sut.IsNegativelyCachedAsync(Key);

        isNegative.Should().BeFalse();
    }

    /// <summary>
    /// Simple reference-type payload used as the cached value.
    /// </summary>
    private sealed class TestItem
    {
        /// <summary>Identifier of the item.</summary>
        public int Id { get; set; }

        /// <summary>Display name of the item.</summary>
        public string? Name { get; set; }
    }
}
