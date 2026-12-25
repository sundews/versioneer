# 0024. Release tags and pending markers in git are the version store

Status: Accepted, 2026-12-20 (the design: git keeps the versions, the server keeps the lease). Step 1, the `vnr`
client, is built as described here; the choices listed under "Choices not yet confirmed by Kim" were made while
specifying and building it. Supersedes, for `vnr prepare` and `vnr conclude`, the release base stored on the lease and
the allocation under the lease of ADR 0022 (decisions 5, 9 and 11) and the server's patch step of ADR 0023 (decision
1); the server stays as it is, and `vnr next`, `vnr record`, `vnr latest`, `vnr status` and `vnr import` are removed
(decision 13). Cases:
`Spec/bump-vectors.json` (`lease-base/*`, `patch-step/*` through `ReleaseNumbering`); `ReleaseRulesTests`,
`ReleaseNumberingTests` and `ReleaseNumberingVectorTests` (domain); `GitReleaseStoreTests`, `ReleaseBaseTests`,
`ConcludeLocalTests`, `CompleteCommandTests`, `StageNoneTests`, `StageResolverTests`, `RunIdentityTests`,
`MarkerTrailersTests`, `PushPorcelainTests`, `PublishOutcomeTests`, `ReleaseNamingTests`, `ReleaseCatalogTests` and
`ProcessesTests` (client, scratch git repositories with a local bare remote); `VnrLeaseTests`, `VnrTests` and
`VnrTrustTests` (`vnr prepare`, `vnr conclude` and `vnr complete` as CI jobs against a real server).

Note (2026-12-20): partly superseded by ADR 0025, the server shrink. `vnr prepare` no longer fails when the server's
patch step differs from `patchStep`, since the server has none (decision 8, C13 and the last choice made while building
step 1). Decision 15 no longer holds: the endpoints it lists are removed, and so are what decision 13 left on the server,
`vnr feeds`, `vnr feed-credentials`, `Versioneer.Feeds` and deploy keys. `NextVersionService` and `ReleaseRemedies.Server`
are gone, so `vnr` is the only user of the numbering rules (decision 14, C1). In `Spec/bump-vectors.json` (format 3),
`lease-base/*` is now `release-base/*`, and `ReleaseNumberingVectorTests` runs every request, the calendar cases
included. The tests of feeds and of the server's allocation named below are deleted.

## Context

ADR 0022 found the release base A on the server (the highest stable version whose recorded commit is on HEAD's
history) and allocated under the lease on the server. That needs every release recorded on the server with its
commit, tags imported with `vnr import --from git`, and the server's line, patch step and scheme to agree with the
repository. The releases a build can see are its release tags; a second store drifts from them, and prereleases
couldn't be numbered without the server.

The fix: the repository is the store. A released version is its release tag; a version a run reserved and hasn't yet
published is a pending marker next to the tags. The lease stays, so finding A, the version analysis and the
reservation still happen one build at a time.

## Decision

### The store

1. **Release tags** are `<tag prefix><version>` (`v.1.3.20`; the name rule is SPP's: the prefix, then the version
   normalized, without metadata). **Pending markers** are annotated tag objects (made with `git mktag`) at
   `<marker prefix><tag name>`, by default `refs/versioneer/pending/v.1.3.20`, outside `refs/tags/`. A marker's
   message is `vnr pending release <version>` with the trailers `Versioneer-Run` (`<host>/<repository>/<run id>`),
   `Versioneer-Run-Attempt`, `Versioneer-Base` (`<version> <commit>` or `none`), `Versioneer-Stage` and
   `Versioneer-Bump`; the release tag's message is `<version>` with the marker's trailers.
2. **Reading.** Every release tag and marker matching the naming counts as taken, merged into HEAD or not; a tag and a
   marker of the same version count as one release. A is the highest of them on HEAD's history
   (`for-each-ref --merged`). Refs are compared by parsed version, so `v.1.3.1.0` is `1.3.1`.
3. **Fetching.** `git fetch --prune --no-tags <remote> +refs/tags/<prefix>*:refs/tags/<prefix>* +<marker
   prefix>*:<marker prefix>*`: only the release tags and the markers are pruned, never `--prune-tags`. Prereleases
   fetch nothing: one `git ls-remote` merged with the local refs, or the local refs only (`--offline`, or when
   `ls-remote` fails, with a warning).
4. **Reserving** is a create-only push (`--force-with-lease=<marker>:`), read back with `ls-remote`: a marker the
   remote hides from reads is deleted again and fails the build, a rejection by another run's marker is `Taken`, and
   any other rejection (`[remote rejected]`, a hidden or protected ref, no permission) is `Refused` with its reason.
