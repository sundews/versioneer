-- The server's schema: accounts and who may do what for them, packages with their leases, and the audit log. The
-- versions are release tags and pending markers in git (ADR 0024), so none are stored here (ADR 0025).

create table accounts (
    id              bigint generated always as identity primary key,
    name            text not null,
    normalized_name text not null,
    kind            text not null,
    created_at      timestamptz not null default now(),
    constraint accounts_name unique (normalized_name),
    constraint accounts_kind check (kind in ('user', 'organization'))
);

-- A claim is an exact name or a prefix ('Sundew*'), per ecosystem or for all ecosystems ('*') (plan §6).
create table claims (
    id                 bigint generated always as identity primary key,
    account_id         bigint not null references accounts (id),
    ecosystem          text not null,          -- 'nuget', … or '*'
    pattern            text not null,          -- as written, e.g. 'Sundew*'
    normalized_pattern text not null,          -- lower case, without the trailing '*'
    is_prefix          boolean not null,
    protected_override boolean not null default false,
    created_at         timestamptz not null default now(),
    constraint claims_pattern unique (ecosystem, normalized_pattern, is_prefix)
);

create index claims_account on claims (account_id);

-- A policy trusts CI jobs from one issuer for one name pattern (OIDC trusted publishing, plan §7.1). Creating it claims
-- the pattern (§6.1).
create table trust_policies (
    id               bigint generated always as identity primary key,
    account_id       bigint not null references accounts (id),
    name             text not null,
    ecosystem        text not null,            -- the pattern's ecosystem, or '*'
    pattern          text not null,            -- as written, e.g. 'Sundew*'
    issuer           text not null,            -- the configured issuer's name, e.g. 'github'
    repository       text not null,            -- 'sundews/Sundew.Packaging' or 'sundews/*'
    workflows        text[] null,              -- null matches any
    refs             text[] null,
    environments     text[] null,
    allow_stable     boolean not null,         -- may take the package's lease
    allow_prerelease boolean not null,         -- stored, but authorizes nothing (ADR 0025), like allow_bump
    allow_bump       boolean not null,
    created_at       timestamptz not null default now(),
    updated_at       timestamptz not null default now(),
    constraint trust_policies_name unique (account_id, name)
);

create index trust_policies_issuer on trust_policies (issuer);

-- The immutable IDs of owners and repositories, so a recreated repository under the same name isn't trusted (§7.1).
-- Given when a policy is applied, or pinned the first time a token for the path is exchanged.
create table trust_pins (
    account_id bigint not null references accounts (id),
    issuer     text not null,
    kind       text not null,                  -- 'owner' or 'repository'
    path       text not null,                  -- lower case
    id         text not null,
    pinned_at  timestamptz not null default now(),
    primary key (account_id, issuer, kind, path),
    constraint trust_pins_kind check (kind in ('owner', 'repository'))
);

-- Each assertion of the admin key (RFC 7523) and each OIDC token is accepted once, by its jti (§12.1). Expired rows are
-- deleted when new ones are added.
create table used_assertions (
    issuer     text not null,
    jti        text not null,
    expires_at timestamptz not null,
    primary key (issuer, jti)
);

create index used_assertions_expires on used_assertions (expires_at);

-- The unit a lease serializes. The first lease of a package creates its row; versioneer.yml holds its settings.
create table packages (
    id              bigint generated always as identity primary key,
    ecosystem       text not null,
    name            text not null,             -- as first sent by a client
    normalized_name text not null,             -- normalized by the ecosystem
    account_id      bigint null references accounts (id),
    created_at      timestamptz not null default now(),
    constraint packages_ecosystem_name unique (ecosystem, normalized_name)
);

-- Leases: one build at a time finds its release base and reserves the next stable version of a package (ADR 0022).
-- The package row's lock (SELECT ... FOR UPDATE) guards every change, and expiry is applied lazily under it.
-- Ended leases stay for 90 days, and the newest one always: the next fence is the highest one, plus 1 (ADR 0027).
create table leases (
    id                uuid primary key,
    package_id        bigint not null references packages (id) on delete cascade,
    fence             bigint not null,              -- per package, increasing: the waiting line's order
    state             text not null,                -- 'waiting', 'held', 'ended'
    end_reason        text null,                    -- 'released', 'expired', 'abandoned', 'dropped'
    hold_seconds      integer not null,             -- the hold time once acquired, capped by the server
    queued_at         timestamptz not null,
    acquired_at       timestamptz null,
    renewed_at        timestamptz not null,         -- last renewal (held) or poll (waiting)
    expires_at        timestamptz not null,         -- lapses without a renewal or poll by then
    hold_until        timestamptz null,             -- acquired_at + hold_seconds
    ended_at          timestamptz null,
    holder_subject    text not null,                -- the workload identity's subject, e.g. oidc:github:acme/Acme.Tool
    holder_repository text null,
    run_identity      text null,
    run_attempt       text null,
    stage             text not null,
    commit_sha        text null,                    -- a full git object name in lower case: SHA-1 or SHA-256
    constraint leases_fence unique (package_id, fence),
    constraint leases_state check (state in ('waiting', 'held', 'ended')),
    constraint leases_end_reason check (end_reason in ('released', 'expired', 'abandoned', 'dropped')),
    constraint leases_ended check ((state = 'ended') = (end_reason is not null and ended_at is not null)),
    constraint leases_held check (state <> 'held' or (acquired_at is not null and hold_until is not null)),
    constraint leases_commit_sha check (commit_sha ~ '^([0-9a-f]{40}|[0-9a-f]{64})$')
);

-- The held lease of a package: at most one.
create unique index leases_held on leases (package_id) where state = 'held';

-- The waiting line of a package.
create index leases_waiting on leases (package_id, fence) where state = 'waiting';

-- Append-only: accounts, claims, trust policies, pinned IDs and new packages (plan §5.1).
create table audit_events (
    id      bigint generated always as identity primary key,
    at      timestamptz not null default clock_timestamp(),
    actor   text not null,
    action  text not null,
    target  text not null,
    details text null
);

create index audit_events_target on audit_events (target, at);

create function audit_events_append_only() returns trigger language plpgsql as $$
begin
    raise exception 'audit_events is append-only';
end
$$;

create trigger audit_events_append_only before update or delete on audit_events
    for each row execute function audit_events_append_only();
