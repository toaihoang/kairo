-- Kairo schema, version 8: dashboard accounts.
-- {schema} is replaced with the configured schema name before the script runs.
-- role: 0 = Viewer, 1 = Admin. password_hash holds a salted hash, never a password.

create table {schema}.users (
    normalized_user_name varchar(200) not null primary key,
    user_name varchar(200) not null,
    password_hash varchar(500) not null,
    role smallint not null,
    is_disabled boolean not null default false,
    failed_sign_in_count integer not null default 0,
    locked_until timestamptz null,
    security_stamp varchar(100) not null,
    created_at timestamptz not null,
    last_sign_in_at timestamptz null
);
