# 0022. A package lease serializes finding the release base and allocating

Status: Accepted, 2026-12-15. Supersedes the release base of ADR 0021 (decision 5, the watermark of decision 4,
decisions 8 and 9, the pipeline and the consequences about the watermark); the commit of each version (decisions 1 to
3, 6 and 7), the list of releases and the re-run rule stay. Plan §3.3, §9, §10.2, §10.4, §11. Cases:
`Spec/bump-vectors.json` (`lease-base/*`); `LeaseTests` (domain), `LeaseStoreTests` (PostgreSQL), `LeaseApiTests`
(server), `ReleaseBaseTests` (client, scratch git repositories) and `VnrLeaseTests` (`vnr prepare` and `vnr conclude`
as GitHub jobs against a real server).

Note (2026-12-19): extended by ADR 0023. With a patch step above 1 the out-of-order rule of decision 5 ignores the
stable allocations in the room of A (A's own hotfixes, the patches between A and the next ordinary patch); with step 1
the room is empty and the rule is as written here. `PUT …/base` also takes `hotfix`, and the lease responses carry
`hotfix` and `patchStep`. `vnr prepare` gains `--hotfix auto|true|false`; with `false` a build taken for a hotfix (main, after
a branch released above A) keeps the way out of `OutOfOrder` this ADR gives: a bump to a new line. On a prerelease
stage `vnr prepare` no longer always skips the server: on a hotfix branch it finds A without a lease and writes it
(ADR 0023, decision 9; see decision 9 below).

Note (2026-12-20): for `vnr prepare` and `vnr conclude`, ADR 0024 supersedes the release base on the lease and the
allocation under it (decisions 5, 9 and 11): `vnr prepare` fetches the release tags and pending markers under the
lease and finds A among them without `PUT …/base`, and `vnr conclude` numbers locally and reserves the version as a
pending marker, then releases the lease, which ends `released`. The lease itself, its line, the keeper (decision 10)
and the release on failure stay; `vnr conclude` also renews the lease right before the reservation. `vnr next` and
`vnr record` (decision 12, with the `LeaseHeld` retry) are removed by ADR 0024 (decision 13); the server's endpoints
are unchanged. `vnr import` is removed too, so the way out of an empty A that imports the tags with their commits
(decision 5 and the consequences) is gone from `vnr`, which reads the tags themselves; the server's text still names
it until the server shrinks.

Note (2026-12-20): partly superseded by ADR 0025, the server shrink. `PUT …/base` and the lease's base, hotfix and
allocation (decisions 1, 4 and 5), waiting without a lease (decision 6), and the errors `LeaseNotHeld`,
`LeaseBaseConflict`, `LeaseHeld` and `LeaseLost` are removed, and so is the end reason `allocated`. A lease is
answered with `id`, `state`, `position`, `fence`, `expiresAt`, `holdUntil` and `endReason`. The keeper gets no key
options (decision 10), and deploy keys are gone (decision 3). The lease, its line, its lapse and hold time, the commit
check (decision 7) and the keeper stay. The first lease of a package writes `package.created` to the audit log.

## Context

ADR 0021 found the release base in one call (`vnr base`) and allocated in another (`vnr next --analysis-base`), with a
watermark that turned an allocation in between into a retry. The version analysis runs between the two calls, so a
build that waited behind another one analysed against a base that was no longer the newest release on its history:
the retry re-read the base, but the bump the analysis chose was for the old one. Two builds of consecutive commits
could so under-bump: the second analysed against 1.0.0 while the first released 1.1.0 from its parent, and both
landed in line 1.1.

The fix: one build at a time holds the package's lease; it finds the release base A and allocates inside the same
critical section, and the bump applies to exactly the A that was analysed.

## Decision

### Server

1. **Migration `0009_leases.sql`** adds `leases`: `id` (uuid, made by the server), `package_id`, `fence` (per package,
   increasing: the order of the waiting line), `state` (`waiting`, `held`, `ended`), `end_reason` (`released`,
   `allocated`, `expired`, `abandoned`, `dropped`), `hold_seconds`, `queued_at`, `acquired_at`, `renewed_at`,
   `expires_at`, `hold_until`, `ended_at`, `holder_subject`, `holder_repository`, `run_identity`, `run_attempt`,
   `stage`, `commit_sha`, `base_set`, `base_version`, `base_commit` and `allocation_id`. A unique partial index allows
   one held lease per package; another indexes the waiting line. Migration 0008 is unchanged.
2. **One lease per package, lazily evaluated.** Every lease request and every stable allocation locks the package row
   (ADR 0009) and first ends what has lapsed: a held lease not renewed for `Versioneer:Leases:ExpirySeconds` (default
   120) ends `expired`; a held lease past its hold time ends `abandoned`, renewed or not; a waiting entry not polled
   for the expiry time ends `dropped`. Then, when no lease is held, the oldest live waiting entry (lowest fence) is
   promoted. The hold time is the client's (`holdSeconds`, default 900), capped by `Versioneer:Leases:MaxHoldSeconds`
   (default 3600), and counts from the promotion. There is no background job and no clean-up of ended leases.
3. **Only a workload identity takes a lease**: a caller whose subject is `oidc:<issuer>:<repository>` (ADR 0014).
   Others get `403 LeaseRequiresWorkload`; deploy keys and API keys version without a lease. The holder is the
   subject and the token's run; the same run taking a lease while its lease is live gets that lease back, so
   `vnr next` can't queue behind its own run. A lease of another run is `403 LeaseOwnedByAnotherRun`; the admin may
   read and release any lease.
4. **API**, under `/v1/packages/{ecosystem}/{name}/leases`:
   - `POST` `{ stage, commit, runId, runAttempt, holdSeconds }` takes a lease: `{ id, state, position, fence,
     expiresAt, holdUntil, endReason, baseSet, baseVersion, baseCommit, allocationId }`. `position` is how many live
     leases are ahead (0 when held or ended). `runId` is informational: only the token's run identifies the
     holder, since the later requests have nothing else to go by. A token without a run (Entra, a generic issuer
     without a `runId` claim) holds the lease by its subject alone.
   - `GET …/{id}` polls; the holder's poll keeps a waiting entry in line and a held lease alive.
   - `PUT …/{id}/base` `{ baseVersion, baseCommit }` stores the release base (none: both `null`) while the lease is
     held (`409 LeaseNotHeld` while waiting). Setting the same base again is fine; another one is `409
     LeaseBaseConflict`. A prerelease base is `400`.
   - `POST …/{id}/renew` renews a live lease; an ended or lapsed lease is `410 LeaseEnded`.
   - `DELETE …/{id}` releases it (`204`, also for an ended or unknown lease).
   - An unknown lease is `404 LeaseNotFound`.
5. **Allocating with a lease.** `versions:next` and `versions:record` take an optional `lease`. Under the package
   lock, after the re-run rule, the lease must be the package's live held lease and the caller's (same subject and
   run), else `409 LeaseLost`. With a lease whose base is set, on a scheme with a manual line:
   - A set: the target is A bumped: `none` the next number in A's line (three-part: the next patch; four-part: the
     next revision), `patch` the next patch of A (three-part: as `none`; four-part: `A.major.A.minor.(A.patch+1).0`),
     `minor` `A.major.(A.minor+1).0`, `major` `(A.major+1).0.0`. The repeated-bump rule doesn't apply; the number is
     above A and above every allocated or observed version of the target line. The current line moves when the
     target is above it.
   - **Out of order:** any stable allocation in the target's `major.minor` above A is `409 OutOfOrder`: that line was
     continued by a history this build doesn't contain (an older commit built after a newer one). A maintenance
     branch (18.0.4 → 18.0.5 while main is in 19.x) is allowed. (ADR 0023: allocations in A's room don't count.)
   - A empty: when the package has any stable allocation it is `409 OutOfOrder` ("the package has releases but none
     is in this commit's history: import the tags with their commits"); otherwise the request is planned as without a
     lease (`base` decides the first line).
   - A calendar scheme plans by date; the release base, a configured base and the bump are ignored (`vnr conclude`
     passes the analysis' bump whatever the scheme, so a bump doesn't fail the build there). Without a lease, or
     with `vnr next`'s own lease, a bump on a calendar scheme stays `OperationNotSupportedForScheme`.
   - The allocation stores the commit and ends the lease `allocated` with its `allocation_id`; the next in line is
     promoted. A refused allocation leaves the lease held, for the client to release.
   - `versions:record` with a lease records the version (`VersionExists` when taken) and ends the lease.
   - `vnr next`'s own lease has no base set: the request is planned as without a lease.
   - A lease on a prerelease request is `400 InvalidRequest`.
6. **Lease-less stable allocations wait**: `versions:next`, `versions:record` and so `--force-version` without a lease
   are `409 LeaseHeld` with `Retry-After: 5` while another run holds a live lease. The holder's own run may allocate
   without naming its lease. Prereleases never wait.
7. **The commit is checked, not overridden**: the body's commit must equal the OIDC token's `sha` when the token has
   one, else `400 CommitMismatch`; without a body commit the token's is used. (ADR 0021 let the token's win silently.)
