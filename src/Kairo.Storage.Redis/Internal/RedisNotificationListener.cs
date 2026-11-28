using StackExchange.Redis;

namespace Kairo.Storage.Redis.Internal;

/// <summary>
/// Wakes the workers when a script publishes on the enqueued channel. StackExchange.Redis subscribes
/// again by itself after a lost connection, so this only subscribes once and waits.
/// </summary>
internal sealed class RedisNotificationListener : IJobNotificationListener
{
    private readonly RedisJobStorage _storage;

    public RedisNotificationListener(RedisJobStorage storage)
    {
        _storage = storage;
    }

    public async Task ListenAsync(Action onJobAvailable, CancellationToken cancellationToken)
    {
        ISubscriber subscriber = _storage.Multiplexer.GetSubscriber();
        RedisChannel channel = RedisChannel.Literal(_storage.Prefix + "enqueued");

        await subscriber.SubscribeAsync(channel, (messageChannel, message) => onJobAvailable()).ConfigureAwait(false);
        try
        {
            // Jobs may have been enqueued before the subscription started.
            onJobAvailable();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await subscriber.UnsubscribeAsync(channel).ConfigureAwait(false);
        }
    }
}
