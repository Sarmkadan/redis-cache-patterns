#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.Extensions.Logging;
using RedisCachePatterns.Exceptions;
using StackExchange.Redis;

namespace RedisCachePatterns.Infrastructure.Cache;

/// <summary>
/// Manages Redis connection with retry logic and health checks
/// </summary>
public class RedisConnection : IRedisConnection
{
    private readonly object _connectionLock = new();
    private readonly Func<ConfigurationOptions, IConnectionMultiplexer> _connectionFactory;
    private volatile IConnectionMultiplexer? _connection;
    private readonly string _connectionString;
    private readonly ILogger<RedisConnection> _logger;
    private readonly ConfigurationOptions _configOptions;

    public RedisConnection(string connectionString, ILogger<RedisConnection> logger)
        : this(connectionString, logger, options => ConnectionMultiplexer.Connect(options))
    {
    }

    /// <summary>
    /// Initialises the connection with a custom multiplexer factory, used by tests to avoid a real Redis server.
    /// </summary>
    internal RedisConnection(
        string connectionString,
        ILogger<RedisConnection> logger,
        Func<ConfigurationOptions, IConnectionMultiplexer> connectionFactory)
    {
        _connectionString = connectionString ?? "localhost:6379";
        _logger = logger;
        _connectionFactory = connectionFactory;
        _configOptions = ConfigurationOptions.Parse(_connectionString);
        _configOptions.ConnectTimeout = 5000;
        _configOptions.SyncTimeout = 5000;
        _configOptions.AbortOnConnectFail = false;
    }

    /// <remarks>
    /// The multiplexer is created once, on first use, under a lock. It is never replaced because
    /// <see cref="IConnectionMultiplexer.IsConnected"/> is false: with <c>AbortOnConnectFail = false</c>
    /// the multiplexer reconnects on its own, and replacing it would leak the old one's sockets and threads.
    /// </remarks>
    public IConnectionMultiplexer GetConnection()
    {
        var existing = _connection;
        if (existing is not null)
        {
            return existing;
        }

        lock (_connectionLock)
        {
            if (_connection is not null)
            {
                return _connection;
            }

            try
            {
                var created = _connectionFactory(_configOptions);
                _connection = created;
                _logger.LogInformation("Redis connection established successfully");
                return created;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to establish Redis connection");
                throw new CacheConnectionException("Unable to connect to Redis", ex);
            }
        }
    }

    public IDatabase GetDatabase(int databaseId = 0)
    {
        var connection = GetConnection();
        if (databaseId < 0 || databaseId > 15)
        {
            throw new ArgumentException("Database ID must be between 0 and 15");
        }

        return connection.GetDatabase(databaseId);
    }

    public async Task<bool> IsConnectedAsync()
    {
        try
        {
            var connection = GetConnection();
            var server = connection.GetServer(connection.GetEndPoints().First());
            await server.PingAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task DisconnectAsync()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is not null)
        {
            await connection.CloseAsync();
            connection.Dispose();
            _logger.LogInformation("Redis connection closed");
        }
    }

    public string GetConnectionString() => _connectionString;
}
