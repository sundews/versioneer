# 0010. Each package has a versioning scheme; requests don't send a mode

Status: Accepted, 2026-11-27. Plan §3.2, §3.3, §5.1, §9, §10. Supersedes the mode rules in ADR 0002 and ADR 0009.

Note (2026-12-20): partly superseded by ADR 0024 and ADR 0025. The schemes, their lines and their bumps stay. A
package's scheme is `scheme` in `versioneer.yml` (default `three-part`), no longer stored on the server, on a claim or
by the first request, so `SchemeRequired`, `SchemeMismatch` and the audited change are gone, and so are
`versions:record`, `PUT …/line` and the package resource. The calendar's date is the runner's in UTC.

## Context

The request carried SPP's `mode`, which mixed two things:

- **The shape of the version.** `AutomaticLatestPatch` counts three parts, `AutomaticLatestRevision` four.
- **Skipping the counter.** `NoChange`, `AlwaysIncrementPatch`, `IncrementPatchIfStableExistForPrerelease`,
  `forceVersion` and `versionFormat` only format a version the client already has.

The plan listed the mode as a package setting, but it was only read from the request, so a misconfigured branch could
get four-part versions for a three-part package. The engine also hard-coded the line as `Major.Minor[.Patch]`, which
leaves no room for date versions, and those need different operations: there is nothing to bump.

## Decision

- **Each package stores a versioning scheme.** The scheme fixes the shape of the version, what a line is and which
  operations exist:

  | Scheme | Version | Line | Counter | Bumps | Line set by hand |
  |---|---|---|---|---|---|
  | `three-part` | `Major.Minor.Patch` | `Major.Minor` | Patch | `minor`, `major` | yes |
  | `four-part` | `Major.Minor.Patch.Revision` | `Major.Minor.Patch` | Revision | `patch`, `minor`, `major` | yes |
  | `calendar:<pattern>` | e.g. `calendar:YYYY.MM.N` gives `2026.11.0`, `2026.11.1`, … | The period, from the database clock in UTC | `N`, from 0 in each period | none | no |

  Calendar patterns are dot-separated parts: date parts (`YYYY`, `YY`, `MM`, `DD`, `MMDD`) from coarse to fine,
  ending in `N`. Numbers are never zero-padded: SemVer forbids leading zeros and NuGet strips them.
- **The scheme is checked against the ecosystem when it is set**, not on each request. `semver`, npm and Cargo allow
  only three-part versions, so `four-part` and a pattern such as `YYYY.MM.DD.N` are rejected there.
- **The scheme is set once**: explicitly (package settings, `versioneer.yml`, or a default on the claim), or by the
  first `next` request that sends a `scheme`. A request on a package without a scheme must send one
  (`400 SchemeRequired`). Later requests may still send `scheme` as a check; a mismatch fails with
  `409 SchemeMismatch`.
- **Changing the scheme** is a maintainer action and is audited. The new scheme's first version must sort above every
  allocated and observed version, so `three-part` → `calendar` works but `calendar` → `three-part` needs a major above
  the year.
- **`versions:next` takes no `mode`.** It always means "the next version in this package's scheme". `base` and `bump`
  are checked against the scheme: a calendar package rejects both (`409 OperationNotSupportedForScheme`), and so does
  `PUT …/line`.
- **The modes that skip the counter stay on the client.** SPP and `vnr` compute `NoChange`, `AlwaysIncrementPatch`,
  `IncrementPatchIfStableExistForPrerelease` and `versionFormat` locally, as SPP does today. `vnr` uses the same
  `Versioneer.Domain` code as the server. The existence check of `IncrementPatchIfStableExistForPrerelease` uses
  `GET …/versions/{version}`.
- **A forced version is recorded.** `POST …/versions:record` stores a stable version the client chose, so the counter
  counts it at once instead of waiting for a feed. It must fit the scheme (`422 VersionNotInScheme`), must not exist
  yet (`409 VersionExists`, except on a re-run of the same run), and moves the current line up when its line is above
  it. For calendar schemes it can't be in a future period.
- **The package resource reports the scheme and what it allows**, e.g.
  `{ scheme: "calendar:YYYY.MM.N", bumps: [], manualLine: false }`, so `vnr` can explain an unsupported command.

## Consequences

- Inside the server nothing about SPP changes: `three-part` and `four-part` map to `AutomaticLatestPatch` and
  `AutomaticLatestRevision`, and `VersionCalculator` still passes all of `Spec/test-vectors.json`.
- `Spec/bump-vectors.json` uses `scheme` instead of `mode`, and calendar cases are added.
- Calendar packages have no maintenance lines: a fix in December is `2026.12.x` whatever it fixes. The retried-bump
  safeguard doesn't apply. The rate limit counts per period.
- A prerelease built just before a period ends previews a version (`2026.11.4-u…`) that the next stable build won't
  get (`2026.12.0`). That is accepted: prereleases are previews.
- Reverses the ADR 0009 point that forced versions are returned but not recorded. The `patch` bump of ADR 0002 now
  belongs to `four-part`.
- Per-package time zones and ISO-week patterns are left for later.
