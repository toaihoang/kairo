namespace Kairo;

/// <summary>
/// When a continuation runs, depending on how its parent job finished. A continuation whose
/// condition is not met is <see cref="JobState.Cancelled"/>, and so are the continuations that
/// wait for it to succeed.
/// </summary>
public enum ContinueWhen
{
    /// <summary>Runs when the parent job succeeded.</summary>
    Succeeded = 0,

    /// <summary>Runs when the parent job was dead-lettered, for example to clean up or alert.</summary>
    DeadLettered = 1,

    /// <summary>Runs whenever the parent job finished: succeeded, dead-lettered or cancelled.</summary>
    Finished = 2,
}
