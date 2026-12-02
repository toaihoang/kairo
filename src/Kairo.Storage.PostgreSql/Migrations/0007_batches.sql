-- Kairo schema, version 7: batches of jobs.
-- {schema} is replaced with the configured schema name before the script runs.
-- A batch counts its finished jobs; completed_at is set when the last one finishes.
-- Job state 6 = Awaiting.

create table {schema}.batches (
    id varchar(64) not null primary key,
    created_at timestamptz not null,
    job_count integer not null,
    succeeded_count integer not null default 0,
    failed_count integer not null default 0,
    completed_at timestamptz null
);

-- The dashboard lists batches newest first.
create index ix_batches_created on {schema}.batches (created_at, id);

-- Completed batches past their retention.
create index ix_batches_completed on {schema}.batches (completed_at)
    where completed_at is not null;

alter table {schema}.jobs
    add column batch_id varchar(64) null,
    add column parent_batch_id varchar(64) null;

-- The jobs of a batch, for the dashboard.
create index ix_jobs_batch on {schema}.jobs (batch_id)
    where batch_id is not null;

-- Awaiting continuations, found by batch when the batch completes.
create index ix_jobs_awaiting_batch on {schema}.jobs (parent_batch_id)
    where state = 6;
