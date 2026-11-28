-- Kairo schema, version 1.
-- {schema} is replaced with the configured schema name before the script runs.
-- Job states: 0 = Scheduled, 1 = Enqueued, 2 = Processing, 3 = Succeeded, 4 = DeadLettered, 5 = Cancelled.

create table {schema}.jobs
(
    id                  varchar(64)     not null,
    name                varchar(200)    not null,
    queue               varchar(100)    not null,
    payload             text            null,
    state               smallint        not null,
    created_at          timestamptz     not null,
    due_at              timestamptz     not null,
    attempt             integer         not null,
    max_attempts        integer         not null,
    idempotency_key     varchar(300)    null,
    recurring_job_name  varchar(200)    null,
    lease_owner         varchar(300)    null,
    lease_expires_at    timestamptz     null,
    completed_at        timestamptz     null,
    last_error_type     varchar(500)    null,
    last_error_message  text            null,
    last_error_details  text            null,
    constraint pk_jobs primary key (id)
);

-- One job per idempotency key.
create unique index ux_jobs_idempotency_key on {schema}.jobs (idempotency_key)
    where idempotency_key is not null;

-- Waiting jobs, found by queue and due time.
create index ix_jobs_waiting on {schema}.jobs (queue, due_at)
    where state in (0, 1);

-- Processing jobs, found by lease expiry to recover the jobs of crashed workers.
create index ix_jobs_processing on {schema}.jobs (lease_expires_at)
    where state = 2;

create table {schema}.job_history
(
    id              bigint          generated always as identity,
    job_id          varchar(64)     not null,
    at              timestamptz     not null,
    state           smallint        not null,
    owner           varchar(300)    null,
    reason          text            null,
    error_type      varchar(500)    null,
    error_message   text            null,
    error_details   text            null,
    constraint pk_job_history primary key (id),
    constraint fk_job_history_jobs foreign key (job_id) references {schema}.jobs (id) on delete cascade
);

create index ix_job_history_job_id on {schema}.job_history (job_id, id);

create table {schema}.recurring_jobs
(
    name            varchar(200)    not null,
    job_name        varchar(200)    not null,
    cron            varchar(100)    not null,
    time_zone_id    varchar(100)    null,
    queue           varchar(100)    null,
    payload         text            null,
    misfire         smallint        not null,
    prevent_overlap boolean         not null,
    is_paused       boolean         not null,
    next_run_at     timestamptz     null,
    last_job_id     varchar(64)     null,
    updated_at      timestamptz     not null,
    constraint pk_recurring_jobs primary key (name)
);
