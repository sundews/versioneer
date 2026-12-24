# 0020. `vnr next --force-version` records the forced version

Status: Accepted, 2026-12-14. Plan §3.2, §9. Extends ADR 0010 and ADR 0019.

Note (2026-12-20): `vnr next` and `vnr record` are removed by ADR 0024 (decision 13). A forced version goes to
`--force-version` of `vnr prepare` and `vnr conclude`, which reserves it under the lease on a stable stage, and a
prerelease stage still ignores it. As here, the bump (`--bump`, `--bump-input`, `--analysis`), `--base`, the metadata
format and `--parameter` are ignored and logged, and the outputs and the marker carry the bump `none`.

## Context

spt workflows force a version with the secret `SPP_FORCE_VERSION_IF_SET`, passed to the version step on every run and
blank unless someone sets it. With `vnr next` as the version step, a forced version would otherwise need a second
step, `vnr record`, and a condition on the secret; leaving it out of Versioneer would let the counter hand out the same
version again.

## Decision

- **On a stable stage, `vnr next --force-version <version>` records the version as `vnr record` does instead of
  allocating one.** It uses the record endpoint (`versions:record`): only stable versions, the version must fit the scheme and not lie in a
  future period, and a version that exists already fails the run (`VersionExists`). A re-run of the run that recorded
  it gets it back, as with any allocation.
- **A prerelease stage ignores the forced version** and allocates as usual, saying so: CI passes the secret to every
  run, and a feature branch must not record the release's version before the release build does.
- **A blank value is none**, including `""` and `''`, because CI expands an unset secret to an empty string, so the
  option can always be passed.
- **The stage is resolved as without the option** (matched, chosen with `--stage`, or from the stage file, ADR 0019),
  with the same errors, and names the record. Its literal metadata (or `--metadata`) is added to a version without
  metadata; the metadata format isn't applied. `--bump`, `--bump-input`, `--base`, the metadata format and
  `--parameter` don't apply, and `vnr` says that it ignores them.
- The outputs are those of `vnr next`, with the bump `none`.

## Consequences

- A workflow passes `--force-version` to `vnr next` unconditionally, as it does to spt's `--force-version`. Unlike
  spt's, it takes a version only, not a format such as `{Major}.{Minor}.99`, and an invalid one fails the run.
- The counter counts a forced version at once: when it is in the current line or above, the next allocation comes
  after it.
- Forcing a prerelease version fails; force prereleases with `spt version` on builds that Versioneer doesn't version.
- A re-run gets the forced version back only with a run identity (OIDC, a deploy key in CI); a run that already got
  another stable version fails, as with `vnr record`.
