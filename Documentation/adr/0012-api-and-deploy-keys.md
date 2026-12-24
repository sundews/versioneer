# 0012. API, deploy keys and the bootstrap admin, as built in Phase 2

Status: Accepted, 2026-11-27. Plan §6, §7.2, §9, §12.1. Extends ADR 0004 and ADR 0010.

Note (2026-11-29): extended by ADR 0013. `vnr token` and `vnr deploy-key` replace `New-VersioneerToken.ps1`, which is
removed.
Note (2026-12-20): partly superseded by ADR 0025. Deploy keys, a claim's default scheme, private packages,
`versions:record`, the limit per line and import are removed, and `vnr deploy-key generate` is now `vnr key generate`.
Client assertions are for the admin key only and carry no `run_id`. The bootstrap admin, the access tokens (`sub` is
`admin` or `oidc:…`, ADR 0014), the token endpoint, the signing keys, claims, the rate limits per instance, the audit
log and OpenAPI stay.

## Context

Phase 2 added authentication and the management API. Building it raised questions the plan left open: how a new
instance gets its first admin without a static secret, what an access token carries, who may manage claims before
people can sign in (Phase 7), and several smaller rules.

## Decision

- **The bootstrap admin is a key, not a secret.** `Versioneer:Admin:PublicKey` holds an ECDSA P-256 public key. The
  admin signs client assertions with `kid` = `admin`, exactly like a deploy key, and gets a token with the scope
  `admin`. The server stores no shared secret (ADR 0004). Until Phase 3's `vnr`, `Source/Build/New-VersioneerToken.ps1` signs
  the assertion.
- **The admin stands in for maintainers until sign-in arrives (Phase 7).** It creates accounts, claims and deploy
  keys, changes package settings, sets lines, imports and reads the audit log. A deploy key versions the packages its
  patterns cover and may read its own account's claims and keys.
- **Client assertions** (RFC 7523): ES256; `kid` = `iss` = `sub` = the key ID; `aud` = the token endpoint
  (`{Versioneer:PublicUrl}/v1/auth/token`, or the request's own URL when no public URL is set); `iat` required and at
  most five minutes to `exp`; a `jti` accepted once per issuer, stored in PostgreSQL. CI adds `run_id`.
- **Access tokens carry everything a request needs**, so no database lookup authorizes it and any instance can
  validate it: `sub` (`deploy-key:dk_…` or `admin`), `acct`, `scope` (`nuget/Sundew*:stable nuget/Sundew*:prerelease`,
  or `admin`) and `run` (`dk_…/<run_id>`, the run identity of plan §3.4). They last 15 minutes, so revoking a key takes
  effect within 15 minutes. A key only keeps the patterns its account still has a claim for.
- **The token endpoint answers in OAuth's format** (RFC 6749 `error`, `error_description`), not problem+json, because
  OAuth clients expect it. `grant_type=token-exchange` (OIDC) answers `unsupported_grant_type` until Phase 4.
- **Signing keys** come from `Versioneer:Auth:SigningKey` (and `NextSigningKey` for rotation), shared by all instances;
  the JWKS is at `/.well-known/jwks.json`. In Development only, a key is generated at start-up.
- **Deploy keys:** IDs are `dk_` plus 96 random bits. Public keys are accepted as PEM, an OpenSSH
  `ecdsa-sha2-nistp256` line or base64 SubjectPublicKeyInfo. Expiry is mandatory and at most two years ahead.
  `allowedNetworks` takes CIDR ranges; behind a proxy the client address is only taken from `X-Forwarded-For` when
  the proxy is listed in `Versioneer:ForwardedHeaders:KnownProxies`.
- **Claims** are created under a transaction-level advisory lock, so two instances can't create overlapping claims at
  once. A pattern already covered by one of the account's claims reuses that claim. A pattern overlapping a protected
  name needs `allowProtected` from the admin, which is recorded on the claim; verification by domain or GitHub
  organization, and registry evidence, arrive in Phase 7.
- **A claim's default scheme** applies when a package is created: the exact claim's first, then the longest prefix's.
- **Private packages** answer 404 to callers who can't read them, so their names don't leak.
- **A CI run gets one stable version:** `versions:record` with the run identity of an earlier `next` fails with
  `409 VersionExists` (the run-identity index is per package).
- **Rate limits** are per instance: 1200 requests a minute per identity, 300 per address without a token (§12.1). The
  per-line allocation limit (§3.5) is separate and holds across instances.
- **The audit log is append-only**, enforced by a trigger, and written in the same transaction as the change.
- **OpenAPI** is generated at `/openapi/v1.json`.
- **Import** stores uploaded versions only; the server fetches registries itself from Phase 5 (ADR 0011).

## Consequences

- A new self-hosted instance needs two key pairs before it is usable: the token-signing key and the admin key.
- Nothing authorizes against the database per request, so a revoked deploy key keeps working for up to 15 minutes.
- NuGet writes a zero revision as three parts: the first `four-part` version in line `1.2.3` is `1.2.3`
  (= `1.2.3.0`).
- IdentityModel caches signature providers process-wide by key ID. Versioneer turns that cache off for its keys, since
  keys made per request would fill it and a cached provider could outlive its key.
- `Source/Versioneer.Server/protected-names.yaml` is read with YamlDotNet's node model instead of its static generator, whose generated
  public types fail the build's documentation rule. The node model uses no reflection either.
