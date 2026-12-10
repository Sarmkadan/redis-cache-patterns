#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using RedisCachePatterns.Infrastructure.Cache;
using StackExchange.Redis;
using Xunit;

namespace RedisCachePatterns.Tests.Infrastructure.Cache;

/// <summary>
/// Verifies that <see cref="RedisClusterConnection"/> creates its multiplexer once and never replaces it,
/// so that concurrent callers do not leak multiplexers (each holds sockets and threads).
/// </summary>
public class RedisClusterConnectionTests
{
    private readonly Mock<ILogger<RedisClusterConnection>> _logger = new();

    private static RedisCachePatterns.Configuration.ClusterConfiguration CreateConfig() =>
        new() { Endpoints = ["localhost:7000"] };

    [Fact]
    public async Task GetConnection_WhenCalledConcurrently_CreatesMultiplexerOnce()
    {
        var factoryCalls = 0;
        IConnectionMultiplexer Factory(ConfigurationOptions _)
        {
            Interlocked.Increment(ref factoryCalls);
            Thread.Sleep(20); // widen the race window
            return new Mock<IConnectionMultiplexer>().Object;
        }

        var sut = new RedisClusterConnection(CreateConfig(), _logger.Object, Factory);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 32).Select(_ => Task.Run(() => sut.GetConnection())));

        factoryCalls.Should().Be(1);
        results.Should().OnlyContain(r => ReferenceEquals(r, results[0]));
    }

    [Fact]
    public void GetConnection_WhenMultiplexerReportsDisconnected_ReusesExistingMultiplexer()
    {
        var factoryCalls = 0;
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.IsConnected).Returns(false);

        IConnectionMultiplexer Factory(ConfigurationOptions _)
        {
            Interlocked.Increment(ref factoryCalls);
            return multiplexer.Object;
        }

        var sut = new RedisClusterConnection(CreateConfig(), _logger.Object, Factory);

        var first = sut.GetConnection();
        var second = sut.GetConnection();

        factoryCalls.Should().Be(1);
        second.Should().BeSameAs(first);
    }
}
