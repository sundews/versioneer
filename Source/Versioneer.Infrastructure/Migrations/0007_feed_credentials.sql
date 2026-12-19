-- Phase 5: credentials for internal feeds on self-hosted instances (plan §4, §7.4, ADR 0018).

-- One credential per URL prefix. The secret is encrypted by the server with AES-256-GCM (nonce, ciphertext and tag,
-- the prefix as associated data); key_id names the key it was encrypted with, so previous keys still decrypt during
-- a key change. Nothing here can be read without the key.
create table feed_credentials (
    id           bigint generated always as identity primary key,
    prefix       text not null,                -- canonical: absolute http(s) URL, path ending in '/'
    scheme       text not null,                -- 'basic', 'bearer', 'token'
    username     text null,                    -- basic only
    secret       bytea not null,               -- 12-byte nonce + ciphertext + 16-byte tag
    key_id       text not null,                -- the first 8 bytes of SHA-256(key), hex
    created_at   timestamptz not null default now(),
    updated_at   timestamptz not null default now(),
    last_used_at timestamptz null,
    constraint feed_credentials_prefix unique (prefix),
    constraint feed_credentials_scheme check (scheme in ('basic', 'bearer', 'token')),
    constraint feed_credentials_username check ((scheme = 'basic') = (username is not null))
);
