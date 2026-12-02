# Concurrency and rate limits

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

## Rate limits
Limit how many jobs of a type start per period, on all servers together:

```csharp
// At most 100 calls a minute to the payment API: one start every 0.6 seconds.
kairo.AddJob<ChargeJob, Charge>(configure: options => options.LimitRate(100, TimeSpan.FromMinutes(1)));

// 10 a minute per customer, with up to 5 at once; different customers do not wait for each other.
kairo.AddJob<SyncJob, SyncRequest>(configure: options =>
    options.LimitRate<SyncRequest>(request => request.CustomerId, 10, TimeSpan.FromMinutes(1), burst: 5));
```

- **Spread out.** A limit of `count` per `per` starts one job every `per / count`. With `burst: N`, up to N can start at once; the next ones wait longer, so the average stays `count` per `per`.
- **Permits.** The limit has `burst` permits, locks named `rate:{job}:{key}:{permit}`. A starting run takes one for `burst * per / count` and never releases it: it expires, and that spaces the starts.
- **Waiting.** A job without a permit goes back to `Scheduled` until a permit has expired, plus up to one spacing at random, so the waiting jobs do not all return at once. The wait does not use an attempt.
- **Both limits.** The concurrency slot is taken first, then the permit; a job that gets no permit gives its slot back.
- **Starts, not completions.** Retries count as starts. A large backlog of a rate-limited job keeps coming back to check, which adds storage traffic: give such jobs a queue of their own with few workers.