8. **Retired**: the watermark (`latestAllocationId`, `watermark`), `analysisBase`, `lineBase`, `409 StaleBase` and its
   `allocations`, and planning from a line base without a lease.

### `vnr`

9. **`vnr prepare --stage-file <f> [--lease-time 15m] [--commit] [--tag-pattern v.*] -o … --output-file …`**:
   - The stage is stable when the configured stage named like the file's version stage (else stage) is, else as the
     file says. A prerelease needs no lease: the outputs are `{Lease}` = `none` and empty `{BaseVersion}` and
     `{BaseCommit}`, without a call to the server. (Amended by ADR 0023, decision 9, 2026-12-19: on a hotfix branch,
     or with `--hotfix auto|true`, a prerelease reads the package's step and, above 1, finds A without a lease and
     writes it, so `{BaseCommit}` isn't empty there; an empty `{BaseCommit}` no longer means a prerelease.)
   - A stable stage needs a full clone (a shallow one fails before a lease is taken). `vnr` takes the lease, polls
     every 2 s and logs its place in line when it changes. Ctrl-C or SIGTERM (`PosixSignalRegistration`) while waiting
     releases it and exits non-zero. (Seen on GitHub: a cancelled run signals only the step's shell, so a bash step
     needs `exec vnr prepare`; otherwise the place in line lapses after `ExpirySeconds`.)
   - Once held, A is the highest stable version whose recorded commit is on HEAD's history (the list of releases of
     ADR 0021, all stable versions with a commit, seen or not), else the highest `--tag-pattern` tag on it, else none.
     `vnr` stores A on the lease, starts the keeper and writes `{Lease}`, `{BaseVersion}`, `{BaseCommit}`,
     `{BaseSource}`, `{Stage}`, `{IsStable}`, `{Package}`, `{PackageId}`, `{Ecosystem}`, `{DQ}` and `{NL}`. Without
     formats it prints the lease. Any failure after the lease was taken releases it.