5. **Completing** turns the marker into the release tag: one `git push --atomic` creates the tag (create-only) and
   deletes the marker (with a lease on its object); on a host that doesn't support `--atomic`, the tag first and then
   the marker, and a failed delete only warns, since readers count a marker beside its tag as released. A repeated call
   finds the tag and changes nothing.
6. **Git.** The store's git calls run with `GIT_TERMINAL_PROMPT=0`, `LC_ALL=C` and `LANGUAGE=C`, UTF-8 without BOM on
   stdin, stdout and stderr, LF only; pushes use `--porcelain --no-verify`. git 2.31 or later is required (checked once
   per store).

### `versioneer.yml`

7. The client numbers with `scheme` (default `three-part`) and the new keys `patchStep` (1, 10 or 100; above 1 only on
   `three-part`), `tagPattern` (default `v.*`: a literal prefix and one trailing `*`), `markerPrefix` (default
   `refs/versioneer/pending/`; under `refs/`, not under `refs/tags/`, `refs/heads/` or `refs/remotes/`, ending with
   `/`) and `remote` (default `origin`). `--tag-pattern` and `--remote` override them in `vnr prepare`,
   `vnr conclude` and `vnr complete` alike.

### The commands

8. **`vnr prepare`** on a stable stage takes the lease as before, then fetches (3), finds A, detects a re-run (a
   release tag or marker whose `Versioneer-Run` is this run, whatever the attempt; `{ReusedVersion}`), and refuses a
   commit that is released already or reserved by another run unless `--force-version` is given. It no longer stores
   the base on the lease, so it refuses `--hotfix true` itself (a patch step of 1, or no release base), as the
   server did when it stored the base. It fails when the lease's patch step differs from `patchStep`. New outputs
   `{BaseSince}` (`commit:<sha>`, for `sva --since`) and `{ReusedVersion}`; `{BaseSource}` is `tag` or `marker`.
   New options `--remote`, `--run`, `--run-attempt`, `--offline` and `--force-version`. On a prerelease stage it takes
   no lease and writes the base fields from (3).
9. **`vnr conclude`** numbers locally for every stage. The bump comes from `--analysis <sva result file>` (a missing
   file is no bump, `bumpAllowed: false` fails) or `--bump`, not both. A stable build also fails when the result's base
   commit isn't the release base (`ReleaseBaseChanged`): the fetch below can drop the marker of a run that failed after
   `vnr prepare` had found it, and the bump would then lack that run's API changes; and when sva couldn't compare a
   public API and the bump isn't `major` (`ApiNotCompared`). On a stable stage it requires the full history, fetches
   again, reuses the version of a re-run (same commit required; `{Reused}` = `true`, no push), refuses a second release
   of a commit, numbers with `ReleaseNumbering` (below), renews the lease and needs it to last another 60 s (the fence),
   checks the remote for the version's tag or marker, reserves (4) and releases the lease. On a prerelease
   stage, and for the built-in stage `none`, it numbers from (3) with the runner's UTC clock, without a push or the
   server. New output `{MarkerId}` (the marker's object; empty when a re-run reuses an earlier attempt's marker, so
   that attempt's marker can't be deleted through it); `{LineMoved}` is `true` for a stable version without A or
   above A's line. Errors from the numbering print their code (`vnr: OutOfOrder: …`) and exit with 1, the lease
   released.
10. **`vnr complete --version <v> --publish-outcome <o> [--marker <oid>]`** (new) needs no server. `success` completes
    (5) only this build's marker: its object is `--marker`, or, without `--marker`, its `Versioneer-Run` names no
    other run; otherwise it exits 1 and keeps the marker. `skipped` deletes the marker only when it is this run
    attempt's own: its `Versioneer-Run` is the run and its object is `--marker` (and its `Versioneer-Run-Attempt`, if
    both name one, is the run's attempt), or, without `--marker`, its `Versioneer-Run-Attempt` exists and is the run's
    attempt;
    `failure`, `cancelled`, blank or unknown keep it, so a re-run reuses the version. A blank or prerelease version does
    nothing (exit 0), so CI runs it with `if: always()`. A tag of another run (or without a `Versioneer-Run`) only
    warns. Neither marker nor tag, or a tag at another commit than the marker's, exits 1. Outputs `{Version}`,
    `{Outcome}`, `{Result}` (`completed`, `already-completed`, `kept`, `abandoned`, `nothing`) and `{Tag}`.
