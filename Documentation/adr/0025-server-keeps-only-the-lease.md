# 0025. The server keeps only the lease

Status: Accepted, 2026-12-20 (Kim: the shrink itself, before SPP reads the markers; `vnr feeds`, `vnr feed-credentials`
and `Versioneer.Feeds` go; the server's scheme and patch step go, with the mismatch error of `vnr prepare`; deploy keys
go if nothing is left for them, and nothing is; Versioneer was never deployed, so there is nothing to upgrade and one
initial migration replaces the old ones; `packages.is_private` is dropped; CI without OIDC tokens having no stable
version is accepted). Built the same day. The choices listed under "Choices not yet confirmed by Kim" were made while
specifying and building it. Step 3 of the tag store (plan §15), after ADR 0024.

Supersedes ADR 0003, 0011, 0016, 0017 and 0018 (feeds), and ADR 0001 and 0009 (the counter on the server; the package
row as the lock stays, for the lease). Supersedes parts of ADR 0002, 0004, 0007, 0010, 0012, 0013, 0014, 0021, 0022,
0023 and 0024; each has a note that says which.

Cases: `MigrationRunnerTests`, `LeaseStoreTests` and `AccountStoreTests` (PostgreSQL); `LeaseTests`,
`ReleaseNumberingTests`, `ReleaseRulesTests` and `ReleaseNumberingVectorTests` with `Spec/bump-vectors.json` (domain);
`ApiTests`, `LeaseApiTests`, `TrustTests`, `TwoInstanceTests`, `HostingTests`, `VnrTests`, `VnrTrustTests` and
`VnrLeaseTests` (server); `ReleaseBaseTests`, `OutputAndKeyTests` and `TrustTests` (client).

## Context

With ADR 0024 the versions are release tags and pending markers in git, and `vnr` numbers them. The server still had
everything the old design needed: stored versions and their commits, the current line, a scheme and a patch step per
package, expected feeds with a watcher, a job table and encrypted credentials, import, and deploy keys. Nothing in the
pipeline read any of it, except for two couplings that only got in the way: the first lease of a package waited for a
feed read, and `vnr prepare` failed when the server's patch step differed from `patchStep` in `versioneer.yml`.

What git can't do is let one stable build at a time find its release base and reserve its version, and say which CI
jobs may. That is what the server is for.

## Decision

1. **What stays:** the lease (ADR 0022) with its line, expiry, hold time and fence; accounts, name claims, protected
   names, trust policies and pinned IDs; the OIDC token exchange; the bootstrap admin key; the audit log.
2. **What goes:**
   - the versions the server stored (allocations and observations), the current line, repeated bumps, the limit per line,
     and the stored label times of prereleases;
   - the package settings: scheme, patch step, visibility, and the claim's default scheme. The scheme and the patch step
     are in `versioneer.yml` only, and `vnr prepare` compares nothing any more;
   - expected feeds, the watcher, the job table, import, feed credentials and the library `Versioneer.Feeds`, with the
     settings `Versioneer:Feeds:*`;
   - deploy keys. They can't take a lease (ADR 0022, decision 3), prereleases need no key, and what else their tokens
     reached is gone.
3. **The API** is:

   ```
   POST   /v1/packages/{eco}/{name}/leases             { stage, commit, runId, runAttempt, holdSeconds }
   GET    /v1/packages/{eco}/{name}/leases/{id}
   POST   /v1/packages/{eco}/{name}/leases/{id}/renew
   DELETE /v1/packages/{eco}/{name}/leases/{id}
   POST GET  /v1/accounts
   POST GET  /v1/accounts/{account}/claims              POST { pattern, allowProtected }
   GET PUT   /v1/accounts/{account}/trust-policies      DELETE …/trust-policies/{name}
   GET  /v1/audit, /v1/oidc/issuers, /v1/info
   POST /v1/auth/token                                  token-exchange; client_credentials for the admin key only
   GET  /.well-known/jwks.json, /openapi/v1.json, /health/live, /health/ready
   ```

   A lease is answered with seven fields: `id`, `state`, `position`, `fence`, `expiresAt`, `holdUntil` and `endReason`
   (`released`, `expired`, `abandoned` or `dropped`). A claim is `id`, `pattern`, `protectedOverride` and `createdAt`.
   There are no package endpoints: the first lease creates the package's row, which the leases lock and refer to.
4. **Trust policies** keep `allow: [stable, prerelease, bump]`. `stable` lets a job take the lease. `prerelease` and
   `bump` are accepted, stored, listed and put in the token's scope, but authorize nothing. A policy without `stable`
   still matches the job, claims the name and pins IDs, and its token can read its own account's claims and policies.