10. **The keeper**, `vnr lease keep <package> <id> --until <utc> [--log <file>]`, is started detached from
    `Environment.ProcessPath` (under the `dotnet` host with the entry assembly), not waited on, inheriting the
    environment; `vnr prepare` passes `--server` and the key options it got. Its standard streams are the null device
    and it inherits no other handle (.NET's `ProcessStartInfo.InheritedHandles`, `StartDetached`): on Windows a child
    otherwise inherits every inheritable handle of `vnr`, among them the pipe the CI runner reads the step's output
    from, and the prepare step wouldn't end before the keeper. It logs to `vnr-lease-<id>.log` in `RUNNER_TEMP` (else
    the temporary folder). It renews every 15 s and stops when the lease ends (410, 404), when the hold time passes, or
    when renewals fail for longer than 120 s; a `403` stops it with 1. An expired access token of a fresh OIDC source
    (GitHub, Buildkite, CircleCI) is exchanged again once. A fixed token (`VERSIONEER_ID_TOKEN`: GitLab's `id_tokens`,
    Azure DevOps, a generic issuer) is exchanged only once (ADR 0014), so `vnr prepare` passes its access token to the
    keeper as `VERSIONEER_TOKEN` in the keeper's environment (never on the command line); it lives 15 minutes from the
    exchange, and `vnr prepare` warns when that ends before the hold time. `vnr conclude` then needs a token of its own:
    a second `id_tokens` entry on GitLab, a new token on Azure DevOps.
