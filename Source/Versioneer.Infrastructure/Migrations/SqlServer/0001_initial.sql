-- The server's schema on SQL Server and Azure SQL Database; ../Postgres/0001_initial.sql has the same tables and the
-- reasons for them. Differences: texts compare by code point as PostgreSQL's do (Latin1_General_100_BIN2, whatever the
-- database's collation), lists of texts are JSON arrays, and texts in a key have a length, which the server checks.
-- Every text is nvarchar, as the parameters are: a varchar column would be converted to compare it, so its index is
-- scanned instead of searched, and every row that is read stays locked.
-- A line with only "go" separates batches.

create table accounts (
    id              bigint identity(1, 1) not null constraint accounts_pkey primary key,
    name            nvarchar(39) collate Latin1_General_100_BIN2 not null,
    normalized_name nvarchar(39) collate Latin1_General_100_BIN2 not null,
    kind            nvarchar(20) collate Latin1_General_100_BIN2 not null,
    created_at      datetime2 not null constraint accounts_created_at default sysutcdatetime(),
    constraint accounts_name unique (normalized_name),
    constraint accounts_kind check (kind in ('user', 'organization'))
);

create table claims (
    id                 bigint identity(1, 1) not null constraint claims_pkey primary key,
    account_id         bigint not null constraint claims_account_id references accounts (id),
    ecosystem          nvarchar(50) collate Latin1_General_100_BIN2 not null,
    pattern            nvarchar(256) collate Latin1_General_100_BIN2 not null,
    normalized_pattern nvarchar(256) collate Latin1_General_100_BIN2 not null,
    is_prefix          bit not null,
    protected_override bit not null constraint claims_protected_override default 0,
    created_at         datetime2 not null constraint claims_created_at default sysutcdatetime(),
    constraint claims_pattern unique (ecosystem, normalized_pattern, is_prefix)
);

create index claims_account on claims (account_id);

create table trust_policies (
    id               bigint identity(1, 1) not null constraint trust_policies_pkey primary key,
    account_id       bigint not null constraint trust_policies_account_id references accounts (id),
    name             nvarchar(100) collate Latin1_General_100_BIN2 not null,
    ecosystem        nvarchar(50) collate Latin1_General_100_BIN2 not null,
    pattern          nvarchar(256) collate Latin1_General_100_BIN2 not null,
    issuer           nvarchar(100) collate Latin1_General_100_BIN2 not null,
    repository       nvarchar(300) collate Latin1_General_100_BIN2 not null,
    workflows        nvarchar(max) null constraint trust_policies_workflows check (isjson(workflows) = 1),
    refs             nvarchar(max) null constraint trust_policies_refs check (isjson(refs) = 1),
    environments     nvarchar(max) null constraint trust_policies_environments check (isjson(environments) = 1),
    allow_stable     bit not null,
    allow_prerelease bit not null,
    allow_bump       bit not null,
    created_at       datetime2 not null constraint trust_policies_created_at default sysutcdatetime(),
    updated_at       datetime2 not null constraint trust_policies_updated_at default sysutcdatetime(),
    constraint trust_policies_name unique (account_id, name)
);

create index trust_policies_issuer on trust_policies (issuer);

create table trust_pins (
    account_id bigint not null constraint trust_pins_account_id references accounts (id),
    issuer     nvarchar(100) collate Latin1_General_100_BIN2 not null,
    kind       nvarchar(10) collate Latin1_General_100_BIN2 not null,
    path       nvarchar(300) collate Latin1_General_100_BIN2 not null,
    id         nvarchar(400) collate Latin1_General_100_BIN2 not null,
    pinned_at  datetime2 not null constraint trust_pins_pinned_at default sysutcdatetime(),
    constraint trust_pins_pkey primary key (account_id, issuer, kind, path),
    constraint trust_pins_kind check (kind in ('owner', 'repository'))
);

create table used_assertions (
    issuer     nvarchar(200) collate Latin1_General_100_BIN2 not null,
    jti        nvarchar(200) collate Latin1_General_100_BIN2 not null,
    expires_at datetime2 not null,
    constraint used_assertions_pkey primary key (issuer, jti)
);

create index used_assertions_expires on used_assertions (expires_at);

create table packages (
    id              bigint identity(1, 1) not null constraint packages_pkey primary key,
    ecosystem       nvarchar(50) collate Latin1_General_100_BIN2 not null,
    name            nvarchar(256) collate Latin1_General_100_BIN2 not null,
    normalized_name nvarchar(256) collate Latin1_General_100_BIN2 not null,
    account_id      bigint null constraint packages_account_id references accounts (id),
    created_at      datetime2 not null constraint packages_created_at default sysutcdatetime(),
    constraint packages_ecosystem_name unique (ecosystem, normalized_name)
);

create table leases (
    id                uniqueidentifier not null constraint leases_pkey primary key nonclustered,
    package_id        bigint not null constraint leases_package_id references packages (id) on delete cascade,
    fence             bigint not null,
    state             nvarchar(10) collate Latin1_General_100_BIN2 not null,
    end_reason        nvarchar(20) collate Latin1_General_100_BIN2 null,
    hold_seconds      int not null,
    queued_at         datetime2 not null,
    acquired_at       datetime2 null,
    renewed_at        datetime2 not null,
    expires_at        datetime2 not null,
    hold_until        datetime2 null,
    ended_at          datetime2 null,
    holder_subject    nvarchar(max) collate Latin1_General_100_BIN2 not null,
    holder_repository nvarchar(max) collate Latin1_General_100_BIN2 null,
    run_identity      nvarchar(max) collate Latin1_General_100_BIN2 null,
    run_attempt       nvarchar(max) collate Latin1_General_100_BIN2 null,
    stage             nvarchar(max) collate Latin1_General_100_BIN2 not null,
    commit_sha        nvarchar(64) collate Latin1_General_100_BIN2 null,
    constraint leases_fence unique clustered (package_id, fence),
    constraint leases_state check (state in ('waiting', 'held', 'ended')),
    constraint leases_end_reason check (end_reason in ('released', 'expired', 'abandoned', 'dropped')),
    constraint leases_ended check ((state = 'ended' and end_reason is not null and ended_at is not null)
        or (state <> 'ended' and (end_reason is null or ended_at is null))),
    constraint leases_held_times check (state <> 'held' or (acquired_at is not null and hold_until is not null)),
    constraint leases_commit_sha check (len(commit_sha) in (40, 64) and commit_sha not like '%[^0-9a-f]%')
);

create unique index leases_held on leases (package_id) where state = 'held';

create index leases_waiting on leases (package_id, fence) where state = 'waiting';

create table audit_events (
    id      bigint identity(1, 1) not null constraint audit_events_pkey primary key,
    at      datetime2 not null constraint audit_events_at default sysutcdatetime(),
    actor   nvarchar(max) collate Latin1_General_100_BIN2 not null,
    action  nvarchar(100) collate Latin1_General_100_BIN2 not null,
    target  nvarchar(800) collate Latin1_General_100_BIN2 not null,
    details nvarchar(max) null
);

create index audit_events_target on audit_events (target, at);
go
create trigger audit_events_append_only on audit_events instead of update, delete as
begin
    throw 50001, 'audit_events is append-only', 1;
end
