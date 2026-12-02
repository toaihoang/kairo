-- Kairo schema for SQL Server, version 3: batches of jobs.
-- {schema} is replaced with the configured schema name before the script runs; the script is one batch.
-- A batch counts its finished jobs; completed_at is set when the last one finishes.
-- The indexes on the new job columns are created through EXEC, so they compile after the columns exist.
-- Job state 6 = Awaiting.

create table [{schema}].[batches]
(
    id                  nvarchar(64)    collate Latin1_General_100_BIN2 not null,
    created_at          datetimeoffset(7) not null,
    job_count           int             not null,
    succeeded_count     int             not null constraint df_batches_succeeded_count default 0,
    failed_count        int             not null constraint df_batches_failed_count default 0,
    completed_at        datetimeoffset(7) null,
    constraint pk_batches primary key clustered (id)
);

-- Listing batches newest first, and completed batches past their retention.
create index ix_batches_created on [{schema}].[batches] (created_at desc, id desc);
create index ix_batches_completed on [{schema}].[batches] (completed_at)
    where completed_at is not null;

-- The jobs of a new batch, as one table-valued parameter: a batch is created far less often than a job.
create type [{schema}].[batch_job_list] as table
(
    id                  nvarchar(64)    collate Latin1_General_100_BIN2 not null primary key,
    name                nvarchar(200)   collate Latin1_General_100_BIN2 not null,
    queue               nvarchar(100)   collate Latin1_General_100_BIN2 not null,
    payload             nvarchar(max)   null,
    state               smallint        not null,
    created_at          datetimeoffset(7) not null,
    due_at              datetimeoffset(7) not null,
    attempt             int             not null,
    max_attempts        int             not null,
    recurring_job_name  nvarchar(200)   collate Latin1_General_100_BIN2 null,
    completed_at        datetimeoffset(7) null,
    continue_when       smallint        not null,
    trace_parent        nvarchar(max)   null,
    trace_state         nvarchar(max)   null
);

alter table [{schema}].[jobs] add
    batch_id            nvarchar(64)    collate Latin1_General_100_BIN2 null,
    parent_batch_id     nvarchar(64)    collate Latin1_General_100_BIN2 null;

-- The jobs of a batch, for the dashboard, and the awaiting continuations of a batch that completes.
exec (N'create index ix_jobs_batch on [{schema}].[jobs] (batch_id) where batch_id is not null;');
exec (N'create index ix_jobs_awaiting_batch on [{schema}].[jobs] (parent_batch_id) where state = 6;');
