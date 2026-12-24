# 0021. Versioneer records the commit of each version; the release base comes from Versioneer

Status: Accepted, 2026-12-15; the release base (decision 5, the watermark of decision 4, decisions 8 and 9, the
pipeline and the consequences about the watermark) is superseded by ADR 0022, which finds the release base and
allocates under a package lease. Plan §3.3, §9, §10.2, §14. Extends ADR 0002 and ADR 0013; adds a claim to the access
tokens of ADR 0014 and commits to the git import of ADR 0016. Cases: `Spec/bump-vectors.json` (`release-base/*`);
`vnr`'s in `ReleaseBaseTests` (client, scratch git repositories) and `VnrTests` (end to end, against a real server).
Note (2026-12-20): `vnr next` and `vnr record` are removed by ADR 0024 (decision 13); `vnr prepare` and
`vnr conclude` replace them, so decisions 7 and 9 describe what they sent. The server's endpoints are unchanged.
`vnr import` is removed too (ADR 0024, decision 13): the git import of decision 3 and the consequence about importing
the tags again describe it as it was; `vnr` reads the release tags themselves, and `versions:import` still takes
commits until the server shrinks.
Note (2026-12-20): partly superseded by ADR 0025. The server stores no versions and so no commit per version, and the
list of releases is gone; a version's commit is the one its marker and release tag point to (ADR 0024). The lease still
takes the build's commit, and the check against the OIDC token's `sha` (decision 2, as ADR 0022 changed it) stays.

## Context

A build that analyses its change (`sva --projects`, Sundew.ChangeAnalysis) compares HEAD with the last release to
choose the bump, and the bump must apply to that release's line. Until now the last release was found from a release
tag. The user (2026-12-15): "I don't like that the release tag matters ... we need to know the last commit that had a
version number and there could be multiple commits in between. But relying on tags introduces the critical section
issue again." A tag is pushed after the build, so two builds in flight can both see the same old tag, and a build that
failed after allocating leaves no tag at all. Versioneer already serializes allocations per package (ADR 0009); it
only lacked the commit each version was built from.

The user's decision: "Versioneer records the commit, go ahead". The details below are the implementer's choices and
are **unconfirmed by the user**.

## Decision

Versioneer stores the commit of every stable version it allocates, records or imports, and lists the releases with
their commits; `vnr` finds the release base from that list instead of from tags.

### Server

1. **Migration `0008_commits.sql`** adds `commit_sha` to `allocations` and to `observations` (imports live there),
   with a check (lower-case hex, 40 digits for SHA-1 or 64 for SHA-256) and an index on `(package_id, commit_sha)`.
   A client may send upper case; it is stored in lower case. An abbreviated or malformed commit is `400
   InvalidRequest` (an import skips the version with the reason `InvalidCommit`).
2. **The commit of a request** is the OIDC token's `sha` claim when the caller authenticated with OIDC and the token
   has one (GitHub and GitLab map `sha`; `ClaimMap:commit` maps it for other issuers), otherwise the body's `commit`.
   When both exist and differ, the token's wins without an error: it is what the job checked out. The token's commit
   travels in Versioneer's access token as the claim `sha`, like `run` (ADR 0014). `versions:next` stores it with a
   stable allocation, `versions:record` (and so `vnr next --force-version`, ADR 0020) with the recorded version, and a
   re-run gets the allocation back with its commit. Prereleases store nothing: they are not recorded.
3. **`versions:import`** stores the commit each version carries (`versions[].commit`), when the source knows it:
   for git tags the tagged commit (peeled, `^{}`). Other sources send none. A re-import adds a commit to a version
   imported without one; a missing commit never removes a known one.
4. **`GET …/versions` lists the releases** with `stable=true` and/or `withCommit=true`: the allocations and the
   imported or observed versions, one entry per version, newest version first, up to `limit` (default 100, at most
   1000), without paging. Each entry adds `commit` (an allocation without one takes the commit an import of the same
   version knows; when imports disagree, the first one imported wins), `seen` (`feed_seen_at` is set, or the version
   is observed on an expected feed; for a package without expected feeds, observed on any feed or import, since then
   nothing shows a push better. With expected feeds an import from git tags, a file or another feed doesn't count, as
   in ADR 0017: a tag can exist for a version whose push failed) and `allocationId` (`null` for a version that was only observed; its `id` is then 0, its `status`
   `observed`). The database filters, orders and limits a stable list. The
   response adds `hasExpectedFeeds` and `latestAllocationId`, the package's highest allocation ID (0 for none), read
   before the list. Without those filters the list is the allocation list it was (by allocation, `before` paging,
   `status` and `stage` filters), with the new fields; `before`, `status` or `stage` together with the filters is `400`.
   The largest `limit` is 1000 in both forms (was 500).
