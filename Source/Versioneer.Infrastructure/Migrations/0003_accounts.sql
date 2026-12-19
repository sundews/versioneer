-- Phase 2: accounts, name claims (plan §6), deploy keys (§7.2), assertion replay protection (§12.1) and the audit log.

create table accounts (
    id              bigint generated always as identity primary key,
    name            text not null,
    normalized_name text not null,
    kind            text not null,
    created_at      timestamptz not null default now(),
    constraint accounts_name unique (normalized_name),
    constraint accounts_kind check (kind in ('user', 'organization'))
);

-- A claim is an exact name or a prefix ('Sundew*'), per ecosystem or for all ecosystems ('*').
create table claims (
    id                 bigint generated always as identity primary key,
    account_id         bigint not null references accounts (id),
    ecosystem          text not null,          -- 'nuget', … or '*'
    pattern            text not null,          -- as written, e.g. 'Sundew*'
    normalized_pattern text not null,          -- lower case, without the trailing '*'
    is_prefix          boolean not null,
    default_scheme     text null,              -- for new packages under the claim (ADR 0010)
    protected_override boolean not null default false,
    created_at         timestamptz not null default now(),
    constraint claims_pattern unique (ecosystem, normalized_pattern, is_prefix)
);

create index claims_account on claims (account_id);

alter table packages add column account_id bigint null references accounts (id);

-- Only public keys are stored. Expiry is mandatory.
create table deploy_keys (
    id               text primary key,         -- 'dk_…', the assertion's kid, iss and sub
    account_id       bigint not null references accounts (id),
    name             text not null,
    public_key       text not null,            -- SubjectPublicKeyInfo, base64; ECDSA P-256
    patterns         text[] not null,          -- 'nuget/Sundew*'
    allow_stable     boolean not null,
    allow_prerelease boolean not null,
    allowed_networks text[] null,              -- CIDR ranges; null allows any address
    expires_at       timestamptz not null,
    created_at       timestamptz not null default now(),
    revoked_at       timestamptz null,
    last_used_at     timestamptz null,
    constraint deploy_keys_name unique (account_id, name)
);

-- Each client assertion is accepted once (RFC 7523 jti). Expired rows are deleted when new ones are added.
create table used_assertions (
    issuer     text not null,
    jti        text not null,
    expires_at timestamptz not null,
    primary key (issuer, jti)
);

create index used_assertions_expires on used_assertions (expires_at);

-- Append-only: configuration changes, keys, claims, line changes (plan §5.1). Allocations are in their own table.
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
