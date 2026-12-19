# Shared test cases

Versioneer's server and SPP each have their own copy of the versioning logic (implementation plan §5.3). These files
keep the copies in agreement. Both test suites run them.

| File | Covers | Source |
|---|---|---|
| `test-vectors.json` | Modes, prerelease and metadata formats, prefix and postfix, force and format versions | **Generated** from SPP's `PackageVersioner`. Don't edit by hand. |
| `bump-vectors.json` | Versioning schemes, the current line and bump rules (plan §3.2, §3.3, ADR 0010) | Written by hand, since SPP has no bump or schemes |

In Versioneer, `Versioneer.Domain.Development.Tests` runs `test-vectors.json` against `VersionCalculator` and
`bump-vectors.json` against `NextVersionService` with an in-memory store. `Versioneer.Infrastructure.Development.Tests` runs
`bump-vectors.json` again against PostgreSQL, except the cases that need a settable clock: those that set `at`, and
the calendar schemes, whose line comes from the clock.

## Regenerating `test-vectors.json`

Needs a checkout of [Sundew.Packaging](https://github.com/sundews/Sundew.Packaging). By default the generator expects
it at `../../dev/Sundew.Packaging` relative to this repository; pass `-p:SundewPackagingRoot=<path>` otherwise. Run
from `Source/`. The second argument records the Sundew.Packaging commit in the file.

```powershell
dotnet run --project Versioneer.Development.SppVectorGenerator -- Versioneer.Development.Testing/Spec/test-vectors.json (git -C ../../../dev/Sundew.Packaging rev-parse --short=10 HEAD)
```

To add a case, add it to `Versioneer.Development.SppVectorGenerator/Cases.cs` and regenerate.

## Reading the cases

- `knownVersions` are the versions SPP would find on its feed. In Versioneer they are the package's allocated and
  observed versions (plan §3.2).
- `expected.isValidNuGetVersion: false` marks output that SPP produces but NuGet can't parse. Versioneer must reject
  such a request instead of returning the version (see `prerelease-format/postfix-not-sanitized`).
- In `bump-vectors.json`, each case starts from a package state (its `scheme`, or `null` for none) and runs its
  requests in order. A request sends the state's scheme unless it has its own `scheme`. `seenInLineBefore` overrides
  whether anything in the current line has been seen on a feed at the time of that request.
- A case with `hasExpectedFeed: true` describes a package whose expected feed has seen one of its stable versions
  before, so a repeated bump follows the feed rule (continue the line while nothing in it is seen) and not the 24-hour
  rule, which applies until the feeds have seen the package (plan §3.3). The harnesses record that as a stable version
  seen on the expected feed in a line no case uses (Versioneer: `0.0.1`, `BumpVectorRunner.SeenBeforeVersion`), so it
  changes none of the cases' lines or counters. A port of these cases needs the same setup.
- A request with `leaseBase` is made with the package's lease, whose release base is set to that version (`null`:
  none before the first release; ADR 0022): a stable request bumps from that version, without the repeated-bump rule,
  and a stable allocation above it in the target's `major.minor` (or, without a base, any stable allocation) is
  `OutOfOrder`. The harnesses take the lease, set the base and allocate with it (`BumpVectorRunner`).
- `patchStep` in the state is the package's patch step (default 1; ADR 0023). In `three-part` the next ordinary
  patch is the boundary after the latest stable version in the line, `(patch / step + 1) * step`, and the out-of-order
  rule ignores the base's room (the patches above the base and below the boundary after it), which holds the base's
  hotfixes. Other schemes count in ones whatever the stored step; the package settings refuse a step above 1 for them,
  so the harnesses write the column directly. A request with `leaseBase` and `hotfix: true` sets the base as a hotfix:
  its version is the base's patch + 1, and setting the base or allocating is refused with `HotfixRoomTaken`,
  `HotfixRoomFull` or `HotfixNotAllowed` (step 1, or a minor or major bump). A prerelease request with `hotfixBase`
  is made without a lease and names the release base the client found the build to be a hotfix of (2026-12-19): it
  previews the base's patch + 1 with its label and never moves the line, refused like a stable hotfix
  (`HotfixRoomTaken`, `HotfixRoomFull`, `HotfixNotAllowed` for step 1 or another scheme), except that a minor or major
  bump, or a `base` in a newer line, is an ordinary preview of the new line, and a base that isn't a known stable
  version (one only a git tag knows) is an ordinary preview (2026-12-20). `test-vectors.json` stays at step 1; SPP's `SppPatchStep` follows the same rules.
- SPP's modes that take nothing from the counter (`NoChange`, `AlwaysIncrementPatch`, …) are only in
  `test-vectors.json`: since ADR 0010 they are computed on the client.