11. **Runs.** A run identity is `<host>/<repository>/<run id>` plus an attempt from the CI system (GitHub, GitLab,
    Azure Pipelines, Buildkite, CircleCI, Jenkins), or `--run` and `--run-attempt`. Without an attempt no
    `Versioneer-Run-Attempt` is written and nothing is matched on the attempt alone.
12. **The built-in stage `none`**: a stage file named `none`, or `--stage none`, with no stage of that name in
    `versioneer.yml` is always a prerelease, `[Prefix-]u{DateTime}-none[-Postfix]`, numbered locally by `vnr prepare`
    and `vnr conclude`.
13. **`vnr next` and `vnr record` are removed** (Kim, 2026-12-20). With the tags as the store, a stable `vnr next`
    numbered in one call without the lease and a marker, so two builds could get the same version; a prerelease
    `vnr next` is `vnr conclude --lease none`, and `vnr record` is `vnr conclude --force-version`. What only they had
    moves: `vnr prepare` and `vnr conclude` find the stage without a stage file, the same way, from the git ref
    (`-r`/`--ref`; default the CI system's ref, else git's current branch) matched against the stages in
    `versioneer.yml`, or from `-s`/`--stage`; there is one way to give it, `--stage-file` or `--ref`/`--stage`, never
    both. `vnr conclude` alone takes `--prerelease-format`, `-pp`/`--prerelease-prefix` and
    `-ps`/`--prerelease-postfix`. The server's `versions:next` and `versions:record` stay.

    **`vnr latest` and `vnr status` are removed too** (Kim, 2026-12-20): they read the versions the server stores,
    which `vnr conclude` no longer writes; the release tags and pending markers in git are the versions now. The
    server's version reads (`GET …/versions`, `…/versions/latest`, `…/versions/{version}`) stay for now; the server
    shrinks in a later step.

    **`vnr import` is removed too** (Kim, 2026-12-20): it copied release tags or a feed's versions into the versions
    the server stores, and with git as the version store nothing reads those any more: `vnr next`, `vnr record`,
    `vnr latest` and `vnr status` are gone, and `vnr prepare` and `vnr conclude` read the release tags and pending
    markers. Releases from before Versioneer come along as release tags that match `tagPattern`. Exit code 2 (a feed
    that doesn't know the package) goes with it: `vnr` exits with 0, or 1 on an error. The server's import
    (`POST …/versions:import`, with a list or fetching a feed itself) and the import of a new package's expected feeds
    when it is created, which taking a lease can start, stay until the server shrinks (step 3); `vnr feeds` and
    `vnr feed-credentials` stay.

14. **`vnr tag`** (step 4) is for people, outside a pipeline: `list`, `fetch`, `check`, `create` and `prune`. None needs
    a server.
    - `list` and `check` read the remote (`git ls-remote`, then the objects the clone lacks) and change no local ref:
      the fetch names no destination, ignores the configured refspecs and writes no `FETCH_HEAD`.
    - `fetch` is `vnr prepare`'s scoped fetch, and says what it changed and how to bring a deleted local tag back.
    - `create` pushes an annotated tag create-only. A version with a release tag, or with a marker, is refused; the same
      tag at the same commit is fine (exit 0). An annotated tag the clone already has at the commit is pushed as it is. It takes no lease, and warns when a run reserved the version meanwhile.
    - `prune` deletes a marker beside its release tag at the same commit. For any other marker that is at least
      `--older-than` days old (default 7) a NuGet v3 feed decides: every package there completes it, none deletes it,
      and a part, or a package the feed doesn't know, keeps it. Prereleases on the feed don't count. `--version`
      settles one marker: a published one is completed whatever its age, an unpublished one is deleted only when it is
      old enough. Two markers of one version at different commits are kept. All markers are judged before one is changed, each
      change applies only to the object that was judged, and without `--apply` nothing changes.
    - `check` exits 1 on an error (a version at two commits, a version not at a commit, SPP settings that contradict
      `versioneer.yml`); what `vnr` merely ignores or tolerates is a warning.

### Shared rules

14. The numbering rules move into `Versioneer.Domain`: `ReleaseRules` (in order, hotfix, hotfix room, hotfix preview,
    no release on the history; the ways out are parameters, `ReleaseRemedies.Server` and `.Client`) and
    `ReleaseNumbering.Next` (forced version, calendar, hotfix, ordinary, no A; the taken versions instead of the
    server's state). `NextVersionService` calls `ReleaseRules` with the server's texts, so the server behaves as
    before; `bump-vectors.json` guards it.
15. **Server.** Nothing changes. `PUT …/leases/{id}/base`, `versions:next` and `versions:record` (with a lease or
    without), `versions:import`, `GET /v1/packages/{eco}/{name}` and the version reads `GET …/versions`,
    `…/versions/latest` and `…/versions/{version}` are no longer called by `vnr` (decision 13); leases `vnr prepare`
    takes end `released`.

## Consequences

- The repository's tags are the truth: nothing is imported before a pipeline uses the lease, and prereleases
  work without the server (offline with `--offline`).
- `vnr conclude` and `vnr complete` need the right to push `refs/tags/` and the marker prefix. Hosts that hide or
  refuse `refs/versioneer/*` fail `vnr conclude` with a message; set `markerPrefix` to a namespace the host allows.
- The server's per-line rate limit, the `CanBump` grant and the `VersionExists` check against feeds no longer guard
  `vnr conclude`; git push rights are the authority.
- Prerelease labels come from the runner's clock: the server pushed a colliding or earlier label time forward, `vnr`
  doesn't, so two runs of a line in the same second get the same label, and clock skew between runners can sort a
  later build first.
- The server's scheme and current line no longer count for `vnr prepare` and `vnr conclude`; `versioneer.yml` must
  say them. The server's patch step is only checked: `vnr prepare` fails when it differs from `patchStep` (C13).
- Coverage of the server-allocation conclude path drops: `VnrLeaseTests` and `ReleaseBaseTests` now test the git
  path; the server endpoints stay tested by the server's API tests, no longer through `vnr`.
- `vnr` no longer shows what the server stores about versions (decision 13): the release tags and markers show the
  versions (with the default `tagPattern`, `remote` and `markerPrefix`: `git tag --list 'v.*'`,
  `git ls-remote origin 'refs/versioneer/pending/*'`; else the values in `versioneer.yml`), and the server's version
  reads are API calls until the server shrinks.
- A deploy key or API key can no longer get a stable version through `vnr`: the lease needs a CI job's workload
  identity (OIDC). Prereleases need no key at all.

### Risks

- **R1. The fence.** The lease is renewed right before the reservation and must last at least another 60 s, so a
  hold time that passes during `ls-remote`, `mktag` and the push can't let another run number in between; the window
  left is a lease that ends within the 60 s margin anyway, and the create-only push still refuses a taken version.
- **R2. Git push permission is the authority** (above).
- **R3. Prerelease labels** may collide or sort out of order (above).
- **R4. Peeled `ls-remote` lines** for refs outside `refs/tags/` are relied on (confirmed with git 2.56); without one, a
  marker's commit is unknown and its version still counts as taken.
- **R5. Path-aware globs.** `for-each-ref` patterns don't let `*` cross `/`: a unit's pattern must keep the version in
  the last path segment.
- **R6. Hosts.** Hosts without `--atomic` use the ordered fallback; hosts that hide or refuse `refs/versioneer/*`
  (some GitLab and Azure settings, rulesets on custom namespaces) are untested beyond a local bare remote.
  GitHub is tested (below), except rulesets. `vnr` on Linux is tested against a local bare remote and, only reading,
  against GitHub (2026-12-20, Ubuntu 26.04, git 2.53): all tests, the steps of the AOT smoke test with the native
  binaries, and `vnr conclude --lease none` and `vnr tag list` and `check` on a clone of Sundew.Reactive.
  A review for Linux then led to these changes: a repository git can't read (another user's checkout in a container, or
  no git) is an error, no longer "not in a repository", which numbered a prerelease without the releases; the manifests
  of `write` are checked before a version is reserved, and a backslash in them separates folders on every system; after
  a cancellation git may finish for 5 seconds before it is stopped and the lease released.
- **R7. Fixed-token CI** (GitLab `id_tokens`, Azure DevOps) still needs a token of its own for conclude's renew and
  release; `vnr complete` needs none.

### Tested on GitHub (2026-12-20)

In a private scratch repository (SHA-256 object format, git 2.56), with `vnr` (Native AOT, Windows) against a local
server, and with the same git commands in a workflow on `ubuntu-latest`:

- Markers in `refs/versioneer/pending/` can be created, read back (with the peeled line), fetched and deleted, by a
  user's sign-in and by `GITHUB_TOKEN` with `contents: write`. With `contents: read` they can be read, and every push
  gets a 403. `actions/checkout` with `fetch-depth: 0` brings the tags, not the markers; `vnr` fetches those itself.
- The create-only push has one winner: of 6 simultaneous pushes, 5 got `[remote rejected] (cannot lock ref ...:
  reference already exists)`, in 3 of 3 rounds.
- `git push --atomic` is atomic. A push that loses to another completion is told `[new tag]` for the tag, which isn't
  created, and `[remote rejected]` for the marker, so a tag's status alone proves nothing: `vnr complete` wants both
  refs to succeed and reads the remote again otherwise. Of 4 simultaneous `vnr complete` one completed and 3 reported
  `already-completed`.
- One atomic push can reserve or complete several units (`UnitA/v.X`, `UnitB/v.Y`); when one ref is refused, none
  changes.
- GitHub starts no workflow for a marker, nor for a tag pushed with `GITHUB_TOKEN`. A tag pushed with a user's sign-in
  starts the workflows on `push`, and so did each of the 3 atomic pushes that lost: 4 runs for one tag. That needs
  several completions of one marker at the same moment, which a pipeline doesn't make.
- The whole flow through `vnr`: release, re-run, failed publish and its re-run, two runs in line for the lease, a version
  taken from outside, a skipped publish, a shallow clone, prereleases, and a hotfix with patch step 10 under a tag
  pattern of its own. `vnr conclude` takes about 5 s and `vnr complete` about 4 s, nearly all of it git's round trips.
- The claims of GitHub's OIDC token are those the server maps. Its `sub` now carries IDs
  (`repo:owner@id/name@id:ref:...`); the server doesn't match on `sub`.

Not tested: rulesets on tags or on `refs/versioneer/*`, `vnr` itself inside a GitHub job, and the exchange of a real
GitHub token with a server (the server must be reachable from the job).

## Choices not yet confirmed by Kim

Made while building `vnr tag` (step 4, 2026-12-20):

- `prune` leaves markers alone for 7 days by default. GitHub lets a job wait up to 30 days for an approval, so a
  repository that uses approvals needs `--older-than 30`.
- `prune` needs `--feed`; it doesn't assume nuget.org, where a private package would look unpublished and its number
  would be freed. It reads feeds without credentials only, and only NuGet v3 ones.
- `--version` never deletes a young marker, unless `--older-than 0` says so: a feed takes a while to list a version
  that was just published.
- `prune` looks up only `package` when `--packages` isn't given, and says so before it changes anything.
- `check` treats lightweight release tags, prerelease tags and local differences as warnings, so it can run in CI.
- A tag that `create` makes itself is without `Versioneer-*` trailers, because no run released the version.
- `fetch` deletes a local-only release tag, as `vnr prepare` does, instead of keeping or refusing it.
- Every push and fetch of `vnr`, in the pipeline too, overrides the user's git settings that would push or delete other
  refs: `push.followTags`, `push.recurseSubmodules`, `fetch.prune`, `fetch.pruneTags` and a remote's `mirror`.
- Messages show a remote URL without its user name, password or token.

From the specification (C1 to C15), as amended by its review:

- **C1.** The numbering lives in `Versioneer.Domain` (`ReleaseNumbering`, `ReleaseRules`), shared with the server,
  whose private checks became wrappers; not a client copy.
- **C2.** `vnr conclude` fetches again and finds A again while holding the lease, instead of trusting `vnr prepare`'s
  outputs; it doesn't cross-check prepare's `{BaseVersion}`.
- **C3.** (Withdrawn: `vnr next` is removed, decision 13.)
- **C4.** A prerelease (and `none`) in a shallow clone takes the highest release on any history as A, with a log line,
  instead of failing; this lives in the catalog path shared by `vnr prepare` and `vnr conclude`. A prerelease on a
  hotfix branch still needs the full history.
- **C5.** Prereleases read online by default (one `ls-remote`, merged with the local refs); a failure warns and falls
  back to the local refs; `--offline` reads local refs only. A prerelease `vnr prepare` always writes the base fields.
- **C6.** `--analysis` and `--bump` exclude each other; with `--analysis` the commit message isn't read;
  `bumpAllowed: false` fails; the bump is sva's top-level `bump`. A bump from `--analysis` is ignored (logged) on a
  calendar scheme for every stage; an explicit `--bump` on a calendar scheme behaves as before (ignored on a stable
  stage, an error on a prerelease stage).
- **C7.** Without a run identity: a warning, no `Versioneer-Run` trailers, no re-run reuse, and `skipped` keeps the
  marker with a warning. The alternative, requiring `--run` for stable builds, wasn't taken.
- **C8.** The stable hotfix decision isn't stored on the lease: `vnr conclude --hotfix` takes `vnr prepare`'s
  `{Hotfix}`, else it decides again.
- **C9.** The tagger of markers and release tags is `GIT_COMMITTER_NAME`/`GIT_COMMITTER_EMAIL`, else `git config
  user.name`/`user.email`, else `vnr <vnr@users.noreply.invalid>`, with the time of the run's clock in UTC.
- **C10.** A second release of a commit is refused for a release tag and also for another run's marker at the commit,
  in `vnr prepare` and `vnr conclude`; `--force-version` allows it.
- **C11.** The marker refspec is `+<markerPrefix>*` (default `refs/versioneer/pending/`), narrower than
  `refs/versioneer/*`; fetches use `--no-tags`. The tag pattern is also a `versioneer.yml` key, `tagPattern`
  (review item 31), so the three commands agree.
- **C12.** The built-in `none` is matched lowercase and ordinally, and is always a prerelease, even when the stage file
  says `isStable: true` (with a warning).
- **C13.** Without a scheme the client numbers `three-part`; the server's stored scheme and patch step don't count, but
  `vnr prepare` fails when the lease's patch step differs from `patchStep` (review item 16; an error since Kim's
  review).
