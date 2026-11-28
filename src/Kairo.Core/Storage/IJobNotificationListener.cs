namespace Kairo.Storage;

/// <summary>
/// Lets a storage provider wake idle workers when another process creates a due job,
/// for example through PostgreSQL LISTEN/NOTIFY. Without a listener, workers find such
/// jobs on their next poll.
/// </summary>
/// <remarks>
/// The server runs every registered listener in the background while it fetches jobs.
/// </remarks>
public interface IJobNotificationListener
{
    /// <summary>
    /// Listens until <paramref name="cancellationToken"/> is cancelled, and calls
    /// <paramref name="onJobAvailable"/> whenever a due job may be waiting. The listener
    /// handles its own connection errors and reconnects.
    /// </summary>
    Task ListenAsync(Action onJobAvailable, CancellationToken cancellationToken);
}
