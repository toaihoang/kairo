using System.Text.RegularExpressions;
using StackExchange.Redis;

namespace Kairo.Storage.Redis;

/// <summary>Settings of the Redis storage.</summary>
public sealed partial class RedisStorageOptions
{
    /// <summary>The key prefix used unless <see cref="Prefix"/> is set: "kairo".</summary>
    public const string DefaultPrefix = "kairo";

    /// <summary>The StackExchange.Redis configuration string, such as "localhost:6379". Ignored when <see cref="Multiplexer"/> is set.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>A connection owned by the app. Kairo uses it but does not dispose it.</summary>
    public IConnectionMultiplexer? Multiplexer { get; set; }

    /// <summary>
    /// The prefix of every key, as a hash tag: the keys are "{kairo}:job:...", so they all live in one slot
    /// of a Redis Cluster. Letters, digits and "_.-", at most 100 characters.
    /// </summary>
    public string Prefix { get; set; } = DefaultPrefix;

    /// <summary>The Redis database; -1 uses the connection's default.</summary>
    public int Database { get; set; } = -1;

    /// <summary>Wakes idle workers of every server through pub/sub when a job is enqueued, instead of waiting for their poll.</summary>
    public bool UseNotifications { get; set; } = true;

    internal void Validate()
    {
        if (Multiplexer is null && string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new ArgumentException("Set either ConnectionString or Multiplexer for the Redis storage.");
        }

        // The prefix becomes a hash tag, so braces would break it.
        if (Prefix is null || !PrefixPattern().IsMatch(Prefix))
        {
            throw new ArgumentException($"Prefix '{Prefix}' is not valid. Use 1 to 100 letters, digits, '_', '.' or '-'.");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,100}$")]
    private static partial Regex PrefixPattern();
}