- **C14.** `vnr complete` takes `{Version}` and strips metadata; `--version` is optional, and a blank or prerelease
  version exits 0.
- **C15.** A namespace the remote hides from reads fails `vnr conclude` with exit 1 after a best-effort delete of the
  pushed marker.

From the review of the specification:

- Patch becomes none on `three-part` before any branching, also without A, so a first release with sva's `patch`
  works.
- The vector tests run only `lease-base/*` requests with a lease base and hotfix requests whose base is known,
  accumulate the stable versions into the taken list, compare the version and the error code only, mask prerelease
  timestamps, and list every excluded request with its reason (all 8 `calendar/*` cases are excluded; calendar
  numbering is covered by `ReleaseNumberingTests`).
- `{MarkerId}` and `vnr complete --marker`, and the `skipped` rule of decision 10; no `Versioneer-Run-Attempt` without
  an attempt from the CI system or `--run-attempt`.
- `LC_ALL=C` and `LANGUAGE=C` for the store's git calls; the remote is checked before a marker is fetched, so a
  missing ref is never fetched.
- Porcelain output is parsed without waiting for `Done`; `[rejected] (stale info|fetch first|already exists)` is
  `Taken`. Any other rejection is decided from the remote, read again: a race lost on the remote side comes back as
  `[remote rejected] (reference already exists)` or `(atomic transaction failed)`, so a reserve whose marker now
  holds another object is `Taken`, and anything else `Refused`; a complete reads the remote again once (also when
  fetching a ref it just listed fails) and decides again.
