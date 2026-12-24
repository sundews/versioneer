# 0009. Allocation details settled in Phase 1

Status: Superseded by ADR 0025, 2026-12-20 (accepted 2026-11-27). Plan §3.3–§3.5, §12.1. Extended ADR 0002 and ADR
0007. The point on modes without a line was superseded by ADR 0010.

Note (2026-12-20): the server allocates nothing any more (ADR 0025); `vnr` recognises a re-run by the trailers of its
marker or release tag (ADR 0024). The package row stays the lock unit, now for the leases (ADR 0022). Invalid versions
and unknown placeholders are still refused, by `vnr` with the same codes.

## Context

Building the allocation engine raised questions the plan and the test cases didn't answer.

## Decision

- **The package row is the lock unit.** `next` locks the package row with `SELECT … FOR UPDATE`, not a row per line.
  The current line, the last bump and the last prerelease timestamp live on the package, and moving the line must be
  atomic with the allocation. Requests for different packages still run in parallel.
- **A re-run is recognised by `(package, run identity)`**, not `(package, line, run identity)`. A re-run of a bump
  must get the bumped version back even if the line has moved again since. It is checked before any other rule.
- **Only the automatic modes have a line.** `IncrementPatchIfStableExistForPrerelease`, a valid `forceVersion` and a
  valid `versionFormat` take nothing from the counter, like `NoChange` and `AlwaysIncrementPatch`. They reject a
  bump, and their stable versions are returned with `allocated: false` but not recorded.
- **The retried-bump window** (24 hours, packages without an expected feed) counts from the bump that moved the line.
- **Invalid versions are rejected.** If the computed version isn't valid in the package's ecosystem (SPP's unsanitized
  postfix in a prerelease format, a four-part version for `semver`), the request fails with `422 InvalidVersion`
  instead of returning it.
- **Unknown placeholders** in a format fail with `400 InvalidFormat`, where SPP throws.

## Consequences

- One package can't allocate in two lines at the same moment; at CI rates that doesn't matter.
- Fixed-mode versions don't raise the counter until an expected feed observes them.
- Requests for the same package from one CI run (e.g. a matrix) all get the same stable version.
