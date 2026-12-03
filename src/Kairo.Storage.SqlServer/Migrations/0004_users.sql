-- Kairo schema for SQL Server, version 4: dashboard accounts.
-- {schema} is replaced with the configured schema name before the script runs; the script is one batch.
-- role: 0 = Viewer, 1 = Admin. password_hash holds a salted hash, never a password.

create table [{schema}].[users]
(
    normalized_user_name    nvarchar(200)   collate Latin1_General_100_BIN2 not null,
    user_name               nvarchar(200)   not null,
    password_hash           nvarchar(500)   not null,
    role                    smallint        not null,
    is_disabled             bit             not null,
    failed_sign_in_count    int             not null,
    locked_until            datetimeoffset(7) null,
    security_stamp          nvarchar(100)   not null,
    created_at              datetimeoffset(7) not null,
    last_sign_in_at         datetimeoffset(7) null,
    constraint pk_users primary key clustered (normalized_user_name)
);
