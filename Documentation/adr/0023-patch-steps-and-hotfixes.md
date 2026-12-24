# 0023. Patch steps leave room for hotfixes of older releases

Status: Accepted, 2026-12-19; amended 2026-12-19 (decisions 8 and 9: hotfix branches per stage, and hotfix previews
on prereleases). Extends ADR 0022 (its out-of-order rule becomes step-aware, and the lease carries a hotfix flag) and
plan §3.2 (the counter rule of `three-part`). SPP (`SppPatchStep`, `SppHotfix`) and `sva --max-bump` follow the same
rules. Cases: `Spec/bump-vectors.json` (`patch-step/*`); `PatchStepTests` and `LeaseTests` (domain),
`LeaseStoreTests` and `PackageStoreTests` (PostgreSQL), `LeaseApiTests` (server), `ReleaseBaseTests`, `RunTests` and
`NextStageFileTests` (client, scratch git repositories) and `VnrLeaseTests` (`vnr prepare`, `vnr next` and
`vnr conclude` against a real server).

Note (2026-12-20): with ADR 0024, `vnr prepare` and `vnr conclude` take the step from `patchStep` in `versioneer.yml`
instead of the package setting of decision 1 (`vnr prepare` fails when the lease's patch step differs from `patchStep`), and apply
the rules of decision 2 to release tags and pending markers through `ReleaseRules` and `ReleaseNumbering` in
`Versioneer.Domain`, which the server's checks now call too. The errors are the same codes, printed as
`vnr: HotfixRoomTaken: …` with exit 1 instead of `409`. The server keeps the package setting; `vnr next` is removed
by ADR 0024 (decision 13), and so is `vnr import`, which decision 9's warning about previewing hotfixes names. The
cases above are as they were then: `NextStageFileTests` became `StageResolverTests`, and `VnrLeaseTests` runs
`vnr prepare` and `vnr conclude` only.

Note (2026-12-20): partly superseded by ADR 0025, the server shrink. The package setting (decisions 1 and 3), the hotfix
flag and the patch step on the lease (decision 5) and the server's hotfix previews (`hotfixBase`, decision 9) are
removed. `patchStep` in `versioneer.yml` is the only place for the step, and `vnr prepare` no longer compares it with the
server's. The rules (decision 2), the counting, the detection on hotfix branches and the previews by `vnr` stay.

## Context

With leases (ADR 0022) a build of an older commit after a newer release is refused as out of order: when main has
released 1.3.1, a fix branched off 1.3.0 has no number left in line 1.3. The only way out was a new line from main or a
maintenance line one minor below, so an urgent fix of a released version couldn't be released as a patch of it.

The fix: a package can count its ordinary patches in steps of 10 or 100. Main releases 1.3.0, 1.3.10, 1.3.20, and the
patches in between are the *room* of the release below them: 1.3.11 to 1.3.19 for hotfixes of 1.3.10.

## Decision

1. **The step** is a package setting, `patch_step` (migration `0010_patch_step.sql`, `integer not null default 1`,
   checked to be 1, 10 or 100). A step above 1 needs `three-part`: four-part has its revision for hotfixes, and a
   calendar line follows the date. A step of 1 counts exactly as before and leaves no room.
2. **The rules**, shared by Versioneer, SPP and the tests:
   - `boundary(v) = (v.patch / step + 1) * step` (integer division); the *room* of a release A is the patches
     `A.patch + 1` to `boundary(A) - 1` in A's `major.minor`.
   - An **ordinary** patch is the boundary after the latest stable version on the line: after 1.3.0 comes 1.3.10,
     after the hotfix 1.3.11 comes 1.3.20, never 1.3.21. With step 1 that is latest + 1. A line starts at `.0` as
     before, and the step applies below 1.0 too. Prereleases preview the same number with their label.
   - A **hotfix** of the release base A is `A.patch + 1`. It is refused when A's room already holds a stable version,
     allocated or observed (a second hotfix branch off the same release), or when the room is full
     (`A.patch + 1 == boundary(A)`), and it can only be a patch (a minor or major bump is refused; `none` and `patch`
     are the same). With step 1 there is no hotfix.
   - `--force-version` and `versions:record` take any number, on the grid or not, as before.
3. **Package settings.** `PATCH /v1/packages/{eco}/{name}` takes `patchStep`; `400 InvalidRequest` for another value,
   for a scheme other than `three-part`, and for a package without a scheme (unless `scheme: three-part` comes in the
   same request). Changing the scheme away from `three-part` while the step is above 1 is `409 SchemeChangeRejected`
   unless the same request sets `patchStep: 1`. A change is audited as `package.patch-step`. `GET` and `PATCH` answer
   with `patchStep`. `vnr` has no command for package settings, so it has no option for the step.
4. **Counting** (`VersionCalculator`, a copy of SPP's `PackageVersioner`): `AutomaticLatestPatch` takes an optional
   step (default 1) and counts to the boundary after the latest. The server passes the package's step for
   `three-part` only; calendar schemes with three parts share `AutomaticLatestPatch` and count in ones. The other modes
   ignore the step. `Spec/test-vectors.json` is unchanged (step 1).
5. **The lease carries the hotfix** (migration 0010 adds `leases.hotfix boolean not null default false`):
   - `PUT …/leases/{id}/base` takes `{ baseVersion, baseCommit, hotfix }`. `hotfix: true` is `409 HotfixNotAllowed`
     without a base and when the package's step (as it counts: 1 for schemes other than `three-part`) is 1. Setting
     the base again needs the same flag (`409 LeaseBaseConflict` otherwise).
   - The lease responses carry `hotfix` and `patchStep` (the step as it counts), so the client knows whether to look
     for a hotfix.
   - **Ordinary** with base A: the out-of-order rule of ADR 0022 ignores stable allocations in A's room (A's own
     hotfixes, made on other branches): main continues above them. With step 1 the room is empty and nothing changes.
     The version is the boundary after the highest known version on the target line.
   - **Hotfix** with base A: the target line is A's, the version `A.patch + 1`, the current line doesn't move.
     `409 HotfixRoomFull`, `409 HotfixRoomTaken` (it lists the versions in the room) and `409 HotfixNotAllowed` (step 1,
     a calendar scheme, or a minor or major bump) refuse it. A re-run of the same CI run gets its version back.
   - `versions:next` answers with `hotfix`. Without a lease (`vnr next`, deploy keys) a stable request counts the
     ordinary way; there are no stable hotfixes without a lease. A prerelease may preview one (decision 9).
6. **`vnr prepare` detects the hotfix** on a hotfix branch (decision 8). After finding A, and only when the lease's
   `patchStep` is above 1, the build
   is a hotfix of A when a stable release R in A's `major.minor` with `R >= boundary(A)` exists whose commit HEAD isn't
   on the history of (`git merge-base --is-ancestor HEAD <R's commit>` fails): HEAD diverged from the line. R isn't on
   HEAD's history either, since A is the highest release there. When HEAD is on the history of such an R, the build
   is a stale run of an older commit, not a hotfix, and the out-of-order refusal stands. A release in A's own room
   (a hotfix of A on another branch) doesn't make the build a hotfix: it is an ordinary candidate from A. The releases
   come from the list with commits `vnr` reads already; with the tag fallback, from all tags matching `--tag-pattern`
   (one more git call, only when the step is above 1). `vnr` logs why the build is or isn't a hotfix, sends the flag
   with the base and writes `{Hotfix}` (`true` or `false`). On a prerelease stage it takes no lease and detects as
   decision 9 says. The releases at or above the boundary go to git in batches of 100
   (`git rev-list --ancestry-path ^HEAD <commits>`: anything listed means HEAD is on the history of one of them), not
   one git run per release. When git can't tell (a release's commit is missing from the clone), the build isn't a
   hotfix, so the out-of-order refusal stands.
   - **`--hotfix auto|true|false`** overrides the stage (amended 2026-12-19; the default is blank, which follows the
     stage as decision 8 says, and no longer means `auto`): `auto` detects also off a hotfix branch, `false` sends no
     hotfix, `true` sends one without looking (the server still refuses it with step 1 or without a base). When a
     branch off A released at or above `boundary(A)` and main doesn't contain that release (a squash merge), main's
     next ordinary patch is out of order: with `--hotfix false` (or simply off a hotfix branch) main bumps to a new
     line, as ADR 0022's way out of `OutOfOrder` says. The refusals `HotfixRoomFull`, `HotfixRoomTaken` and
     `HotfixNotAllowed` (minor or major) name that way out.
