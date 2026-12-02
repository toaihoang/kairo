using System.Collections.Concurrent;
using Kairo.Storage;

namespace Kairo.Internal;

/// <summary>
/// Enforces concurrency limits with storage locks. A limit of N has N slots, each a named lock; a job runs only
/// while it holds one. The locks expire like leases, so the slot of a crashed worker frees itself, and the lease
/// renewer extends the slots of running jobs together with their leases.
/// </summary>
internal sealed class ConcurrencySlots
{
    private readonly IJobStorage _storage;
    private readonly KairoServerContext _server;
    private readonly TimeProvider _timeProvider;

    // The slot each running job of this server holds, by job id.
    private readonly ConcurrentDictionary<string, HeldSlot> _heldSlots = new ConcurrentDictionary<string, HeldSlot>(StringComparer.Ordinal);

    public ConcurrencySlots(IJobStorage storage, KairoServerContext server, TimeProvider timeProvider)
    {
        _storage = storage;
        _server = server;
        _timeProvider = timeProvider;
    }

    /// <summary>The job ids that hold a slot on this server.</summary>
    public ICollection<string> JobIds => _heldSlots.Keys;

    /// <summary>
    /// Takes a free slot of <paramref name="key"/> for the job and returns true, or returns false when all
    /// <see cref="ConcurrencyLimit.MaxConcurrent"/> slots are held by other running jobs.
    /// </summary>
    public async Task<bool> TryAcquireAsync(JobRecord job, ConcurrencyLimit limit, string key, CancellationToken cancellationToken)
    {
        // Unique per run: a job that another worker takes over after a lost lease has a higher attempt number.
        string owner = "job:" + job.Id + ":" + job.Attempt;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = now + _server.Options.LeaseDuration;

        for (int slot = 0; slot < limit.MaxConcurrent; slot++)
        {
            string lockName = KairoLocks.ConcurrencySlot(job.Name, key, slot);
            bool acquired = await _storage.TryAcquireLockAsync(lockName, owner, now, expiresAt, cancellationToken).ConfigureAwait(false);
            if (acquired)
            {
                _heldSlots[job.Id] = new HeldSlot(lockName, owner);
                return true;
            }
        }

        return false;
    }

    /// <summary>Frees the job's slot, if it holds one.</summary>
    public async Task ReleaseAsync(string jobId)
    {
        if (!_heldSlots.TryRemove(jobId, out HeldSlot? slot))
        {
            return;
        }

        // Not cancellable: a slot left held would block other jobs until it expires.
        await _storage.ReleaseLockAsync(slot.LockName, slot.Owner, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Extends the slots of the given jobs until <paramref name="expiresAt"/>, and returns the ids of the jobs
    /// whose slot was taken by another job (it had expired), so they can be stopped.
    /// </summary>
    public async Task<List<string>> RenewAsync(IReadOnlyCollection<string> jobIds, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        List<string> lostJobIds = new List<string>();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        foreach (string jobId in jobIds)
        {
            if (!_heldSlots.TryGetValue(jobId, out HeldSlot? slot))
            {
                continue;
            }

            // Taking a lock that the same owner holds extends it.
            bool renewed = await _storage.TryAcquireLockAsync(slot.LockName, slot.Owner, now, expiresAt, cancellationToken).ConfigureAwait(false);
            if (!renewed)
            {
                lostJobIds.Add(jobId);
            }
        }

        return lostJobIds;
    }

    private sealed record HeldSlot(string LockName, string Owner);
}
