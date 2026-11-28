namespace Kairo.Internal;

/// <summary>A snapshot of a server's heartbeats, for <see cref="KairoHealthCheck"/>.</summary>
/// <param name="IsRunning">True while the server's heartbeat loop runs.</param>
/// <param name="LastSuccessAt">When a heartbeat last reached the storage.</param>
/// <param name="LastAttemptAt">When a heartbeat was last tried.</param>
/// <param name="LastError">Why the latest heartbeat failed; <see langword="null"/> when it succeeded.</param>
internal sealed record HeartbeatStatus(
    bool IsRunning,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastAttemptAt,
    Exception? LastError)
{
    public static readonly HeartbeatStatus NotRunning = new HeartbeatStatus(false, null, null, null);
}
