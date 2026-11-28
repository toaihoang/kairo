-- Kairo schema, version 2: the server registry and locks for leader election.
-- {schema} is replaced with the configured schema name before the script runs.

-- One row per running server; the leader removes rows whose heartbeat is too old.
create table {schema}.servers
(
    id                  varchar(300)    not null,
    name                varchar(200)    not null,
    application_name    varchar(200)    not null,
    queues              text[]          not null,
    worker_count        integer         not null,
    started_at          timestamptz     not null,
    heartbeat_at        timestamptz     not null,
    constraint pk_servers primary key (id)
);

-- Named locks that expire, such as the leader of an application's servers.
create table {schema}.locks
(
    name                varchar(300)    not null,
    owner               varchar(300)    not null,
    expires_at          timestamptz     not null,
    constraint pk_locks primary key (name)
);

-- Processing jobs by lease owner, to release the jobs of a dead server.
create index ix_jobs_lease_owner on {schema}.jobs (lease_owner)
    where state = 2;
