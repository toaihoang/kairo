# Kairo benchmarks

Two measurements of what Kairo and each storage cost per job. Docker must run: PostgreSQL, SQL Server and Redis start in containers (Testcontainers) and are removed afterwards.

```bash
cd benchmarks/Kairo.Benchmarks

# End to end: a real server with 20 workers runs 2000 jobs that do nothing.
dotnet run -c Release -- throughput 2000

# One storage, or several:
dotnet run -c Release -- throughput 2000 PostgreSql Redis

# The storage operations, with BenchmarkDotNet (results in BenchmarkDotNet.Artifacts/, not committed).
dotnet run -c Release -- --filter "*StorageBenchmarks*"
```

## Results (2026-12-02)

Intel Core i5-14400 (16 logical cores), Windows 11, .NET 10.0.15. The databases run in Docker Desktop (WSL 2) on the same PC, so every round trip crosses the WSL network: compare storages with each other, not with numbers from a Linux server.

### Throughput: 2000 jobs, 20 workers

| Storage | Enqueue (jobs/s) | Run (jobs/s) | Total time |
|---|---:|---:|---:|
| InMemory | 154,223 | 82,029 | 0.02 s |
| JsonFile | 7,232 | 6,693 | 0.30 s |
| Redis | 5,699 | 4,666 | 0.43 s |
| PostgreSQL | 1,944 | 1,612 | 1.24 s |
| SQL Server | 1,355 | 1,004 | 1.99 s |

- **Enqueue:** jobs created per second by 8 tasks calling `IJobClient.EnqueueAsync`.
- **Run:** jobs created *and* run per second, from the first enqueue to the last job's end.

### Storage operations (BenchmarkDotNet, ShortRun)

| Operation | InMemory | JsonFile | Redis | PostgreSQL | SQL Server |
|---|---:|---:|---:|---:|---:|
| Enqueue | 4.8 µs | 344 µs | 604 µs | 1.5 ms | 4.7 ms |
| Create, take and finish one job | 6.1 µs | 922 µs | 2.4 ms | 5.3 ms | 10.9 ms |

ShortRun is 3 iterations, so the error margins are wide (see the BenchmarkDotNet report); the order of the storages is what the numbers show reliably.

## Reading the numbers
- **The database round trip dominates.** One job's life is 3 storage calls (create, acquire, finish), and the database storages spend almost all their time in them. Kairo's own work is what InMemory shows: a few microseconds.
- **Workers in parallel hide the latency.** SQL Server takes 10.9 ms for one job's 3 calls, yet runs 1,004 jobs per second end to end, because 20 workers wait on the database at the same time.
- **SQL Server** writes history with `OUTPUT ... INTO` and avoids table variables and table-valued parameters on the hot path: at a few hundred jobs per second, creating those objects in tempdb made tempdb's metadata latch the bottleneck (see migration `0002_history_without_foreign_key.sql`).
- **JsonFile** is fast because it writes one local file; it supports one server only.
