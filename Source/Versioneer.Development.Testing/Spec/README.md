# Shared test cases

Versioneer and SPP each have their own copy of the versioning logic (implementation plan §5.3). These files are there to
keep the copies in agreement. `Versioneer.Domain.Development.Tests` runs both. SPP's tests run copies of them, in
`Source/Sundew.Packaging.Tool.Development.Tests/Spec` of Sundew.Packaging; its README there lists where SPP is meant to
differ (no calendar schemes, no `OutOfOrder`, and a `patch` bump of a four-part version is like `none`). **When a file
changes here, copy it there too.**

| File | Covers | Source |
|---|---|---|
| `test-vectors.json` | Modes, prerelease and metadata formats, prefix and postfix, force and format versions | **Generated** from SPP's `PackageVersioner`. Don't edit the cases by hand. |
| `bump-vectors.json` | Release numbering: versioning schemes, bumps, patch steps and hotfixes (ADR 0010, 0022, 0023, 0024) | Written by hand, since SPP has no schemes and no out-of-order rule |

`test-vectors.json` runs against `VersionCalculator` (`TestVectorTests`), and every request of `bump-vectors.json` against
`ReleaseNumbering` (`ReleaseNumberingVectorTests`), which `vnr conclude` numbers with. The server numbers nothing
(ADR 0025), so no case needs it or a database.

## Regenerating `test-vectors.json`

Needs a checkout of [Sundew.Packaging](https://github.com/sundews/Sundew.Packaging). By default the generator expects
it at `../Sundew.Packaging` relative to this repository; pass `-p:SundewPackagingRoot=<path>` otherwise. Run from
`Source/`. The second argument records the Sundew.Packaging commit in the file.

```powershell
dotnet run --project Versioneer.Development.SppVectorGenerator -- Versioneer.Development.Testing/Spec/test-vectors.json (git -C ../../Sundew.Packaging rev-parse --short=10 HEAD)
Copy-Item Versioneer.Development.Testing/Spec/*-vectors.json ../../Sundew.Packaging/Source/Sundew.Packaging.Tool.Development.Tests/Spec
```

To add a case, add it to `Versioneer.Development.SppVectorGenerator/Cases.cs` and regenerate.

## Reading `test-vectors.json`

- `knownVersions` are the versions SPP would find on its feed. In Versioneer they are the versions taken: the package's
  release tags and pending markers in git (ADR 0024).
- `expected.isValidNuGetVersion: false` marks output that SPP produces but NuGet can't parse. Versioneer must reject
  such a build instead of returning the version (see `prerelease-format/postfix-not-sanitized`).
- The file stays at patch step 1. SPP's modes that take nothing from the counter (`NoChange`, `AlwaysIncrementPatch`, …)
  are only here.

## Reading `bump-vectors.json` (format 3)

Each case has a `state` and runs its `requests` in order.

| In the state | Meaning |
|---|---|
| `scheme` | The package's scheme, e.g. `three-part` |
| `known` | The versions taken before the first request: release tags and pending markers, on any history |
| `patchStep` | The patch step (ADR 0023), 1 if it is missing |

| In a request | Meaning |
|---|---|
| `releaseBase` | The highest version taken on the build's history (ADR 0022), or `null` when none is. Always there. |
| `hotfix` | `true` when the build is a hotfix of its release base (ADR 0023) |
| `base` | The configured base version, used while there is no release base |
| `bump`, `isStable` | The bump, and whether the build is stable. Prereleases have the stage `dev`. |
| `at` | The time, instead of the file's `buildDateTime` |
| `expected` | The `version`, or the `error` code |

- The version of a stable request is taken for the requests after it. A release base that isn't taken yet counts as
  taken for its request.
- The bump applies to the release base. In `three-part`, `patch` means the next patch, like `none`.
- A stable build is `OutOfOrder` when a version taken in the target's `major.minor` is above the release base, or when
  versions are taken but there is no release base.
- In `three-part` the next ordinary patch is the boundary after the latest stable version in the line,
  `(patch / step + 1) * step`. The out-of-order rule ignores the base's room: the patches above the base and below the
  boundary after it, which hold the base's hotfixes. Other schemes count in ones whatever the step.
- A hotfix has the base's patch + 1. It is refused when the room holds a stable version (`HotfixRoomTaken`) or is full
  (`HotfixRoomFull`), and when the step is 1 or the scheme isn't `three-part` (`HotfixNotAllowed`). A minor or major bump
  refuses a stable hotfix (`HotfixNotAllowed`), but makes a prerelease an ordinary preview of the new line, as a `base`
  in a newer line does.
- A calendar scheme's line follows the clock: the bump and `base` are ignored.
- The expected versions are compared exactly, with the label time of a prerelease.

Format 3 (2026-12-20) replaced the server's state: `line`, `hasExpectedFeed`, `seenInLine`, `seenInLineBefore`, a
request's own `scheme` and the expected `line` and `lineMoved` are gone, `leaseBase` is `releaseBase`, and `hotfixBase: X`
is `releaseBase: X` with `hotfix: true`. The cases of the server's current line, its 24-hour rule for repeated bumps and
its stored scheme are deleted.
