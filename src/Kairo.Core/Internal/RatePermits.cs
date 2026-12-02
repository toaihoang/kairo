using Kairo.Storage;

namespace Kairo.Internal;

/// <summary>
/// Enforces rate limits with storage locks (see <see cref="RateLimit"/>). A permit is never released: it expires
/// after <see cref="RateLimit.PermitDuration"/>, which is what spaces the starts out, on all servers together.
/// </summary>
internal sealed class RatePermits
{
    private readonly IJobStorage _storage;
    private readonly TimeProvider _timeProvider;

    public RatePermits(IJobStorage storage, TimeProvider timeProvider)
    {
        _storage = storage;
        _timeProvider = timeProvider;
    }

    /// <summary>Takes a free permit of <paramref name="key"/> for the run and returns true, or returns false when all are taken.</summary>
    public async Task<bool> TryAcquireAsync(JobRecord job, RateLimit limit, string key, CancellationToken cancellationToken)
    {
        // Unique per run, so a second run of the same job never extends the first run's permit.
        string owner = "job:" + job.Id + ":" + job.Attempt;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = now + limit.PermitDuration;

        for (int permit = 0; permit < limit.Burst; permit++)
        {
            string lockName = KairoLocks.RatePermit(job.Name, key, permit);
            bool acquired = await _storage.TryAcquireLockAsync(lockName, owner, now, expiresAt, cancellationToken).ConfigureAwait(false);
            if (acquired)
            {
                return true;
            }
        }

        return false;
    }
}
