-- Kairo schema for SQL Server, version 2: job_history loses its foreign key to jobs.
-- {schema} is replaced with the configured schema name before the script runs; the script is one batch.
-- Taking and finishing a job write their history with OUTPUT ... INTO job_history, in the same statement as the
-- job change and without a temporary table: table variables and table-valued parameters on every call made
-- tempdb's metadata the bottleneck under load. OUTPUT ... INTO cannot target a table with a foreign key, so it
-- goes; the storage deletes the history of a deleted job itself.

alter table [{schema}].[job_history] drop constraint fk_job_history_jobs;
