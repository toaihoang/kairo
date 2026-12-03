# Changelog

All notable changes to Kairo. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added
- **Dashboard accounts:** `KairoDashboardOptions.Accounts` turns on a sign-in page, admin and viewer roles, and a Users page to manage accounts, kept in Kairo's storage (`IUserStorage`, implemented by every storage; PostgreSQL migration 0008, SQL Server migration 0004). PBKDF2 password hashes, lockout after 5 failed sign-ins, sessions signed with Data Protection that end when the account changes. The Aspire sample generates the first admin's password.
- **Dashboard redesign:** a sidebar with counts by state and queue, search by job or batch id, view tabs, an overview with a card per queue and its newest jobs by state, pages of their own for recurring jobs and servers, a collapsible sidebar, a light, dark or system theme (kept in cookies), and previous and next buttons on every list, 10 rows a page by default (`PageSize`, before 50). Still server-rendered, with no script.
- **Aspire sample:** `samples/Kairo.Samples.AppHost` runs the Minimal API sample on PostgreSQL (two servers) and Redis with .NET Aspire 17, and shows Kairo's traces, metrics and logs in the Aspire dashboard. The sample exports OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.
- **Rate limits:** `LimitRate(count, per, burst)` for a job type, or `LimitRate<TPayload>(key, count, per, burst)` per key, across all servers. Starts are spread evenly, with optional bursts; a job without a permit waits without using an attempt. Built on storage locks, so no storage change.
- **Batches:** `StartBatchAsync` stores a group of jobs at once, and `ContinueBatchWithAsync` runs a job after the whole batch has finished (when every job succeeded, when one failed, or always). Every storage counts finished jobs atomically; the dashboard shows batches with their progress. New `CompletedBatchRetention` (7 days).
- **Chaos test:** `chaos/Kairo.Chaos` kills servers at random while they share PostgreSQL, SQL Server or Redis, and checks that no job is lost and every recurring occurrence runs, created once. A weekly GitHub Actions workflow runs it. It also starts batches and checks that each completes once, with its continuation.

### Changed
- **`IJobStorage` has four new members** for batches (`CreateBatchAsync`, `GetBatchAsync`, `ListBatchesAsync`, `DeleteFinishedBatchesAsync`), and `CreateAsync`, `TransitionAsync` and `RequeueAsync` handle batches too. A storage provider written for 0.1.0 must add them; the conformance tests cover them.
- **Schema:** PostgreSQL migration 0007 and SQL Server migration 0003 add the batches table and two job columns. With `AutoMigrate` off, run `GenerateMigrationScript(schema, fromVersion)` from the version you have.

### Fixed
- **Dashboard:** a long error message in the job list was shortened with the text "2026" instead of an ellipsis.

## [0.1.0] - 2026-12-02

The first release.

### Added
- **Jobs:** fire-and-forget, delayed and recurring jobs (cron or a fluent schedule, with time zones and misfire policies), retries with backoff, timeouts, idempotency keys and a dead-letter state.
- **Continuations:** `ContinueWithAsync` runs a job after another one succeeded, was dead-lettered, or finished either way.
- **`[Job]` source generator:** registration without reflection, and the KAIRO001-006 analyzers. The libraries are trim- and Native AOT-compatible.
- **Storage:** in-memory, PostgreSQL (with `LISTEN/NOTIFY` and transactional enqueue), SQL Server 2014+ / Azure SQL, Redis (atomic Lua scripts, pub/sub wake-ups, Redis Cluster), and a JSON file with a journal for one process. Shared conformance tests (`Kairo.Storage.Testing`) cover every storage.
- **Several servers:** jobs are owned through leases; one leader per application schedules the recurring jobs, and removes dead servers so their jobs run elsewhere at once.
- **Retention:** finished jobs are deleted after one day (succeeded, cancelled) or 30 days (dead-lettered), by default.
- **Management:** requeue dead-lettered jobs; run, pause and resume recurring jobs.
- **Observability:** OpenTelemetry-ready traces and metrics (`ActivitySource` and `Meter` named "Kairo"), and `KairoHealthCheck`.
- **Dashboard:** `MapKairoDashboard()`, with job counts, the job list, job history, servers, recurring jobs and actions. Local requests only by default, no scripts, cross-site requests refused.
- **Testing:** `KairoTestHost` runs jobs on a fake clock.
- **Packages:** XML docs, SourceLink, symbol packages and tracked public APIs.
- **Calendars:** `JobCalendar` (dates, annual dates, weekdays, daily time ranges) and `IJobCalendar`; recurring jobs skip excluded times with `ExcludeCalendar`, seen in the schedule's time zone.
- **Concurrency limits:** `LimitConcurrency(n)` for a job type, or `LimitConcurrency<TPayload>(key, n)` per key, across all servers; a job without a free slot waits without using an attempt.
- **EF Core:** `Kairo.EntityFrameworkCore.PostgreSql` and `.SqlServer` add `migrationBuilder.CreateKairoSchema()` and `Database.EnlistKairoTransaction()`.
- **Migration scripts:** `GenerateMigrationScript(..., inTransaction: false)` for callers that already run a transaction, and `LatestSchemaVersion`.
- **Benchmarks:** storage operations and end-to-end throughput for every storage, and a comparison with Hangfire and Quartz.NET.
- **Documentation site:** a docfx guide and API reference, published to GitHub Pages.

### Changed
- **SQL Server:** taking and finishing jobs no longer create tempdb objects (table variables, table-valued parameters for one queue), which were the bottleneck at a few hundred jobs per second. History is written with `OUTPUT ... INTO`, so migration 0002 drops the history table's foreign key.

[Unreleased]: https://github.com/toaihoang/kairo/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/toaihoang/kairo/releases/tag/v0.1.0
