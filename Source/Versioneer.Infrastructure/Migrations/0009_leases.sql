-- Leases: one build at a time finds its release base and allocates the next stable version of a package (ADR 0022).
-- The package row's lock (SELECT ... FOR UPDATE) guards every change, and expiry is applied lazily under it.

create table leases (
    id                uuid primary key,
    package_id        bigint not null references packages (id) on delete cascade,
    fence             bigint not null,              -- per package, increasing: the waiting line's order
    state             text not null,                -- 'waiting', 'held', 'ended'
    end_reason        text null,                    -- 'released', 'allocated', 'expired', 'abandoned', 'dropped'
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
    commit_sha        text null,
    base_set          boolean not null default false,
    base_version      text null,                    -- the release base: the highest stable version on the build's history
    base_commit       text null,
    allocation_id     bigint null references allocations (id) on delete set null,
    constraint leases_fence unique (package_id, fence),
    constraint leases_state check (state in ('waiting', 'held', 'ended')),
    constraint leases_end_reason check (end_reason in ('released', 'allocated', 'expired', 'abandoned', 'dropped')),
    constraint leases_ended check ((state = 'ended') = (end_reason is not null and ended_at is not null)),
    constraint leases_held check (state <> 'held' or (acquired_at is not null and hold_until is not null)),
    constraint leases_commit_sha check (commit_sha ~ '^([0-9a-f]{40}|[0-9a-f]{64})$'),
    constraint leases_base_commit check (base_commit ~ '^([0-9a-f]{40}|[0-9a-f]{64})$')
);

-- The held lease of a package: at most one.
create unique index leases_held on leases (package_id) where state = 'held';

-- The waiting line of a package.
create index leases_waiting on leases (package_id, fence) where state = 'waiting';
