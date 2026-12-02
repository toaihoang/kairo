# How it works

This page explains the mechanisms behind Kairo's guarantees. You do not need it to use Kairo, but it shows why the guarantees hold, and where their limits are.

## The job life cycle
```mermaid
stateDiagram-v2
    [*] --> Enqueued: due now
    [*] --> Scheduled: due later
    [*] --> Awaiting: continuation
    Scheduled --> Enqueued: due time reached
    Awaiting --> Enqueued: parent finished as required
    Awaiting --> Cancelled: condition not met
    Enqueued --> Processing: a worker takes it (lease)
    Processing --> Succeeded
    Processing --> Scheduled: failed, retry later
    Processing --> DeadLettered: failed, no retry left
    Processing --> Enqueued: shutdown, or lease expired
    Succeeded --> [*]
    DeadLettered --> Enqueued: requeue
    Cancelled --> Enqueued: requeue
```

Every change of state is one atomic operation in the storage, and each one is written to the job's history.

## Leases: one owner at a time
A worker does not "lock" a job forever; it **leases** it until a time in the future (`LeaseDuration`, 5 minutes):

1. **Taking jobs.** A worker asks the storage for up to N due jobs, where N is its number of free worker slots. The storage moves them to `Processing` and writes the worker's id and the lease's end on each, in the same atomic step. On PostgreSQL that step is a `FOR UPDATE SKIP LOCKED` query: rows that another worker is taking right now are skipped, not waited for, so two workers never get the same job and never block each other.
2. **Renewing.** While jobs run, the lease renewer extends their leases every third of `LeaseDuration`.
3. **Finishing.** The result (success, retry or dead letter) is written only if the worker still owns the job. If it lost the lease, the write changes nothing.
4. **Recovering.** If a worker crashes, its leases are not renewed. Once a lease ends, any worker can take the job again; the attempt counter goes up, so a job that crashes its worker every time is dead-lettered eventually. The leader shortens this: when a server misses its heartbeats for `ServerTimeout`, the leader ends that server's leases at once.

This is why delivery is **at-least-once**: a job whose worker died after doing the work but before recording it runs again. Exactly-once is not possible without the job's own cooperation, which is why jobs should be idempotent.

## Waking workers
An idle worker polls the storage every `PollInterval` (1 second). Jobs created in the same process wake it at once through an in-process signal. PostgreSQL (`LISTEN/NOTIFY`) and Redis (pub/sub) also wake the workers of other servers; PostgreSQL sends the notification only when the transaction that created the job commits, so a worker is never woken for a job it cannot see yet.

## Recurring jobs: compare-and-set
Recurring jobs are stored with their next run time. On each tick the scheduler:

1. reads the recurring jobs whose next run time has passed,
2. works out the due occurrences (cron, time zone, calendars, misfire policy),
3. asks the storage, in one atomic step: *if the next run time is still X, create these jobs and set it to Y*.

If another server advanced it first, step 3 changes nothing. Each occurrence's job also has the idempotency key `recurring:{name}:{occurrence}`, so it can be created only once. Only the leader ticks, but correctness does not depend on that: two servers that briefly both lead still never create an occurrence twice.

## The leader
Leadership is a named lock in the storage with an expiry, taken with the same compare-and-set as everything else and renewed with each heartbeat. The leader runs the recurring scheduler and the cleanup of dead servers and old jobs. If it crashes, its lock expires and another server takes over.

## Continuations
A continuation is stored in `Awaiting` with its parent's id. Creating it and finishing the parent are atomic with each other: on PostgreSQL the continuation's transaction locks the parent's row, so either the parent is still running (and will resolve the continuation when it finishes) or it has finished (and the continuation is resolved at once). A continuation is never left waiting for a parent that already finished.

## Concurrency limits
A limit of N is N named locks in the storage, the slots. Before running, a job tries the slots in turn and takes the first free one; if none is free, it goes back to `Scheduled` without using an attempt. Slots expire like leases and are renewed with them, so a crashed worker's slot frees itself.

## Storage is the single source of truth
Servers never talk to each other. Everything they agree on (who owns a job, who leads, which occurrences exist, which slots are taken) is decided by atomic operations in the storage. That is why a storage provider must pass the conformance tests: they check exactly these operations, including many workers taking jobs at the same time.
