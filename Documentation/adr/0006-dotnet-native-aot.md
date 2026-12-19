# 0006. .NET 11 with Native AOT for the server and `vnr`

Status: Accepted, 2026-11-26. Plan §12.

## Context

The candidates were .NET and Rust. .NET is the ecosystem of SPP and spt, has NuGet.Versioning, and the maintainer
works in it. Rust gives a smaller image, lower memory use and fast start-up. `vnr` must run without a .NET runtime,
since npm and cargo users won't have one.

## Decision

C# on .NET 11, published with Native AOT, for both the server and `vnr`. The server uses ASP.NET Core Minimal APIs on
`CreateSlimBuilder`.

Native AOT rules out runtime reflection and code generation, so:

- JSON only through source-generated `JsonSerializerContext`s (`JsonSerializerIsReflectionEnabledByDefault=false`).
- Npgsql with hand-written SQL; no EF Core.
- Configuration binding and options validation through their source generators.
- YAML through YamlDotNet's static context.
- UI through RazorSlices, since Razor Pages, MVC and Blazor aren't AOT-compatible.
- Every library sets `IsAotCompatible=true`, so trim and AOT analyzers run on every build, with warnings as errors.
- CI publishes the AOT binaries and runs a smoke test against them, because JIT-based unit tests don't show AOT-only
  failures.

## Consequences

- Image size, memory and start-up are close to what Rust would give; new replicas start almost at once (ADR 0007).
- Some libraries are off the table or need checking first. The Phase 0 spike (`Versioneer.Development.AotSpike`) records which ones
  publish without AOT warnings.
- Native AOT can't cross-compile between operating systems, so each OS and architecture is built on its own runner.
