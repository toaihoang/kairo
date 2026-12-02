# Running several servers

Servers that share one storage coordinate through it; there is nothing else to set up.

- **Each job runs on one server at a time.** A worker owns a job through a lease, which it renews while the job runs (every third of `LeaseDuration`, 5 minutes).
- **Every server sends a heartbeat** every `HeartbeatInterval` (15 seconds) to the server registry.
- **One leader per application** schedules the recurring jobs and cleans up. Leadership is a lock in the storage, renewed with every heartbeat. A leader that stops gives it up at once; one that crashes is replaced after `ServerTimeout` (1 minute).
- **Dead servers are cleaned up by the leader:** a server without a heartbeat for `ServerTimeout` is removed, and the jobs it was running go to other servers at once instead of after their lease.

```json
{
  "Kairo": {
    "HeartbeatInterval": "00:00:15",
    "ServerTimeout": "00:01:00",
    "ApplicationName": "shop",
    "Queues": { "default": { "WorkerCount": 20 }, "emails": { "WorkerCount": 5 } }
  }
}
```

- **Applications.** The application name defaults to the host's application name. Several applications can share one storage; each elects its own leader and schedules only its own recurring jobs.
- **Rolling deploys.** An old leader schedules only the recurring jobs it knows; a new one starts when a server of the new version leads.
- **Leadership is an optimization, not the safety net.** Each recurring tick is a compare-and-set in the storage, so even two servers that briefly both lead never create an occurrence twice.
- **Keep the clocks in sync (NTP):** leases, heartbeats and leadership compare times written by different servers.

## Tested by killing servers
The repository's [chaos test](https://github.com/toaihoang/kairo/tree/main/chaos) runs 3 servers on one storage. Every 2 to 5 seconds it kills one of them with a hard process kill, and every third kill hits the leader. Meanwhile it enqueues 2000 jobs and runs a recurring job every second. Afterwards it checks that:

- every job finished and is Succeeded, none dead-lettered;
- every recurring occurrence ran, and each one was created as exactly one job, even across leader changes;
- every batch completed with all its jobs succeeded, and its continuation was created once;
- no server stopped by itself.

PostgreSQL, SQL Server and Redis all pass. In each run, 14 to 29 jobs were interrupted by a kill and finished on another server.

## Shutdown
On shutdown a server stops taking jobs, waits up to `ShutdownTimeout` (20 seconds) for its running jobs, then cancels the rest and gives them back to their queue without counting the attempt.

## Retention
Finished jobs are deleted with their history once they are older than their retention:

| Option | Default |
|---|---|
| `SucceededJobRetention` | 1 day |
| `CancelledJobRetention` | 1 day |
| `DeadLetteredJobRetention` | 30 days |

- Set an option to `null` in code to keep those jobs forever.
- The leader deletes them every `CleanupInterval` (5 minutes), in batches of 1,000.
- Once a job is deleted, its idempotency key can create a new job, and continuations of it cannot be created.
