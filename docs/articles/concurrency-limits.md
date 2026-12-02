# Concurrency limits

Limit how many jobs of a type run at the same time, on all servers together:

```csharp
// A mutex: one nightly import at a time, however many are enqueued.
kairo.AddJob<ImportJob>(configure: options => options.LimitConcurrency(1));

// At most 2 syncs per customer at once; different customers run in parallel.
kairo.AddJob<SyncJob, SyncRequest>(configure: options =>
    options.LimitConcurrency<SyncRequest>(request => request.CustomerId, maxConcurrent: 2));
```

## How it works
- **Slots.** A limit of N has N slots, and a running job holds one. Each slot is a lock in the storage, named `concurrency:{job}:{key}:{slot}`, so the limit holds across servers. Keys longer than 64 characters are replaced by their SHA-256 in the name.
- **No free slot.** The job goes back to `Scheduled` and tries again after `ConcurrencyRetryDelay` (5 seconds). The wait does not use an attempt.
- **Crashes.** A slot expires like a lease (`LeaseDuration`), and the lease renewer extends the slots of running jobs. The slot of a crashed worker frees itself.
- **The key comes from the payload,** computed in code from the job's own payload type, so every server must register the job the same way. A key selector for another payload type fails at startup.

## Trade-offs
Jobs that find every slot taken are picked up and put back every `ConcurrencyRetryDelay` until a slot frees. Under heavy contention that adds storage traffic and history entries; raise the delay for long-running jobs.