- UTF-8 without BOM on the streams of git calls with input; LF only; stdin is closed.
- git 2.31 at least; pushes use `--no-verify` (a build's pre-push hooks must not block pushing refs); `push.gpgSign`
  is not overridden. Tests isolate git (`GIT_CONFIG_NOSYSTEM=1`, an empty `GIT_CONFIG_GLOBAL`).
- The fence needs `min(ExpiresAt, HoldUntil)` at least 60 s ahead after the renew.
- Numbering errors become `FormatException` with `<Code>: <message>` at every call into the domain.
- The ways out in the moved messages are parameters; the client's say "set patchStep in versioneer.yml to 10 or 100",
  name release tags and markers instead of `vnr import`, and suggest `--hotfix false`.
- A re-run reuse refuses another commit than the reused entry's, and recomputes the line, the scheme, the hotfix flag
  and the metadata (`{FullVersion}`) from the current inputs; no trailers beyond the design's list.
- `{LineMoved}` = stable and (no A, or the target line above A's line).
- The README documents that CircleCI and Jenkins re-runs get new run IDs, and recommends `--run` there.
- `vnr complete` with the tag present and no marker compares the tag's `Versioneer-Run` with the run, and a mismatch
  is a warning (exit 0).

Made while building step 1:

- The ways out are one record, `ReleaseRemedies` (`Server`, `Client`), and `ReleaseNumberingInput` takes it as an
  optional last parameter (default `Client`). `ReleaseRules` also has `CheckHotfixLine` (the calendar "no room for
  hotfixes" refusal) and `IsHotfixPreviewCandidate`, so the server keeps its `VersionExists` branch.
- `ReleaseNumbering`: a stable hotfix without A is `HotfixNotAllowed`; a prerelease hotfix without A is an ordinary
  preview; prerelease entries in the taken list are ignored; the clock is truncated to whole seconds in UTC; forced
  versions have new wordings with the codes `RecordAsync` uses.
- Run identity: the attempt is optional (no default 1); `--run` needs at least three non-empty `/`-separated parts and
  no control characters (spaces allowed, for Jenkins job names); `--run-attempt` without a run is an error; an
  explicit `--run` takes the CI system's attempt. The host is the URL's authority in lower case (a port is kept);
  Azure's is authority plus path; Buildkite's attempt is `BUILDKITE_RETRY_COUNT` + 1. `vnr prepare` now sends the
  attempt to the lease API for Azure and Buildkite too.
- Naming: a tag pattern is a non-empty literal prefix and exactly one trailing `*` (`*` alone is refused, as the
  scoped `--prune` fetch would delete every local tag missing on the remote); a remote may not be blank, contain
  whitespace or start with `-`. Listings narrow markers to `<markerPrefix><tag prefix>*`.
- The catalog dedupes by version, preferring a release tag, then one in the history, then one with trailers; a
  lightweight tag takes the trailers of its version's marker at the same commit.
- `vnr complete --publish-outcome skipped` with `--marker` but without a run identity deletes only a marker that has no
  `Versioneer-Run`. Stale local markers are deleted when the remote has none.
- The fence compares with the real clock, not the run's (injectable) clock.
- On a calendar scheme a prerelease hotfix with A is `HotfixNotAllowed` with the server's text.
- `vnr complete`: without `-o` it prints nothing; a blank or prerelease version still writes the outputs (`Result`
  `nothing`); `MarkerMissing` and `TagElsewhere` exit 1 without outputs; `skipped` without a run identity and without
  `--marker` doesn't read the remote; a tag without a `Versioneer-Run` warns when the run is known.
- From the review of the build: a reused version gives no `{MarkerId}`; `skipped` with `--marker` also keeps a marker
  of another attempt; `success` completes only this build's marker (`CompleteResult.NotOurs`, exit 1); a stable
  `vnr prepare --hotfix true` fails with a patch step of 1 or without a release base.
- The store's types live in `Source/Versioneer.Client/ReleaseStore/` (namespace `Versioneer.Client.ReleaseStore`), not
  `Releases/`, which the `[Rr]eleases/` rule of `.gitignore` ignores (Kim, 2026-12-20).
- `vnr prepare` fails, with the lease released, when the lease's patch step differs from `patchStep` (Kim, 2026-12-20).

Made while removing `vnr next` and `vnr record` (decision 13):

- The shared helpers moved to `Builds` (outputs, commit, base, commit message, releasing a lease) and the stage to
  `StageResolver`; `ConcludeOptions` holds the options `NextOptions` had. The client's `NextAsync`, `RecordAsync`, their
  bodies and `Leases.RetryWhileHeldAsync` (the `409 LeaseHeld` wait only they used) are gone.
- A blank `--stage` or `--ref` counts as not given; a blank `--stage-file` given explicitly stays an error.
- `--stage` with a name `versioneer.yml` doesn't have is a stable stage of its own (as `vnr next --stage` was), and a
  prerelease with `--prerelease-format`; `--stage NONE` is such a stable stage, not the built-in `none`.
- `vnr prepare` uses the stage resolved like `vnr conclude` does (the configured stage's name for the lease, the logs
  and `{Stage}`), logs the same "Stage: …" lines, and sends the resolved ref, not only the CI system's, for deploy-key
  assertions. A stage file of an unconfigured prerelease needs no `--prerelease-format` in `vnr prepare`.
- The prerelease options are `vnr conclude`'s only, so `vnr prepare` sees a stable stage that `vnr conclude
  --prerelease-format` turns into a prerelease; the conclude then warns and releases the lease prepare took.
- `vnr conclude --force-version` on a stable stage reads no bump, analysis or base, as `vnr record` and
  `vnr next --force-version` (ADR 0020) did: it logs which of `--bump`, `--bump-input`, `--analysis`, `--base`, the
  metadata format and `--parameter` it ignores, and `{Bump}` and the marker's `Versioneer-Bump` are `none`. An
  analysis with `bumpAllowed: false` doesn't stop a forced release.
- The client's `SetLeaseBaseAsync`, `ListReleasesAsync`, `LeaseBaseBody`, `VersioneerApiException.RetryAfter` and the
  git tag listing (`Git.TagsAsync`, `MergedTagsAsync`) are removed: nothing in `vnr` calls them any more.

Made while removing `vnr latest` and `vnr status` (decision 13):

- Their verbs, `VersionCommands` and their options are deleted; the exit code 2 moved to `ImportCommand.NotFound`,
  its only user (gone with `vnr import`, below). The client's `LatestAsync`, `GetVersionAsync`, `ListVersionsAsync`
  and `GetPackageAsync`, and the models `LatestResponse`, `VersionEntry`, `VersionLookup`, `VersionPage` and
  `PackageResponse` with their `ClientJsonContext` entries, are removed: only these commands used them.
- Tests that read through them now read the server's API (`VnrFeedsTests`: `seen`, `observed`, `unknown` and
  `VersionNotFound`); `VnrTrustTests` shows an anonymous read with `vnr feeds list`; the `vnr` test of a server that
  can't be reached uses `vnr feeds list`, the one of a superfluous value `vnr feed-credentials remove`; `VnrTests`
  checks that `latest` and `status` are unknown verbs. The test of `vnr status` against a fake server
  (`FeedCommandsTests`) and the end-to-end test of `latest` and `status` (`VnrTests`) are deleted.
- `Test-AotSmoke.ps1` looks the imported version up through the server's API instead (since `vnr import` is gone, it
  imports through the API too, below).
- `ImportVerb` had a file of its own (`ImportVerb.cs`, as `PrepareVerb.cs` and `CompleteVerb.cs`; deleted with
  `vnr import`, below); the empty marker class `VersionVerbs` is gone.
- `vnr conclude` refuses a stable build whose analysis compared with another commit than the release base
  (`ReleaseBaseChanged`), instead of counting on from the dropped version, and one whose public API sva couldn't compare
  (`ApiNotCompared`), instead of sva failing itself. A prerelease goes on in both cases.
- The README's sample pipeline pushes with `spt push … --skip-duplicate`, so a re-run after a partial publish skips
  what is on the feed; the plan's §14 uses the README's step names (`Prepare`, `Complete`, an unnamed release step).

Made while removing `vnr import` (decision 13):

- Deleted: `ImportVerb`, `ImportCommand` with `NotFound` and `ImportOptions`, `Versioneer.Client/Import/`
  (`FeedImport`, `ImportSources`, `ImportList`, `FeedTarget`, `FeedImportCredential`: the feed, git tag and version
  list readers, and `vnr`'s own feed credential from `VERSIONEER_FEED_TOKEN` or `VERSIONEER_FEED_USERNAME` and
  `VERSIONEER_FEED_PASSWORD`), the client's `ImportAsync`, and the models `ImportBody`, `ImportedVersion`,
  `ImportResult` and `SkippedVersion` with their `ClientJsonContext` entries. `Program` no longer catches
  `FeedException`: nothing in `vnr` reads a feed any more. The `Git` helpers all stay (the release store uses them).
- `vnr feeds add` and `vnr feeds remove` resolve `--from` in `FeedCommands.Resolve`, which took over the feed part of
  `FeedImport.Resolve` and `ImportSources.ParseFrom` and returns `ResolvedFeed` (the client's `ImportSource`,
  renamed). Its texts no longer name import: `git:` and `file:` get the text of any source that isn't a feed
  (`'git:origin' isn't a feed. Use nuget-v3[:<url>], npm[:<url>], cargo-sparse[:<url>].`), and a source that doesn't
  fit the package says `npm isn't a feed for nuget/Acme.Tool: …` instead of `can't import into`.
- Tests: `FeedImportTests` and `GitTagImportTests` (client) and `VnrFeedImportTests` (server) are deleted, and so are
  the import tests of `FeedCredentialTests` (client), `VnrFeedCredentialTests` (server; its `vnr feed-credentials`
  test stays) and `VnrTests`, and the tag format, `--from`, URL credential and version list tests of
  `OutputAndKeyTests`. The feed resolution tests moved to `FeedCommandsTests`; `VnrTests` checks that `import` is an
  unknown verb. No test used `vnr import` only to set up server state.
- `Test-AotSmoke.ps1` imports its version list, and has the server fetch the npm feed (public, and private with the
  stored credential), through `POST …/versions:import`; the reads by `vnr` itself (public, with
  `VERSIONEER_FEED_TOKEN`, and `--dry-run`) are dropped. The public feed is imported into `semver/smoke-tool`, the
  package `vnr feeds` then adds and syncs, so the sync still finds nothing new.
- The server's texts no longer name `vnr import`: `ReleaseRemedies.Server` says "import the tags with their commits
  (versions:import with a git source), or record the versions with their commits (versions:record)", `PUT …/feeds`
  refuses a `git` or `file` source with "A git source isn't a feed: send its versions to versions:import instead.",
  and `versions:import` refuses to fetch one with "The server can't read git or file sources; send 'versions' in the
  request.". A code comment in `NextVersionService` no longer says `vnr` warns that tags need importing.
- Left as they are until the server shrinks: in `Versioneer.Feeds`, `FeedFetchPolicy.Permissive` and
  `FeedCredential.Of` (both now used by its tests only; `FeedImport` was their only other user) and `FeedSources.Git`
  and `.File` (now unused).
