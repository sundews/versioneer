# 0011. Import and watch versions from each package manager through feed sources

Status: Superseded by ADR 0025, 2026-12-20 (accepted 2026-11-27). Plan §4, §4.1, §5.2, §9, §13. Extended ADR 0003.

Note (2026-11-30): extended by ADR 0016, which records how the first three sources, the fetch guard and server-side
fetching were built.
Note (2026-12-20): `vnr import` is removed by ADR 0024 (decision 13), with the `git` and `file` sources and its own
feed reads: existing releases are their release tags. The server's `versions:import` (an uploaded list or a server
fetch) and watching stay until the server shrinks.
Note (2026-12-20): superseded by ADR 0025, the server shrink: the feed sources, `versions:import` and watching are
removed. Nothing of Versioneer reads a registry any more.

## Context

Import and feed watching were designed around NuGet: `vnr import --from <feed>` and a NuGet v3 watcher. Versioneer is
meant for npm, Cargo, PyPI and others too. A package moving to Versioneer needs its existing versions imported, or
the counter could hand out a version the registry already has. Registries differ in how they list versions, which
versions they keep hidden, and which version numbers they refuse to reuse.

## Decision

- **A feed source is one adapter per registry protocol.** It lists the versions of one name. Import and watching use
  the same adapter, and the server and `vnr` share the code (a `Versioneer.Feeds` library, Native AOT, no reflection).

  | Source | Registries | Lists | Counts as taken | For ecosystems |
  |---|---|---|---|---|
  | `nuget-v3` | nuget.org, Azure Artifacts, GitHub Packages, MyGet, BaGet | flat container `{id}/index.json` | unlisted versions | `nuget` |
  | `npm` | npmjs, GitHub Packages, Azure Artifacts, Verdaccio | the full packument: `versions` and `time` | unpublished versions (still in `time`; npm never allows them again) | `npm`, `semver` |
  | `cargo-sparse` | crates.io, alternative registries (`sparse+https://…`) | the sparse index file for the name | yanked versions | `cargo`, `semver` |
  | `pypi-simple` (later) | PyPI, devpi, Artifactory | the JSON Simple API (PEP 691) with PEP 700's `versions` | yanked releases | `pypi` |
  | `maven` (later) | Maven Central, Nexus, Artifactory | `maven-metadata.xml` for `groupId:artifactId` | everything listed | `semver` |
  | `oci` (later) | Docker Hub, GHCR, ACR | `/v2/{name}/tags/list`, paged | tags that parse as versions | `semver` |
  | `git` (`vnr` only) | any remote | `git ls-remote --tags`, with a tag format such as `v{Version}` or SPP's `v.{Version}` | every matching tag | all |
  | `file` (`vnr` only) | a local file | one version per line, or JSON | everything listed | all |

- **Everything the registry won't accept again is imported**, not just the listed versions. Prereleases are imported
  for the history but, as before, only stable versions raise the counter. Deleted versions that a registry no longer
  lists can't be seen; a reuse attempt then fails at push, which ADR 0001 already tolerates.
- **Versions are parsed by the package's ecosystem.** Versions that don't parse are skipped and reported, never fatal.
  Versions outside the package's scheme (ADR 0010) are kept: they belong to no line, but they still count for
  `VersionExists` and for the rule that a new scheme must continue above every existing version.
- **The source name defaults to the package name**, normalized by the source, and can be set. A `semver/my-tool`
  package can import from npm `@acme/my-tool` and from crates.io `my-tool`.
- **The public instance fetches only from an allow-list** of public registries (nuget.org, npmjs, crates.io, and
  PyPI, Maven Central, Docker Hub and GHCR once their sources exist). It follows no redirects off the list, never
  connects to private addresses, and limits size and time. Everything else is imported with `vnr`, where the
  credentials already are. Self-hosted instances configure their own allow-list and may store read-only credentials.
- **One import endpoint.** `POST …/versions:import` with `versions` stores an uploaded list (from `vnr`). Without
  `versions` the server fetches the source itself, allow-list permitting. Import needs a maintainer and is idempotent;
  the response gives counts and the skipped versions with reasons.
- **The current line** is set from the highest imported stable version when the package has a scheme but no line.
  Import never sets the scheme; it returns a `suggestedScheme` from the shapes it saw (`four-part` when four-part
  versions are present, else `three-part`).
- **On package creation** the server imports from every expected feed it may fetch, as before, for every source.

## Consequences

- Moving an npm or Cargo package to Versioneer is one `vnr import` (or nothing, for a public package), as for NuGet.
- `vnr` reads private registries with the developer's or CI's own credentials; the public instance never needs them.
- Observations get a state (`listed`, `unlisted`, `yanked`, `unpublished`) and a published time when the registry
  gives one.
- `pypi-simple` waits for the `pypi` ecosystem. `maven` and `oci` only feed `semver` packages until those ecosystems
  exist.