5. **`versions:next` takes the release base**: `commit`, `analysisBase` (the version the analysis compared with),
   `lineBase` (the newest stable version whose commit is an ancestor of HEAD; `analysisBase` stands in when it is
   missing) and `watermark` (the `latestAllocationId` the client listed). On a stable request with a release base:
   - Under the package lock, after the re-run check, a stable allocation with an ID above the watermark fails the
     request with **`409 StaleBase`**, whose problem lists those allocations (`allocations: [{ allocationId, version,
     commit }]`, the oldest 20; the message ends with "and more" when there are more). A stable request with a
     release base but without a watermark is `400 InvalidRequest`: counting it as 0 would make every retry stale. The
     client lists again and retries.
   - The target line is the release base's line bumped by the bump: `none` keeps it; `patch` keeps it in
     `three-part` (every stable build is a new patch there anyway) and moves to the next patch line in `four-part`;
     `minor` and `major` as before. The repeated-bump rule doesn't apply: a retried build has the same base and lands
     in the same line, and a build after a release has that release as its base.
   - The number is the next free one in the target line, from the allocated and observed versions as before; in the
     release base's own line it is also above the base, so a base Versioneer never saw (a tag) is never handed out
     again. A maintenance branch that bumps into a line main already used takes the next free number there (no error;
     `vnr` warns).
   - The current line moves when the target line is above it, and the last bump is updated as before.
   - A calendar scheme rejects a release base with `400 InvalidRequest` (it has no bumps). `base` together with a
     release base is `400 InvalidRequest`: `base` names a maintenance line, the release base a release.
   - A prerelease ignores the release base and the watermark and is computed as before, except that `patch` on
     `three-part` is no bump (the pipeline passes the analysis' bump to every stage, and a prerelease never moves the
     line); without a release base `three-part` still rejects `patch`.
   - Without a release base the request behaves exactly as before; every existing case still passes.
6. `NextVersionResult` and the record's answer add `commit`, the commit stored with the version.

### `vnr`

7. **The commit `vnr` sends.** `next`, `record` and `next --force-version` send `commit`: `--commit` (a full commit
   name, or a revision git resolves in the working directory; anything else fails the run), else `git rev-parse HEAD`,
   the commit that is checked out and built and whose history `vnr base` searched, else (outside a repository) the
   CI's commit (`GITHUB_SHA`, `CI_COMMIT_SHA`, `BUILD_SOURCEVERSION`, `BUILDKITE_COMMIT`, `CIRCLE_SHA1`, `GIT_COMMIT`
   for Jenkins and any other CI; a value that isn't a full commit name is ignored with a warning); none otherwise.
   When the CI's commit isn't HEAD (a job that checks out another ref), `vnr` warns; a server that takes the commit
   from the OIDC token (decision 2) still records the CI's. Prereleases send it too; the server ignores it there.
   `vnr record` logs the commit it sends and where it came from, and warns outside CI without `--commit`, since git's
   HEAD may be later than the commit the version was built from. `import` has no request-wide
   commit (the API has none): git tags carry the commit they point to, a JSON version list may give `commit` per
   version, and feeds send none.
