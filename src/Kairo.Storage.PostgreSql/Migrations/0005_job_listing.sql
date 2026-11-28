-- Kairo schema, version 5: indexes for listing jobs, newest first, as the dashboard does.
-- {schema} is replaced with the configured schema name before the script runs.

-- All jobs, and the jobs of one state, newest first.
create index ix_jobs_created on {schema}.jobs (created_at desc, id desc);
create index ix_jobs_state_created on {schema}.jobs (state, created_at desc, id desc);

-- The continuations of a job in any state; ix_jobs_awaiting only covers those still waiting.
create index ix_jobs_parent on {schema}.jobs (parent_job_id)
    where parent_job_id is not null;