11. **`vnr conclude --stage-file <f> --lease <id|none> [--bump] [--job-status] [--force-version] [--commit] -o …`**:
    - The job status is read first: `success`, `Succeeded`, `SucceededWithIssues` or blank is success; `failure` and
      `Failed` failure; `cancelled`, `canceled` and `Canceled` cancelled; anything else failure with a warning.
    - Not success: the lease (when an ID; another value only gets a warning) is released, best effort with a 10 s
      timeout; nothing is allocated, nothing written, exit 0.
    - Success and an empty lease is an error (prepare didn't run or failed). `none` on a stable stage is an error; on
      a prerelease it is what `vnr next --stage-file` does, where `patch` on three-part is none. A lease ID on a
      prerelease stage is released with a warning.
    - Success and an ID: the version is allocated (or, with `--force-version`, recorded) with the lease; when that
      fails or is cancelled the lease is released. The outputs are those of `vnr next`.
12. **`vnr next`** stays. On a stable stage with a CI job's OIDC token it takes a lease itself, waits, allocates with
    it (planned as without a lease) and releases it on failure. `vnr record`, `--force-version` and lease-less stable
    `vnr next` (deploy keys) retry `LeaseHeld` after `Retry-After` (5 s when missing), for at most 15 minutes in all.
13. **The commit `vnr` sends** is `--commit`, else HEAD, else the CI's commit (ADR 0021); the server checks it against
    the token (decision 7).
14. **Removed**: `vnr base`, `vnr next --analysis-base`, the `StaleBase` retries and their tests; the git helpers stay.

The pipeline becomes: checkout with the full history → `spt stage` → restore → `vnr prepare` (if the stage isn't
`none`) → `sva --projects … --since commit:<baseCommit> --base-version <baseVersion> --base sources` (if
`baseCommit` isn't empty) → `vnr conclude … --job-status "${{ job.status }}"` (`if: always()`) → `spt version` →
`spt release-notes` → build with `-p:SppForceVersion=<fullVersion>` → test, push → `gh release create` when stable.

## Consequences

- The analysis' bump applies to the A it analysed: a build that waited behind another finds A after the other
  allocated, so two consecutive commits can't both bump from the same old release.
- Stable builds of one package run their analysis one at a time. A slow analysis holds the line up to the hold time;
  a crashed job's lease lapses after 120 s without the keeper's renewals.
- A build of an older commit after a newer release (`OutOfOrder`) fails instead of releasing a version below or beside
  the newer one; it can still release on a maintenance line.
- A package with releases that Versioneer has no commits for fails until the tags are imported with their commits
  (`vnr import --from git --tag-format v.{Version}`) or a tag is on the history.
- Deploy keys and API keys can't take a lease; their stable allocations wait while a workload holds one.
- The keeper is a second process per stable build; CI systems that kill orphans at the end of the job stop it there.

The user asked for the two-call design to be replaced ("Start building" on the lease specification). The details not
fixed by that specification are the implementer's choices and are **unconfirmed by the user**: the route names; the
end reasons' meanings; base A from all stable versions with a commit (not only seen ones); `OutOfOrder` counting
allocations only; the `base_set` flag that tells "no release yet" from "no base set"; patch on three-part being none
with a lease; the same run getting its live lease back; polls keeping a lease alive; `LeaseOwnedByAnotherRun` (403)
and `LeaseNotHeld`, `LeaseBaseConflict`, `LeaseNotFound`; a fixed `Retry-After` of 5 s and a 15-minute client wait;
releasing a lease given to a prerelease conclude; the keeper's 120 s failure limit and the `lease keep` verb name,
which is listed in the help as internal (Sundew.CommandLine can't hide a verb).
