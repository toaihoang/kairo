namespace Kairo.Storage;

/// <summary>
/// The result of <see cref="IJobStorage.RemoveDeadServersAsync"/>.
/// </summary>
/// <param name="ServerIds">The ids of the servers that were removed.</param>
/// <param name="ReleasedJobCount">How many processing jobs of those servers can now be taken by other workers.</param>
public sealed record DeadServerCleanup(IReadOnlyList<string> ServerIds, int ReleasedJobCount)
{
    /// <summary>No server was removed and no job released.</summary>
    public static readonly DeadServerCleanup None = new DeadServerCleanup(Array.Empty<string>(), 0);
}
