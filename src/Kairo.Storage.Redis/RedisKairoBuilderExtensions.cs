using Kairo.Storage;
using Kairo.Storage.Redis;
using Kairo.Storage.Redis.Internal;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kairo;

/// <summary>Registers the Redis storage.</summary>
public static class RedisKairoBuilderExtensions
{
    /// <summary>Stores jobs in Redis, connecting with a StackExchange.Redis configuration string such as "localhost:6379".</summary>
    public static KairoBuilder UseRedisStorage(
        this KairoBuilder builder,
        string connectionString,
        Action<RedisStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return UseRedisStorage(builder, new RedisStorageOptions { ConnectionString = connectionString }, configure);
    }

    /// <summary>Stores jobs in Redis through a connection that the app owns and disposes.</summary>
    public static KairoBuilder UseRedisStorage(
        this KairoBuilder builder,
        IConnectionMultiplexer multiplexer,
        Action<RedisStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(multiplexer);

        return UseRedisStorage(builder, new RedisStorageOptions { Multiplexer = multiplexer }, configure);
    }

    private static KairoBuilder UseRedisStorage(KairoBuilder builder, RedisStorageOptions options, Action<RedisStorageOptions>? configure)
    {
        if (configure is not null)
        {
            configure(options);
        }

        // Fails here, at startup, when the options are wrong.
        options.Validate();

        builder.Services.AddSingleton(services => new RedisJobStorage(options));
        builder.UseStorage(services => services.GetRequiredService<RedisJobStorage>());

        if (options.UseNotifications)
        {
            builder.Services.AddSingleton<IJobNotificationListener>(services => new RedisNotificationListener(services.GetRequiredService<RedisJobStorage>()));
        }

        return builder;
    }
}
