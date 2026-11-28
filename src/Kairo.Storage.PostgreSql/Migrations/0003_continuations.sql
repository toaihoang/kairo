-- Kairo schema, version 3: continuation jobs.
-- {schema} is replaced with the configured schema name before the script runs.
-- Job state 6 = Awaiting: a continuation waiting for its parent job to finish.
-- continue_when: 0 = Succeeded, 1 = DeadLettered, 2 = Finished.

alter table {schema}.jobs
    add column parent_job_id varchar(64) null,
    add column continue_when smallint not null default 0;

-- Awaiting continuations, found by parent when the parent finishes.
create index ix_jobs_awaiting on {schema}.jobs (parent_job_id)
    where state = 6;
