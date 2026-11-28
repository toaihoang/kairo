using StackExchange.Redis;
using Testcontainers.Redis;

namespace Kairo.Storage.Redis.Tests;

/// <summary>One Redis container, and one connection, for all tests in the group; each storage gets its own prefix.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private readonly RedisContainer _container = new RedisBuilder("redis:7-alpine").Build();
    private ConnectionMultiplexer? _multiplexer;

    public string ConnectionString => _container.GetConnectionString();

    public IConnectionMultiplexer Multiplexer => _multiplexer ?? throw new InvalidOperationException("The container has not started.");

    public static string NewPrefix()
    {
        return "kairo-test-" + Guid.NewGuid().ToString("N");
    }

    public RedisJobStorage CreateStorage(string? prefix = null)
    {
        return new RedisJobStorage(new RedisStorageOptions { Multiplexer = Multiplexer, Prefix = prefix ?? NewPrefix() });
    }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _multiplexer = await ConnectionMultiplexer.ConnectAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        if (_multiplexer is not null)
        {
            await _multiplexer.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}

/// <summary>The tests that share one <see cref="RedisFixture"/>.</summary>
[CollectionDefinition(Name)]
public sealed class SharedRedis : ICollectionFixture<RedisFixture>
{
    public const string Name = "Redis";
}