5. **Client assertions** (RFC 7523) are for the admin key only; any other `kid` is "Unknown key.". They no longer carry
   `run_id` or `ref`: the holder of a lease comes from the OIDC token.
6. **`vnr`** loses `feeds`, `feed-credentials` and `deploy-key`; the key pairs for the server and its admin come from
   `vnr key generate`. `prepare`, `conclude` and `lease keep` have no `--key-id` and `--private-key`, since a key can't
   take a lease; `VERSIONEER_KEY_ID` and `VERSIONEER_PRIVATE_KEY` are still read there.
7. **Creating a package is still audited.** Until now the import of default feeds wrote `package.created`. Now the first
   lease writes it, once, in the transaction that inserts the row, with the lease holder's subject as the actor.
   `package.feeds-set` goes with the feeds.
8. **One initial migration (Kim, 2026-12-20).** Versioneer was never deployed, so there is no database to upgrade.
   `0001_initial.sql` creates the finished schema: `accounts`, `claims`, `trust_policies`, `trust_pins`,
   `used_assertions`, `packages`, `leases` and `audit_events`. It replaces the migration files that older ADRs name (0001
   to 0010, and the `0011_lease_only` first written for this step). The runner and its advisory lock stay for the
   migrations of later releases, which come after it.
9. **`packages.is_private` is dropped (Kim, 2026-12-20).** It only governed reads of packages and versions, which are
   gone.
10. **The numbering code** is what `vnr` runs: `NextVersionService` and the version store are deleted, `LinePlanner` is
    left with planning from a release base or a configured base, and `ReleaseRemedies` with `Client`.
    `Spec/bump-vectors.json` (format 3) describes release bases and taken versions instead of the server's state, and
    `ReleaseNumbering` runs every request in it.

## Consequences

- The server is small: no background work, no outgoing requests except for the OIDC issuers' keys, no secrets of others.
  Its backup holds nothing a release depends on.
- `scheme` and `patchStep` are in `versioneer.yml` only: without them `vnr` numbers `three-part` in steps of 1.
- **CI without OIDC tokens** (e.g. Jenkins without the OpenID Connect plugin) **has no stable version.** Kim accepts this
  (2026-12-20). ADR 0004's fallback is gone; it was already without use for stable versions, since a deploy key can't
  take a lease.
- A key in `VERSIONEER_KEY_ID` and `VERSIONEER_PRIVATE_KEY` of a CI job is used before its OIDC token, and `vnr prepare`
  then fails (`LeaseRequiresWorkload` for the admin key, "Unknown key." for any other).
- A development database made with the old migration files has to be made again: `0001_initial` fails on it, since its
  tables exist.
- The UI (Phase 7) needs a new read of packages and their leases, and its DNS re-checks need a job table of their own.

## Choices not yet confirmed by Kim

- The three package endpoints (`POST`, `GET` and `PATCH /v1/packages/{eco}/{name}`) are removed: nothing called them,
  and they can come back.
- `prerelease` and `bump` stay in trust policies without a warning. The alternatives: `vnr trust apply` warns, or they
  are retired later.
- `--key-id` stays on `account`, `trust` and `token`, although `admin` is its only value, so documented commands still
  work.
- `--key-id` and `--private-key` leave `prepare`, `conclude` and `lease keep`. An admin who wants to release a stuck
  lease uses `vnr token` with `DELETE …/leases/{id}`, or `vnr conclude -p <package> --lease <id> --job-status failure`
  with the key in the environment variables.
- `vnr` no longer reads anonymously when its token is refused (ADR 0014): only public packages could be read that way,
  and it hid the real refusal behind a 401.
- A lease can be read and released only by its ID; there is no list of a package's line yet.
- `Versioneer:Api:AllowAnonymous` stays the admin's access without a lease, so a development server needs an OIDC issuer
  for stable builds.
- Ended leases are never deleted, as before. A clean-up would have to keep each package's highest fence.
- The name `vnr key generate`, and no alias for `vnr deploy-key generate`: it fails as an unknown verb, like the verbs
  removed before.
- `package.created` has no details; it used to have the scheme.
- The types are called after the lease (`ILeaseStore`, `PostgresLeaseStore`), and `ReleaseRemedies` stays a parameter
  with only `Client`.
- The case names in `Spec/bump-vectors.json` stay, except for `release-base/*` (was `lease-base/*`) and two calendar
  cases (`bump-ignored`, `base-ignored`).
