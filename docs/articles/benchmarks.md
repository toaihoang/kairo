# Benchmarks

The benchmarks live in the repository's `benchmarks/` folder; [its README](https://github.com/toaihoang/kairo/tree/main/benchmarks) has the full results and how to run them. They need Docker, because the databases run in containers.

## Kairo on each storage
2000 jobs that do nothing, run by a server with 20 workers (Intel Core i5-14400, databases in Docker Desktop on the same PC):

| Storage | Run (jobs/s) |
|---|---:|
| In-memory | 82,029 |
| JSON file | 6,693 |
| Redis | 4,666 |
| PostgreSQL | 1,612 |
| SQL Server | 1,004 |

## Kairo, Hangfire and Quartz.NET
The same batch on the same PostgreSQL 17 container, 20 workers each:

| Library | Run (jobs/s) |
|---|---:|
| Kairo | 1,502 – 1,534 |
| Hangfire 1.8 + Hangfire.PostgreSql | 356 – 377 |
| Quartz.NET 4.9 (ADO.NET job store) | 166 – 177 |

Kairo takes many jobs per query and creates a job in one statement; Hangfire writes several rows per job and fetches one job per worker; Quartz.NET serializes trigger acquisition with a lock row, which suits time-based schedules more than queue throughput. TickerQ 10 and later need a license to run jobs, so they were not measured.

These numbers measure scheduling overhead with jobs that do nothing. With real work, the work dominates.
