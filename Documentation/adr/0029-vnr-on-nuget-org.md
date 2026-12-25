# 0029. vnr on nuget.org

Status: Accepted, 2026-12-26 (Kim: publish `vnr`, fix Alpine first, then switch Sundew.Reactive to the package).

## Context

`vnr` is packed as a dotnet tool, one Native AOT package per RID (ADR 0013), but the packages stayed build artifacts
(ADR 0028). Sundew.Reactive's pipeline therefore built `vnr` from `main` in every run, so any push to Versioneer changed
how other repositories release.

The Linux packages had a problem too. They were linked on the CI runner and needed its glibc. On Alpine NuGet picks
`linux-x64` over `any`, and that program can't start there.

## Decision

1. **Every build of `main` publishes `Versioneer.Tool` to nuget.org**: a prerelease `X.Y.Z-u<time>-ci`, or the stable
   version for a release. This is what the other Sundew repositories do. It replaces "a release publishes none of its
   packages" in ADR 0028.
2. **Trusted publishing.** nuget.org has a policy for `sundews/versioneer` and `dotnet.yml`. The only secret is
   `NUGET_USER`, the name of the nuget.org account.
3. **The package for the RID is there before the package that points to it.** `dotnet tool install` fails on a RID whose
   package is missing. `Source/Build/Push-Packages.ps1` checks that all packages are built, pushes those of the RIDs,
   waits until nuget.org has them, and only then pushes `Versioneer.Tool`. It can run again after a failure.
4. **A release tags its version after nuget.org has it.** The image and the packages are one job, so one outcome
   decides about the tag. A release therefore waits for the macOS build. Deploying a prerelease (`=> publish`) doesn't:
   its packages are published by a job of their own, and a release is deployed by one of its own. The image's `latest`
   moves after the wait for nuget.org, since a higher version may be released meanwhile.
5. **Linux packages are cross-built in the containers .NET itself is built in**, which have old root file systems, for
   `linux-x64`, `linux-arm64`, `linux-musl-x64` and `linux-musl-arm64`. CI runs the program on glibc 2.28 and on Alpine.
6. **CI installs what it publishes.** `vnr-check` installs the tool from the packages on Windows, on Linux x64 and Arm64,
   and on Alpine. For macOS the job that builds the package runs the program from it.

## Consequences

- Repositories pin a line, such as `0.1.*`, and get its patches. A minor version may change the command line, as long as
  the major version is 0.
- Installing needs the .NET SDK 10 or later: older ones don't know tools with packages per RID.
- On platforms without a package of their own (Windows Arm64, macOS x64) NuGet takes `any`, which needs the .NET SDK 11.
- The packages have no debug symbols; they would be three times as large.
