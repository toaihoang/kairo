# Kairo chaos test

Several Kairo servers share one storage while servers are killed at random. Afterwards the test checks that Kairo kept its promises. Docker must run: PostgreSQL, SQL Server and Redis start in containers (Testcontainers) and are removed afterwards.

```bash
cd chaos/Kairo.Chaos

# All three storages: 3 servers, 2000 jobs, 10 batches of 20 jobs, 60 seconds of chaos each.
dotnet run -c Release

# One storage, longer, with more servers:
dotnet run -c Release -- Redis --seconds 300 --jobs 10000 --batches 50 --servers 5
```

The exit code is 0 when every storage passed, 1 when one failed. A failed run keeps its run logs and prints where they are.

## What happens
1. The test starts the database and `--servers` worker processes. Each worker is a full Kairo server with these settings:
   - a heartbeat every second;
   - a server without a heartbeat for 4 seconds counts as dead;
   - a recurring job `tick` that runs every second (`OnMisfire(Misfire.FireAll)`).
2. It enqueues jobs numbered 1 to `--jobs`, spread over the first two thirds of the chaos. Each job takes 20 to 300 ms. In the same time it starts `--batches` batches of 20 such jobs, each with a continuation.
3. Every 2 to 5 seconds it **kills** a server (`Process.Kill`, as in a crash: the server cannot give its jobs back), and starts a new one 0.5 to 3 seconds later. Every third kill targets the leader, so recurring scheduling has to move to another server.
4. When the chaos is over, it waits until every job is finished, then stops the servers.

Each worker writes every run it finished to its own log file. A line cut off by a kill is ignored.

## What is checked
| Promise | Check |
|---|---|
| No job is lost (at-least-once) | Every number 1 to N has a finished run, and the storage has N succeeded jobs, none dead-lettered. |
| A job is created once | Each number ran under one job id only. |
| Each recurring occurrence runs | Every second from 10 s after the start to the end of the chaos has a run of `tick`. The first 10 s are for electing the first leader. |
| An occurrence is created once, even when the leader changes | Each occurrence ran under one job id only. |
| A batch completes once, with every job | Each batch is completed in storage with 20 of 20 jobs succeeded, and its continuation ran under one job id only. |
| Servers do not crash by themselves | No worker stopped unless the test killed it. |

Running a job again after its server died is allowed, since delivery is at-least-once. The test counts it instead of failing:

- **Jobs recovered:** jobs that finished on a later attempt, because a kill stopped an earlier run. These show that the kills hit running jobs.
- **Runs repeated:** a job that finished its work, but whose server died before the success was stored. This is why handlers must be idempotent.

## Results (2026-12-02)
Defaults (3 servers, 2000 jobs, 10 batches, 60 s per storage) on the PC of [the benchmarks](../benchmarks/README.md):

| Storage | Kills (leader) | Jobs recovered | Runs repeated | Recurring checked | Missed | Batches completed | Result |
|---|---:|---:|---:|---:|---:|---:|---|
| PostgreSQL | 12 (6) | 24 | 1 | 54 | 0 | 10/10 | PASS |
| SQL Server | 12 (4) | 17 | 0 | 51 | 0 | 10/10 | PASS |
| Redis | 11 (4) | 19 | 0 | 55 | 0 | 10/10 | PASS |

To confirm that the test can fail, it was also run with `DefaultMaxAttempts = 1`. Jobs that a kill interrupted were then dead-lettered, and the run failed on four checks: jobs that never finished, the succeeded count, dead-lettered jobs, and missed occurrences.
