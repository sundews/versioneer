-- Phase 5: expected feeds (plan §4), the job queue (§12.1) and feed checks of allocations (ADR 0017).

-- The feeds a package's versions are expected on. 'feed' is the observations.feed of its versions: type:url[#name].
create table expected_feeds (
    id         bigint generated always as identity primary key,
    package_id bigint not null references packages (id) on delete cascade,
    type       text not null,                -- 'nuget-v3', 'npm', 'cargo-sparse'
    url        text not null,                -- canonical (ADR 0016)
    name       text null,                    -- the name in the feed, when it isn't the package's default
    feed       text not null,
    stages     text[] null,                  -- the stages whose versions are expected here; null for every stage
    created_at timestamptz not null default now(),
    constraint expected_feeds_feed unique (package_id, feed)
);

create index observations_package_version on observations (package_id, normalized_version);

-- Background work, claimed with FOR UPDATE SKIP LOCKED so each job runs on one instance.
create table jobs (
    id            bigint generated always as identity primary key,
    kind          text not null,
    package_id    bigint not null references packages (id) on delete cascade,
    allocation_id bigint null references allocations (id) on delete cascade,
    key           text null,                 -- scheduled jobs: one per time slot, e.g. 'sync:42:2026-11-30'
    run_at        timestamptz not null,
    attempts      integer not null default 0,
    locked_until  timestamptz null,
    last_error    text null,
    created_at    timestamptz not null default now(),
    constraint jobs_key unique (key),
    constraint jobs_kind check (kind in ('check', 'sync'))
);

create index jobs_due on jobs (run_at);

-- When the feeds were last checked for an allocation, and when it was first seen on one.
alter table allocations add column feed_checked_at timestamptz null;
alter table allocations add column feed_seen_at timestamptz null;
