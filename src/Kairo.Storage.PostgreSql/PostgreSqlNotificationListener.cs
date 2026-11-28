using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kairo.Storage.PostgreSql;

/// <summary>
/// Keeps one connection that LISTENs on Kairo's channel, and wakes the workers on every NOTIFY,
/// which PostgreSQL sends when a transaction that enqueued a job commits.
/// </summary>
internal sealed partial class PostgreSqlNotificationListener : IJobNotificationListener
{
    private static readonly TimeSpan s_reconnectDelay = TimeSpan.FromSeconds(5);

    // How long to wait for a notification before checking that the connection is still alive.
    private static readonly TimeSpan s_keepAliveInterval = TimeSpan.FromSeconds(30);

    private readonly PostgreSqlJobStorage _storage;
    private readonly ILogger<PostgreSqlNotificationListener> _logger;

    public PostgreSqlNotificationListener(PostgreSqlJobStorage storage, ILogger<PostgreSqlNotificationListener> logger)
    {
        _storage = storage;
        _logger = logger;
    }

    public async Task ListenAsync(Action onJobAvailable, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ListenUntilDisconnectedAsync(onJobAvailable, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A lost connection is retried; workers keep polling meanwhile.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogConnectionLost(ex, s_reconnectDelay);
            }

            try
            {
                await Task.Delay(s_reconnectDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ListenUntilDisconnectedAsync(Action onJobAvailable, CancellationToken cancellationToken)
    {
        await _storage.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlConnection connection = await _storage.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        void OnNotification(object sender, NpgsqlNotificationEventArgs notification)
        {
            onJobAvailable();
        }

        connection.Notification += OnNotification;

        // The channel name comes from the validated schema name, so it is a safe identifier.
        await using (NpgsqlCommand listen = new NpgsqlCommand("listen " + _storage.NotificationChannel, connection))
        {
            await listen.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Jobs may have been enqueued while this connection was down.
        onJobAvailable();

        while (true)
        {
            bool notified = await connection.WaitAsync(s_keepAliveInterval, cancellationToken).ConfigureAwait(false);
            if (!notified)
            {
                await CheckConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Throws when the connection is broken, so the listener reconnects.</summary>
    private static async Task CheckConnectionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand ping = new NpgsqlCommand("select 1", connection);
        await ping.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(LogLevel.Warning, "The PostgreSQL notification connection was lost; reconnecting in {Delay}. Workers poll meanwhile.")]
    private partial void LogConnectionLost(Exception exception, TimeSpan delay);
}
