-- Kairo schema for SQL Server, version 1. Runs on SQL Server 2014 and later, and Azure SQL.
-- {schema} is replaced with the configured schema name before the script runs; the script is one batch.
-- Job states: 0 = Scheduled, 1 = Enqueued, 2 = Processing, 3 = Succeeded, 4 = DeadLettered, 5 = Cancelled, 6 = Awaiting.
-- continue_when: 0 = Succeeded, 1 = DeadLettered, 2 = Finished.
-- Keys use a binary collation: ids, queues and idempotency keys are case-sensitive, as in every Kairo storage.

-- A list of strings for table-valued parameters (STRING_SPLIT needs SQL Server 2016).
create type [{schema}].[string_list] as table
(
    value               nvarchar(450)   collate Latin1_General_100_BIN2 not null
);

create table [{schema}].[jobs]
(
    id                  nvarchar(64)    collate Latin1_General_100_BIN2 not null,
    name                nvarchar(200)   collate Latin1_General_100_BIN2 not null,
    queue               nvarchar(100)   collate Latin1_General_100_BIN2 not null,
    payload             nvarchar(max)   null,
    state               smallint        not null,
    created_at          datetimeoffset(7) not null,
    due_at              datetimeoffset(7) not null,
    attempt             int             not null,
    max_attempts        int             not null,
    idempotency_key     nvarchar(300)   collate Latin1_General_100_BIN2 null,
    recurring_job_name  nvarchar(200)   collate Latin1_General_100_BIN2 null,
    lease_owner         nvarchar(300)   collate Latin1_General_100_BIN2 null,
    lease_expires_at    datetimeoffset(7) null,
    completed_at        datetimeoffset(7) null,
    last_error_type     nvarchar(500)   null,
    last_error_message  nvarchar(max)   null,
    last_error_details  nvarchar(max)   null,
    parent_job_id       nvarchar(64)    collate Latin1_General_100_BIN2 null,
    continue_when       smallint        not null constraint df_jobs_continue_when default 0,
    trace_parent        nvarchar(max)   null,
    trace_state         nvarchar(max)   null,
    constraint pk_jobs primary key clustered (id)
);

-- One job per idempotency key.
create unique index ux_jobs_idempotency_key on [{schema}].[jobs] (idempotency_key)
    where idempotency_key is not null;

-- Waiting jobs, found by queue and due time.
create index ix_jobs_waiting on [{schema}].[jobs] (queue, due_at)
    where state in (0, 1);

-- Processing jobs, by lease expiry (crashed workers) and by owner (dead servers).
create index ix_jobs_processing on [{schema}].[jobs] (lease_expires_at)
    where state = 2;
create index ix_jobs_lease_owner on [{schema}].[jobs] (lease_owner)
    where state = 2;

-- Continuations: the awaiting ones of a finishing parent, and all of a job for the dashboard.
create index ix_jobs_awaiting on [{schema}].[jobs] (parent_job_id)
    where state = 6;
create index ix_jobs_parent on [{schema}].[jobs] (parent_job_id)
    where parent_job_id is not null;

-- Listing jobs newest first, all of them or those of one state.
create index ix_jobs_created on [{schema}].[jobs] (created_at desc, id desc);
create index ix_jobs_state_created on [{schema}].[jobs] (state, created_at desc, id desc);

-- Finished jobs past their retention.
create index ix_jobs_finished on [{schema}].[jobs] (state, completed_at)
    where state in (3, 4, 5);

create table [{schema}].[job_history]
(
    id                  bigint          identity(1, 1) not null,
    job_id              nvarchar(64)    collate Latin1_General_100_BIN2 not null,
    at                  datetimeoffset(7) not null,
    state               smallint        not null,
    owner               nvarchar(300)   null,
    reason              nvarchar(max)   null,
    error_type          nvarchar(500)   null,
    error_message       nvarchar(max)   null,
    error_details       nvarchar(max)   null,
    constraint pk_job_history primary key clustered (id),
    constraint fk_job_history_jobs foreign key (job_id) references [{schema}].[jobs] (id) on delete cascade
);

create index ix_job_history_job_id on [{schema}].[job_history] (job_id, id);

create table [{schema}].[recurring_jobs]
(
    name                nvarchar(200)   collate Latin1_General_100_BIN2 not null,
    job_name            nvarchar(200)   collate Latin1_General_100_BIN2 not null,
    cron                nvarchar(100)   not null,
    time_zone_id        nvarchar(100)   null,
    queue               nvarchar(100)   collate Latin1_General_100_BIN2 null,
    payload             nvarchar(max)   null,
    misfire             smallint        not null,
    prevent_overlap     bit             not null,
    is_paused           bit             not null,
    next_run_at         datetimeoffset(7) null,
    last_job_id         nvarchar(64)    collate Latin1_General_100_BIN2 null,
    updated_at          datetimeoffset(7) not null,
    constraint pk_recurring_jobs primary key clustered (name)
);

-- One row per running server; queues is a JSON array written and read by Kairo.
create table [{schema}].[servers]
(
    id                  nvarchar(300)   collate Latin1_General_100_BIN2 not null,
    name                nvarchar(200)   not null,
    application_name    nvarchar(200)   not null,
    queues              nvarchar(max)   not null,
    worker_count        int             not null,
    started_at          datetimeoffset(7) not null,
    heartbeat_at        datetimeoffset(7) not null,
    constraint pk_servers primary key clustered (id)
);

-- Named locks that expire, such as the leader of an application's servers.
create table [{schema}].[locks]
(
    name                nvarchar(300)   collate Latin1_General_100_BIN2 not null,
    owner               nvarchar(300)   collate Latin1_General_100_BIN2 not null,
    expires_at          datetimeoffset(7) not null,
    constraint pk_locks primary key clustered (name)
);
