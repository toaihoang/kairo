-- Kairo schema, version 6: finding finished jobs past their retention.
-- {schema} is replaced with the configured schema name before the script runs.
-- States 3 = Succeeded, 4 = DeadLettered, 5 = Cancelled.

create index ix_jobs_finished on {schema}.jobs (state, completed_at)
    where state in (3, 4, 5);