7. **`vnr conclude`** needs no new option for a stable build: the hotfix is on the lease. An empty `--bump` is fine
   for a hotfix. Its log line says "a hotfix of the release base", and `{Hotfix}` is also an output of `vnr next` and
   `vnr conclude`. Their `--hotfix` (decision 9) is for prereleases; a stable stage ignores it with a warning.
8. **Hotfix branches are set per stage** (2026-12-19, the user's decision), so main can never be taken for a hotfix:
   a release tagged on a branch that is later squash-merged or rebased isn't on main's history, so with detection on
   every build main looked diverged and, with step 10, silently released 1.3.1, 1.3.2, ... instead of 1.3.20.
   - A stage pattern (SPP's stage sources such as `SppProductionSource`, spt's `stage`/`stage-build` `--production`
     etc., a stage's `match` in `versioneer.yml`) may contain a named group `Hotfix`, e.g.
     `refs/(heads/release/.+|tags/release|heads/(?<Hotfix>hotfix/.+))`. When the stage is selected and the group took
     part in the match (even with an empty capture), the build is on a **hotfix branch**.
   - Detection runs only on a hotfix branch; everywhere else the build is ordinary. Without a `Hotfix` group no build
     is a hotfix unless it is forced (the user confirmed this default on 2026-12-19). `true`, `false` and `auto` keep their meaning and win over the stage; blank (the
     default of `SppHotfix`, `spt version --hotfix` and `vnr prepare`/`next`/`conclude --hotfix`) follows it.
   - The stage file gets a boolean `hotfixBranch` (`false` when absent; the schema stays 1, since old readers ignore
     it), which `spt stage`/`stage-build --stage-file` set from the selected stage's match. `vnr` with a stage file
     takes it from the file, also when the file names a `versioneer.yml` stage (found by name, not matched); `vnr next`
     without a stage file takes it from the `Hotfix` group of the `versioneer.yml` `match` it matched.
   - `vnr` logs why: "On a hotfix branch (stage production matched Hotfix)", "Not a hotfix branch (stage production
     matched no Hotfix group), so not a hotfix", "--hotfix auto: looking for a hotfix of the release base although not
     on a hotfix branch".
   - With step 1 nothing changes: a hotfix branch is an ordinary build (no error); an explicit `true` with step 1
     stays an error.
9. **Prereleases preview hotfixes** (2026-12-19, the user's decision, as SPP does): a hotfix branch off 1.3.10, while
   main has released 1.3.20, builds prereleases 1.3.11-<label>, not main's next ordinary 1.3.30-<label>.
   - `vnr next` and `vnr conclude` on a prerelease stage decide the hotfix like `vnr prepare` on a stable stage (the
     same `ReleaseBase` code, the per-stage rule and a `--hotfix auto|true|false` option, blank following the stage):
     on a hotfix branch (or with `--hotfix auto|true`), when the package's patch step as it counts is above 1, they
     find A on HEAD's history and detect. The step comes from `GET /v1/packages/{eco}/{name}` without a lease (its
     `patchStep`, counted as 1 for schemes other than `three-part`, and 1 for a package the server doesn't know).
     `vnr prepare` on a prerelease stage takes no lease (`none`) and, when the rule asks for detection, reads the step
     and, above 1, detects the same way, so `{Hotfix}`, `{BaseVersion}`, `{BaseCommit}` and `{BaseSource}` are
     truthful. When the rule doesn't ask (off a hotfix branch without `--hotfix auto|true`, or `--hotfix false`), all
     three commands call the server as little as before (`vnr prepare` not at all). When it asks and the step is 1,
     reading the step is the one extra request.
   - A hotfix preview is allocated by the server: `versions:next` for a prerelease without a lease takes
     `hotfixBase` (and `hotfixBaseCommit` when known) and answers A's patch + 1 with the prerelease label and
     `hotfix: true`. It checks it like a stable hotfix, minus the lease: a step above 1 and `three-part`
     (`409 HotfixNotAllowed` otherwise), the room not full (`409 HotfixRoomFull`) and holding no stable version
     (`409 HotfixRoomTaken`; prereleases in the room don't count). A stable request can't carry `hotfixBase`
     (`400 InvalidRequest`): the lease stays the only stable hotfix path. A base that isn't a known stable version of
     the package (allocated or observed), such as one only a release tag shows (the tag fallback), isn't refused: the
     prerelease is an ordinary preview, and `vnr` warns that importing the tags with their commits
     (`vnr import --from git`) lets it preview hotfixes (the user's decision, 2026-12-20).
   - A minor or major bump, or a base in a line above A's, is not refused on a prerelease: it is an ordinary preview
     of the new line (stable refuses, prereleases are previews). A patch bump is the hotfix.
   - A re-run of the same CI run gets the same prerelease number back, as before; `{Hotfix}` of `vnr next` and
     `vnr conclude` reports the prerelease hotfix too.

The pipeline of ADR 0022 stays. When `prepare`'s `hotfix` output is `true` on a stable stage, the version analysis
may be skipped (a hotfix is a patch whatever it finds) or run with `sva --max-bump patch`, which fails the build when
the change needs more than a patch. On a prerelease stage the analysis runs without the cap (amended 2026-12-19): a
minor or major bump there previews the new line (decision 9) rather than failing the job.

## Consequences

- An urgent fix of a released version can be released as its patch while main has moved on in the same line, without
  a maintenance line, and main's next ordinary patch stays above it.
- A step of 10 allows nine hotfixes of a release; 100 allows 99. A second hotfix branch off the same release is
  refused: a later hotfix is built from a commit that contains the first one (it then hotfixes that one, in its own
  room).
- Switching a package to step 10 continues at the next boundary (1.3.7 → 1.3.10); switching back to 1 continues at
  latest + 1.
- The numbers have gaps by design; tools that expect consecutive patches see them.
- A hotfix needs a lease, so only CI workflows with `vnr prepare` and `vnr conclude` (a workload identity) make them.
- A repository marks its hotfix branches in its stage patterns; without a `Hotfix` group no build is a hotfix unless
  forced, so a squash-merged branch release leaves main's next ordinary patch out of order (a clear refusal) instead of
  turning main into a hotfix of an older release.
- The prereleases of a hotfix branch show the number the stable hotfix will get, at the cost of one more read (the
  package's step) and the release list on a hotfix branch's prerelease builds; off hotfix branches nothing changes.

## Choices confirmed by the user on 2026-12-19

The user asked for patch steps and hotfixes (the plan doc's section "Patch steps and hotfixes"). These details were
the implementer's choices; the user confirmed them on 2026-12-19:

- Migration 0010 also adds `leases.hotfix`, rather than a separate migration.
- The problem codes `HotfixNotAllowed`, `HotfixRoomTaken` and `HotfixRoomFull`, all `409`; a missing base for a hotfix
  and step 1 are refused already at `PUT …/base`, and again at the allocation should the step change in between.
- The room check counts stable versions only, allocated or observed; prereleases in the room don't take it. The full
  room is reported before a taken one.
- A step above 1 on a package without a scheme is `400` unless `scheme: three-part` comes with it; leaving
  `three-part` with a step above 1 is `409 SchemeChangeRejected` unless `patchStep: 1` comes with it. The audit details
  are `{ "patchStep": "10" }`.
- The lease responses carry `patchStep` as it counts (1 for schemes other than `three-part`), which is how `vnr`
  learns the step; the package response carries the stored step.
- `vnr` treats the build as a stale run when HEAD is on the history of any release at or above the boundary, and as a
  hotfix only when it is on none; releases without a commit are not considered, and when a release's commit isn't in
  the clone (git can't tell) the build is not a hotfix: the server's out-of-order refusal stands, and
  `--hotfix true` overrides it.
- The way out for main taken for a hotfix is `vnr prepare --hotfix false` (with `auto` and `true`, like SPP's
  `SppHotfix`) plus a bump to a new line; a minor or major bump doesn't clear the hotfix flag by itself, and the
  detection doesn't try to tell main from a hotfix branch (for example by the branch name). (Replaced on 2026-12-19
  by decision 8, the user's: hotfix branches are marked per stage, and blank `--hotfix` follows the stage.)
- The tag fallback lists all tags matching `--tag-pattern` on any branch for the detection.
- `{Hotfix}` is also an output of `vnr next` and `vnr conclude`; the re-run of a hotfix reports `hotfix` only while
  the request names its still-held hotfix lease.
- A hotfix counts against the line's rate limit like any stable allocation.
- `VersionCalculator.Calculate` throws `ArgumentOutOfRangeException` for a step other than 1, 10 or 100.
- `vnr` gets no `--patch-step` option, since it has no command that changes package settings.

## Choices of decisions 8 and 9, confirmed by the user on 2026-12-20

Decisions 8 and 9 are the user's (2026-12-19). These details of how they are built were the implementer's choices;
the user confirmed them on 2026-12-20 and changed the third:

- `vnr` reads the step without a lease from the existing `GET /v1/packages/{eco}/{name}` (no new endpoint); a package
  the server doesn't know counts as step 1, so it previews nothing.
- The request fields are `hotfixBase` and `hotfixBaseCommit`. The commit is checked for its form only (40 or 64 hex
  digits), not against the commit stored with the base; a commit without a base is `400 InvalidRequest`.
- A hotfix base that isn't a known stable version of the package, such as one only a git tag knows (the tag
  fallback), is an ordinary preview with a warning from `vnr`, not a refusal (changed by the user on 2026-12-20; it
  was `409 HotfixNotAllowed`).
- The server checks the scheme and the step before it looks at the bump, so with step 1 a hotfix base with a minor
  bump is refused rather than previewed as a new line; `vnr` sends no base with step 1 unless `--hotfix true`, which
  fails on the client first.
- "A build on a newer line" is a `base` (`--base`, `base` in `versioneer.yml`) in a line above A's; the server
  decides, and `vnr` logs "Not a hotfix preview of A: the build starts a new line".
- `--hotfix true` on a prerelease fails on the client (before `versions:next`) when the step is 1 or no release base
  is on the history. On a stable stage `vnr next` and `vnr conclude` ignore `--hotfix` with a warning.
- `vnr next` and `vnr conclude` also got `--tag-pattern`, the tag fallback for A as in `vnr prepare`; the spec only
  asked for `--hotfix`.
- Detection on a prerelease needs the full history as `vnr prepare` does (a shallow clone fails), but only when it
  looks; `vnr prepare` on a prerelease stage then writes the base it found even when the build isn't a hotfix.
- Prereleases aren't stored, so a re-run gets the same number (A's patch + 1) and, with `{DateTime}` in the label, a
  new timestamp, as ordinary prereleases always did.
- The refusals of a hotfix preview, and `vnr`'s detection log on a prerelease ("build the prerelease (vnr next or
  vnr conclude) with --hotfix false"), name `--hotfix` of `vnr next` and `vnr conclude` as the way out, where a
  stable hotfix names `vnr prepare --hotfix false`.
- In the sample workflows the version analysis now also runs on a hotfix branch's prereleases (its `baseCommit` is
  set), without `--max-bump patch`: the cap needs `hotfix == 'true'` and `isStable == 'true'`, so a patch previews
  the hotfix and a minor or major previews the new line (decision 9), as `vnr conclude` sends it.
- `PrepareCommand.ParseHotfix` became `Hotfixes.Parse` (returning blank, `auto`, `true` or `false`); an invalid value
  says that blank follows the stage.
