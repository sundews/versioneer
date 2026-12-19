-- Phase 1: packages, stable allocations and observed versions (implementation plan §3, §5.1).

create table packages (
    id                          bigint generated always as identity primary key,
    ecosystem                   text not null,
    name                        text not null,          -- as first sent by a client
    normalized_name             text not null,          -- normalized by the ecosystem
    current_line                text null,              -- '1.2' or '1.2.3' (plan §3.3)
    last_bump_kind              text null,              -- the last bump that moved the line
    last_bump_line              text null,
    last_bump_at                timestamptz null,
    last_prerelease_at          timestamptz null,       -- last {DateTime} handed out (plan §3.5)
    stable_allocations_per_hour integer not null default 60,
    has_expected_feed           boolean not null default false,
    created_at                  timestamptz not null default now(),
    constraint packages_ecosystem_name unique (ecosystem, normalized_name),
    constraint packages_last_bump_kind check (last_bump_kind in ('Patch', 'Minor', 'Major'))
);

-- Stable versions handed out from a line's counter. Never deleted: a version that is never pushed is a gap.
create table allocations (
    id                 bigint generated always as identity primary key,
    package_id         bigint not null references packages (id),
    line               text not null,
    major              integer not null,
    minor              integer not null,
    patch              integer not null,
    revision           integer not null,
    normalized_version text not null,
    full_version       text not null,
    stage              text not null,
    bump               text not null,
    run_identity       text null,
    feed_status        text not null default 'allocated',
    created_at         timestamptz not null,
    constraint allocations_version unique (package_id, normalized_version),
    constraint allocations_feed_status check (feed_status in ('allocated', 'seen', 'gap', 'unknown')),
    constraint allocations_bump check (bump in ('None', 'Patch', 'Minor', 'Major'))
);

-- A re-run of the same CI run gets the same version back (plan §3.4).
create unique index allocations_run on allocations (package_id, run_identity) where run_identity is not null;
create index allocations_major_minor on allocations (package_id, major, minor);
create index allocations_line_created on allocations (package_id, line, created_at);

-- Versions seen on a package's expected feeds, including ones pushed outside Versioneer (plan §4).
create table observations (
    id                 bigint generated always as identity primary key,
    package_id         bigint not null references packages (id),
    feed               text not null,
    major              integer not null,
    minor              integer not null,
    patch              integer not null,
    revision           integer not null,
    is_prerelease      boolean not null,
    normalized_version text not null,
    full_version       text not null,
    first_seen_at      timestamptz not null default now(),
    constraint observations_version unique (package_id, feed, normalized_version)
);

create index observations_major_minor on observations (package_id, major, minor);