8. **`vnr base`** (short `ba`) finds the release base:
   - It needs the build's repository and fails on a shallow clone (`git rev-parse --is-shallow-repository`): "fetch
     the full history (actions/checkout fetch-depth: 0)".
   - It lists the releases (`stable=true&withCommit=true&limit=1000`; a package the server doesn't know has none) and
     picks the first, newest version first, whose commit is an ancestor of `--ref-commit` (default `HEAD`; `git
     merge-base --is-ancestor`, so a commit the clone doesn't have is not one). With expected feeds only `seen`
     versions count.
   - Otherwise the highest stable tag on that history matching `--tag-pattern` (a git glob, default `v.*`; the
     version is what follows the pattern's text before its first wildcard, so `v.1.2.3` is 1.2.3), with the tag's
     commit (peeled fully, also for a tag of a tag).
   - Past the first 16 releases it lists HEAD's history once (`git rev-list`) instead of asking git per release. When
     the list holds 1000 releases and none is on the history, it warns that an older release on it isn't seen.
   - It prints `<version> <commit>` (`-split` in PowerShell, `read` in a shell), or writes the formats `{Version}`,
     `{Commit}`, `{Source}` (`versioneer` or `tag`), `{Package}`, `{PackageId}`, `{Ecosystem}`, `{DQ}` and `{NL}`
     with `-o`/`--output-file`; it logs its choice to standard error. Before the first release it prints nothing,
     writes the formats with empty values (so CI outputs are set and empty), logs "No release yet" and exits with 0.
9. **`vnr next --analysis-base <version>`** (short `-ab`):
   - Blank (also `""` and `''`) is none, so CI can always pass the base's output. A prerelease stage ignores it with
     a log line; `--force-version` on a stable stage records and lists it among the ignored options. With a calendar
     scheme, a prerelease version or something that isn't a version it fails before asking the server; `--base`
     with it fails (`base` in `versioneer.yml` is ignored with a log line).
   - It lists the releases with commits (seen or not) and takes the newest whose commit is an ancestor of the
     build's commit (the commit it sends). The line base is the newer of that version and the analysed base; when it
     is the released one, it warns: "<A> (commit <short>) was released after the analysed base <v>; the bump applies
     to <A>, which can raise the version more than needed but never too little." Without a commit or a repository
     the analysed base is the line base; a shallow clone fails as in `vnr base`.
   - It sends `commit`, `analysisBase`, `lineBase` and the list's `latestAllocationId` as `watermark`. On `409
     StaleBase` it logs the newer allocations, lists again and retries, up to 5 attempts; then it fails with
     "Other runs kept allocating stable versions of <package> ... gave up after 5 attempts. Run the job again."
   - With it, `--bump patch` is accepted on `three-part`; without it `three-part` still rejects `patch`. When the
     option is given but there is no release base to apply the bump to (a prerelease stage, or a blank value before
     the first release), `patch` on `three-part` is no bump, with a log line; without a configured scheme `vnr` sends
     `patch` and, if the server answers `OperationNotSupportedForScheme`, asks again without it.
   - A build commit the clone doesn't have is treated like no history: the analysed base is the line base.
   - After an allocation, when the version's line has other versions whose commits aren't on the build's history,
     it warns that the version is the next free number in that line (decision 5); only when the build's commit is in
     the clone, since otherwise every version would look foreign.

The CI pipeline becomes: checkout with the full history, `spt stage`, restore, `vnr base`, `sva --projects --since
commit:<sha> --base-version <version>`, `vnr next --stage-file … --bump <bump> --analysis-base <version>`, build, test,
`spt push`. A release tag is no longer needed; one may still be pushed for people.

## Consequences

- The release base no longer depends on tags or on who pushes them, so builds in flight can't both bump from the
  same old release unnoticed: the watermark turns that race into a retry.
- Versions allocated before this change, and imports from registries, have no commit. `vnr base` falls back to tags
  until a version with a commit is on HEAD's history; importing the git tags again adds their commits (`vnr import
  --from git --tag-format v.{Version}` for SPP's tags; the import's default format is `v{Version}`).
- With expected feeds, an allocated version that is not yet seen is not a release base (it may be in flight or a gap);
  without expected feeds every stable version counts.
- The bump applies to the newest release on the build's history, which can raise the version more than the analysis
  alone would, never less. That includes a release that was allocated but never published: when a build allocates
  1.3.0 from 1.2.3 with a minor bump and fails before the push, a fix on top of it bumps from 1.3.0 again and gets
  1.4.0, and line 1.3 is never published. The repeated-bump rule of ADR 0017 continued the line in that case; it is
  not applied here because a newer release on the history can only be skipped safely when nothing that consumers saw
  is in it, which an in-flight build can't show yet. Unconfirmed by the user.
- The list of releases has no paging; a client that needs more than 1000 versions with commits gets the newest 1000,
  and `vnr` warns when none of them is on the history.
