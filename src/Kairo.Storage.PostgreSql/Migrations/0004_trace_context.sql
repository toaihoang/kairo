-- Kairo schema, version 4: the trace context of the code that created each job.
-- {schema} is replaced with the configured schema name before the script runs.
-- trace_parent and trace_state are W3C Trace Context headers. They are text: a longer header from a
-- future version, or a large tracestate, must never make creating a job fail.

alter table {schema}.jobs
    add column trace_parent text null,
    add column trace_state text null;
