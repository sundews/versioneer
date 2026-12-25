# vnr

`vnr` is the client of [Versioneer](https://github.com/sundews/versioneer). It numbers a package build in CI from the
repository's release tags instead of asking a package feed for the last version, so a build doesn't wait for the feed
to list the previous package. It works for NuGet, npm, Cargo and other ecosystems.

A stable build first takes a lease from a Versioneer server, so two builds never get the same version. A prerelease
needs no server.

## Install

```
dotnet tool install -g Versioneer.Tool
```

On Windows (x64), macOS (Arm64) and Linux (x64 and Arm64, glibc 2.28 or later, and musl such as Alpine) `vnr` is a native
program, and installing it needs the .NET SDK 10 or later. Elsewhere, such as Windows on Arm64, it needs the .NET SDK 11.

## Use

| Step | Command |
|---|---|
| Take the lease, before the version is decided | `vnr prepare` |
| Reserve the version | `vnr conclude` |
| Tag the published version, or give it back | `vnr complete` |

`vnr <command> -?` shows the options. A complete workflow and the settings in `versioneer.yml` are in the
[documentation](https://github.com/sundews/versioneer#use-vnr-in-ci).
