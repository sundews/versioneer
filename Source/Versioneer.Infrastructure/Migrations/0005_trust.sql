-- Phase 4: trust policies for OIDC trusted publishing (plan §7.1) and the IDs they are pinned to.

-- A policy trusts CI jobs from one issuer for one name pattern. Creating it claims the pattern (§6.1).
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
    allow_stable     boolean not null,
    allow_prerelease boolean not null,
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
