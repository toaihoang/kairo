namespace Kairo.Storage;

/// <summary>
/// A running Kairo server, as stored in the server registry. Each server saves its record on
/// every heartbeat; the leader removes servers whose heartbeat is too old.
/// </summary>
public sealed record ServerRecord
{
    /// <summary>The server's lease owner id: the same value its workers write into job leases.</summary>
    public required string Id { get; init; }

    /// <summary>The configured <see cref="KairoOptions.ServerName"/>.</summary>
    public required string Name { get; init; }

    /// <summary>The application the server belongs to; servers of one application share a leader.</summary>
    public required string ApplicationName { get; init; }

    /// <summary>The queues this server processes.</summary>
    public required IReadOnlyList<string> Queues { get; init; }

    /// <summary>The number of workers over all queues.</summary>
    public required int WorkerCount { get; init; }

    /// <summary>When the server started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When the server last sent a heartbeat.</summary>
    public required DateTimeOffset HeartbeatAt { get; init; }
}
