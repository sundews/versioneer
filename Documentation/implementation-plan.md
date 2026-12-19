# Versioneer – Design & Implementation Plan

> Revision 14, 2026-12-12. Phase 5: feed credentials (ADR 0018).
> Revision 13, 2026-11-30. Phase 5: expected feeds and the feed watcher (ADR 0017).
> Revision 12, 2026-11-30. Phase 5 started: `Versioneer.Feeds` with the `nuget-v3`, `npm` and `cargo-sparse`
> sources, the fetch guard, `vnr import` from feeds and server-side fetching in `versions:import` (ADR 0016, §4.1).
> Revision 11, 2026-11-30. Phase 6's image, compose and deployment templates built (ADR 0015); self-hosting is
> described in `Documentation/self-hosting.md`.
> Revision 10, 2026-11-29. Phase 4's trusted publishing built; details in ADR 0014 (§7.1). spt gets no
> `--versioneer` option: `vnr next` gives the version to the build (§10.3, §13, §14).
> Revision 9, 2026-11-29. Phase 3's `vnr` done; details settled while building it are in ADR 0013 (§4.1, §7.2, §10,
> §12).
> Revision 8, 2026-11-27. Server language decided: .NET 11 with Native AOT (§12). Scaling across VMs (§12.1).
> No feed fallback for stable builds (§11). Protected names via GitHub org (§6.3). Provider-neutral hosting, public instance on Azure (§12).
> Phase 1 done; details settled while building it are in ADR 0009 (§3.3, §3.4, §3.5).
> Revision 7: each package has a versioning scheme (`three-part`, `four-part`, `calendar:<pattern>`) and requests no
> longer send a mode (§3.2, ADR 0010). Import and watching from every package manager through feed sources (§4.1,
> ADR 0011). Phase 2 done; details settled while building it are in ADR 0012 (§7.2, §9).
> Decisions marked **(decided)** were agreed in design discussions. Decisions marked **(proposed)** still need sign-off.

## 1. Problem

Sundew.Packaging.Publish (SPP) and `spt stage-build` work out the next version by asking a NuGet feed for the latest
version (`ILatestPackageVersionCommand` / `IPackageExistsCommand` in `Sundew.Packaging/Versioning`). That causes two problems:

1. **Indexing latency.** A stable build has to wait for nuget.org to index the package it just pushed (`spt await`).
   If it doesn't, the next build reads a stale "latest" and calculates a duplicate version.
2. **NuGet-only.** Other ecosystems (npm, cargo, PyPI, containers, plain zip artifacts) can't use it.

Versioneer is the **source of truth for version numbers**. It hands out versions immediately and stores no packages.
Feed watching is asynchronous and never blocks a build.

Versioneer runs as a **public instance** and can also be **self-hosted** **(decided)**. Both use the same container
image; the differences are configuration.

## 2. Does this already exist?

Not as a whole. The parts that exist:

| Category | Examples | Why it isn't enough |
|---|---|---|
| Build-number counters | [increment.build](https://github.com/CS6/increment.build), [buildnumber.dev](https://github-redirect.dependabot.com/ldiqual/buildnumber.dev), [liejuntao001/buildnumber](https://github.com/liejuntao001/buildnumber), Azure DevOps `counter()`, TeamCity counters | One integer per key. No semver lines, stages or prerelease formats, no name ownership, no feed awareness. |
| Semver bump APIs | [samuelngs/semver](https://github.com/samuelngs/semver), [SemVerProvider](https://github.com/MisterGoodcat/SemVerProvider), [vbump](https://beta.pkg.go.dev/github.com/christle/vbump), [next_semver](https://docs.rs/crate/next_semver/1.0.0), [bump-api](https://hub.docker.com/r/saidsef/bump-api) | Mostly small or stale personal projects. No multi-tenancy, no OIDC. |
| Git-derived versioning | [GitVersion](https://gitversion.net/docs/), Nerdbank.GitVersioning, MinVer, semantic-release | Versions are tied to one repo's history. No cross-repo ownership. Shallow clones and concurrent tags are problematic. |

**An honest alternative:** SPP already tags `v.X.Y.Z` on stable builds. For a package built from one repo, reading the
latest tag would also avoid indexing latency. Versioneer is worth building for: ecosystem-neutral versioning, packages
versioned from several repos or pipelines, name ownership, atomic allocation under concurrent builds, and auditing.

## 3. Versioning model

### 3.1 A counter that only goes up and may have gaps **(decided)**

In SPP's `PackageVersioner`, prerelease versions never consume a number. `AutomaticLatestPatch` reads the latest
*stable* `Major.Minor.*` and adds 1. The prerelease is made unique by the `u{DateTime}-{Stage}-{Postfix}` suffix. Only
**stable** builds take a number from a counter.

Versioneer hands out a stable version and forgets about it. There are **no leases, no commit, no abort, no expiry, and
no callback from the build**. If a build fails after getting `1.2.5`, then `1.2.5` is a permanent gap and the next build
gets `1.2.6`.

| Situation | Result |
|---|---|
| Two stable builds run at the same time | They get `1.2.5` and `1.2.6`. Nothing blocks. |
| A build fails, is cancelled or crashes | Its number becomes a gap. No cleanup is needed. |
| A build script behaves badly | Nothing to clean up, nothing locked. |
| The job is re-run | It gets the **same** version back (§3.4). |

### 3.2 Versioning schemes and what the client sends **(decided, ADR 0010)**

Each package has a **versioning scheme**. It fixes the shape of the version, what a *line* is (the part of the
version the counter runs inside) and which operations exist. The client doesn't send SPP's `mode`.

| Scheme | Base the client sends | Line | Result | Bumps |
|---|---|---|---|---|
| `three-part` | `1.2`, or nothing (current line). A patch number, if sent, is ignored, as in SPP. | `1.2` | `1.2.<latest+1>` | `minor`, `major` |
| `four-part` (nuget only) | `1.2.3`, or nothing | `1.2.3` | `1.2.3.<latest+1>` | `patch`, `minor`, `major` |
| `calendar:<pattern>`, e.g. `calendar:YYYY.MM.N` | nothing | the period, e.g. `2026.11`, from the database clock in UTC | `2026.11.<latest+1>`, from `0` in a new period | none |

- Calendar patterns are dot-separated date parts (`YYYY`, `YY`, `MM`, `DD`, `MMDD`), coarse to fine, ending in `N`.
  Numbers are never zero-padded. The scheme is checked against the ecosystem when it is set: `semver`, npm and Cargo
  allow only three parts.
- The scheme is set once: in the package settings, in `versioneer.yml`, from a default on the claim, or by the first
  `next` request that sends `scheme`. Without one the request fails (`400 SchemeRequired`). Later requests may send
  `scheme` as a check (`409 SchemeMismatch`). Changing it is a maintainer action, and the new scheme must continue
  above every existing version.
- Internally `three-part` and `four-part` are SPP's `AutomaticLatestPatch` and `AutomaticLatestRevision`, so
  `VersionCalculator` and the SPP test vectors are unchanged.
- NuGet writes a zero revision as three parts: the first `four-part` version in line `1.2.3` is `1.2.3` (= `1.2.3.0`).

SPP's other modes take nothing from the counter, so they **stay on the client** (ADR 0010):

| SPP option | Where it is computed |
|---|---|
| `NoChange`, `AlwaysIncrementPatch`, `versionFormat` | Locally in SPP or `vnr`, which uses the server's `Versioneer.Domain` code |
| `IncrementPatchIfStableExistForPrerelease` | Locally; the "exists" check uses `GET …/versions/{version}` |
| `forceVersion` | Locally, then recorded with `POST …/versions:record` so the counter counts it at once |

The counter rule:

```
latest(line) = max( allocated stable versions in the line,
                    stable versions observed in the expected feeds (§4) )
stable       = latest + 1                  (or the base as-is when the line is empty, matching SPP;
                                             0 in a new calendar period)
prerelease   = latest + 1 with the -u{DateTime}-{Stage}[-{Postfix}] suffix. It is not recorded as an allocation.
```

- **Patch steps (ADR 0023).** A `three-part` package may count its ordinary patches in steps of 10 or 100 (the package
  setting `patchStep`, default 1): `latest + 1` becomes the boundary after the latest, `(latest.patch / step + 1) *
  step`, so 1.3.0, 1.3.10, 1.3.20, and the patches in between (1.3.11 to 1.3.19) are the room for hotfixes of the
  release below them. With step 1 the boundary is `latest + 1`, as above. A hotfix, made under a lease marked as one by
  `vnr prepare`, is the release base's patch + 1 and is refused when its room already holds a stable version or is
  full. Calendar and `four-part` schemes count in ones. A hotfix is only looked for on a stage's hotfix branches (the
  `Hotfix` group of its pattern) unless `--hotfix` says otherwise, and a prerelease on a hotfix branch previews the
  base's patch + 1 with its label (`versions:next` with `hotfixBase`, no lease; 2026-12-19).

- Prereleases build on the last *allocated* stable version, so `1.2.7-u…-dev` matches the stable version that comes
  next (`1.2.7`).
- Versions observed in the feeds raise the counter. If someone pushes `1.2.9` by hand, Versioneer won't hand out a
  duplicate afterwards.

### 3.3 Bump and the server-stored current line **(decided)**

Each package has a **current line** stored in Versioneer, e.g. `1.2`. It is set by the import or by the first stable
allocation. The client can then **leave out the base**, and can ask for a new line with a separate **`bump`** setting:
`none` (the default), `minor` or `major`; `four-part` also allows `patch` (§3.2). The bump is kept separate from the
scheme: the scheme says how numbers are counted *inside* a line, and the bump says whether to *start a new* line.
Calendar schemes have neither a base nor a bump: the line moves with the date.

| Request | Effect |
|---|---|
| No base, `bump: none` | Use the current line: `1.2.<latest+1>` |
| `bump: minor` | Move the line to `1.3` and return `1.3.0` |
| `bump: major` | Move the line to `2.0` and return `2.0.0` |
| Base above the current line (someone raised the csproj version) | Use it and move the line up |
| Base below the current line (a hotfix on `release/1.2` while the line is at `2.0`) | Use it; the line stays where it is. Maintenance branches keep working. |
| Any prerelease, including a prerelease with a bump | Computed as a preview (`2.0.0-u…-dev`). **Never moves the line.** |

Two safeguards:
- **A bump is a one-off request, not workflow config.** If `bump: major` sat in the workflow, every release build would
  bump the major. The client takes the bump from the current run instead:
  - a commit-message regex, like SPP's build promotion (`=> release`), e.g. `=> major`;
  - a manual workflow input;
  - or `vnr next --bump major`.
- **Retried bumps don't bump twice.** If nothing in the current line has been seen on a feed yet, a repeated bump of
  the same kind continues that line. A failed `2.0.0` followed by another `bump: major` gives `2.0.1`, not `3.0.0`.
  This feed rule has no time limit, so it only applies once the expected feeds have seen the package: at least one
  stable version of it on one of its expected feeds (ADR 0017). For packages without an expected feed, and for those
  whose expected feeds haven't seen a stable version of them yet, a repeated bump within 24 hours of the last one is
  treated the same way, and one after 24 hours bumps again.

Edge cases, settled while writing `Spec/bump-vectors.json` (ADR 0002):
- A bump applies to the current line, not to a lower base sent by the client.
- A package with no line yet needs a base for its first request.
- A bump the scheme doesn't have is rejected: `patch` in `three-part`, any bump in a calendar scheme
  (`409 OperationNotSupportedForScheme`, ADR 0010).

Settled while building Phase 1 (ADR 0009):
- ~~Fixed modes have no line and their versions aren't recorded.~~ Superseded by ADR 0010: those modes are computed on
  the client, and a forced version is recorded with `versions:record`.
- The 24-hour window for a retried bump without a feed counts from the bump that moved the line.
- A computed version that isn't valid in the package's ecosystem is rejected (`422 InvalidVersion`), e.g. SPP's
  unsanitized postfix in a prerelease format.

The release base comes from Versioneer, not from tags (ADR 0021, ADR 0022): every stable version stores the commit it
was built from (the client's `commit`, which must match the OIDC token's `sha`), and
`GET …/versions?stable=true&withCommit=true` lists the releases with their commits. A stable build holds the package's
lease while it finds its release base A (the highest stable version on HEAD's history, `vnr prepare`), runs the
version analysis against A, and allocates with the lease (`vnr conclude`): the bump applies to A, without the
retried-bump rule, and a stable allocation above A in the target's `major.minor` fails with `409 OutOfOrder`. Leases
are first come, first served; a held lease lapses 120 s after its last renewal and ends at its hold time. Stable
allocations without a lease wait (`409 LeaseHeld`) while another run holds one. ADR 0021's watermark and `StaleBase`
are retired.

### 3.4 Same version on re-runs

An allocation is keyed on `(package, run identity)` (ADR 0009). The run identity comes from the OIDC token (e.g.
GitHub `repository_id` + `run_id`), or from the run ID the client sends with a deploy key. Not keyed on the line: a
re-run of a bump must get the bumped version back even if the line has moved again since.

- A re-run of the same CI run gets the same version back.
- If the first attempt had already pushed before failing, the re-run's push hits a duplicate. That is handled by
  `--skip-duplicate` / `SppSkipDuplicate=true`.
- A *new* run gets a new number.

### 3.5 Other rules

- **Rate limit:** a per-line limit (per period, for calendar schemes) (default 60 stable allocations per hour) stops a looping pipeline from turning
  `1.2.5` into `1.2.900`. It is counted in the database inside the allocation transaction, so it holds across all
  server instances (§12.1).
- **Prerelease uniqueness:** `{DateTime}` comes from the **database clock**, not the clock of whichever server instance
  handles the request. The last prerelease timestamp is stored for each line. If two prerelease requests in one line
  produce the same string within one second, the second one is pushed forward by a second. The last timestamp is
  stored per package, so prerelease requests also briefly lock the package row.
- **Publish order:** concurrent stable builds may publish `1.2.6` before `1.2.5`. "Latest" still resolves correctly.
  Workflows that care can keep a `concurrency:` group, which no longer has to wait for indexing.

## 4. Expected feeds **(decided)**

Builds never report back. Instead, a package can list the **feeds its versions are expected to be pushed to**, per
stage. Versioneer watches them in the background. **Feeds are not needed for correctness**: the counter comes from the
database. Feeds provide:

1. **Seen/gap status** of each allocated version, for the history, the UI and `vnr await`.
2. **Versions pushed outside Versioneer**, which raise the counter (§3.2).
3. **Safe re-bumps** (§3.3).

```yaml
package: nuget/Sundew.Packaging.Publish
expectedFeeds:
  - { type: nuget-v3, url: https://api.nuget.org/v3/index.json, stages: [production, integration] }
  - { type: nuget-v3, url: https://www.myget.org/F/sundew-dev/api/v3/index.json, stages: [development] }
  # other packages, e.g.:  { type: npm, url: https://registry.npmjs.org, name: "@acme/tool" }
  #                        { type: cargo-sparse, url: https://index.crates.io }
coVersionedIds: [Sundew.Packaging.Tool, PaketLocalUpdate]
```

- **How it watches:** after a stable allocation, Versioneer checks the feed with backoff: 1 min, 5 min, 15 min, 1 h,
  6 h, 24 h. If the version still isn't there, it is marked as a `gap`; it changes to `seen` if it shows up later. A
  daily sync of each package's version list catches versions pushed outside Versioneer.
- **Sources:** each feed has a source type (§4.1), which says how its versions are listed.
- **Public feeds only on the public instance**, from an allow-list of registries (§4.1). A package on a private feed
  shows its seen/gap status as `unknown`, which is harmless. A self-hosted instance may also store **read-only**
  credentials for internal feeds.
- **Importing existing versions** of public packages is done by the server when the package is created. Anything
  else is imported by the client: `vnr import` runs where the feed credentials already are, and uploads only the
  version list.

### 4.1 Feed sources per package manager **(decided, ADR 0011)**

A feed source is one adapter per registry protocol that lists the versions of one name. Import and watching use the
same adapter, and the server and `vnr` share the code (`Versioneer.Feeds`).

| Source | Registries | Lists | Counts as taken | For ecosystems |
|---|---|---|---|---|
| `nuget-v3` | nuget.org, Azure Artifacts, GitHub Packages, MyGet, BaGet | flat container `{id}/index.json` | unlisted versions | `nuget` |
| `npm` | npmjs, GitHub Packages, Azure Artifacts, Verdaccio | the full packument: `versions` and `time` | unpublished versions (still in `time`; npm never allows them again) | `npm`, `semver` |
| `cargo-sparse` | crates.io, alternative registries (`sparse+https://…`) | the sparse index file for the name | yanked versions | `cargo`, `semver` |
| `pypi-simple` (later) | PyPI, devpi, Artifactory | the JSON Simple API (PEP 691) with PEP 700's `versions` | yanked releases | `pypi` |
| `maven` (later) | Maven Central, Nexus, Artifactory | `maven-metadata.xml` for `groupId:artifactId` | everything listed | `semver` |
| `oci` (later) | Docker Hub, GHCR, ACR | `/v2/{name}/tags/list`, paged | tags that parse as versions | `semver` |
| `git` (`vnr` only) | any remote | `git ls-remote --tags` with a tag format, e.g. `v{Version}` or SPP's `v.{Version}` | every matching tag | all |
| `file` (`vnr` only) | a local file | one version per line, or JSON | everything listed | all |

- **Everything the registry won't accept again is imported**, not only listed versions. Prereleases are imported for
  the history; only stable versions raise the counter (§3.2). Deleted versions a registry no longer lists can't be
  seen; reusing one fails at push, which gaps already tolerate (§3.1).
- **Versions are parsed by the package's ecosystem.** Ones that don't parse are skipped and reported, never fatal.
  Versions outside the package's scheme are kept: they belong to no line, but count for `VersionExists` and for
  changing the scheme (§3.2).
- **The source name defaults to the package name** and can be set, e.g. a `semver/my-tool` package that imports from
  npm `@acme/my-tool` and crates.io `my-tool`.
- **The current line** is set from the highest imported stable version when the package has a scheme but no line.
  Import never sets the scheme; it returns a `suggestedScheme` (`four-part` if four-part versions were seen, else
  `three-part`).
- **Server-side fetching is allow-listed.** The public instance fetches only from public registries: nuget.org, npmjs,
  crates.io, and PyPI, Maven Central, Docker Hub and GHCR once their sources exist. No redirects off the list, no
  private addresses, size and time limits. Self-hosted instances configure their own list.

```powershell
vnr import -p nuget/Sundew.Base --from nuget-v3                                       # nuget.org when no URL is given
```

```powershell
vnr import -p semver/acme-tool --from npm:https://npm.pkg.github.com --name @acme/tool --dry-run
vnr import -p semver/acme-tool --from cargo-sparse --fetch-on-server                   # the server reads crates.io
```

```powershell
vnr import -p semver/acme-tool --from git:origin --tag-format "v{Version}"                # Phase 3: git and file
```

## 5. Domain model

### 5.1 Entities

- **Account**: a user or an organization. Organizations have members with roles (`owner`, `maintainer`, `reader`) and
  may have **verified domains** (§6.3).
- **Identity**: a sign-in method linked to a user (GitHub, Microsoft, Google, GitLab, or a self-host OIDC provider).
  One user can link several. Linking only happens explicitly while signed in, **never automatically by matching email**.
- **Name claim**: `(ecosystem, pattern)` owned by an account. Created implicitly with the first trust policy or deploy
  key for that name (§6). May set a default scheme for new packages.
- **Package**: `(ecosystem, name)` under a claim. Settings: scheme (§3.2), current line, expected feeds, co-versioned IDs, rate
  limit. Packages are created automatically on the first `next` request under a claim.
  - *Co-versioned IDs*: SPP/spt workflows version one "versioning project" and apply that version to every package in
    the solution via `GlobalVersion`. The package carries those sibling IDs. They are protected by the same claim and
    included in feed watching.
- **Allocation**: package, line, version, full version, stage, bump, run identity, actor (policy or deploy key), CI run
  URL, created at, feed status (`allocated` / `seen` / `gap` / `unknown`).
- **Observation**: package ID, version, feed, state (`listed` / `unlisted` / `yanked` / `unpublished`), published at
  (when the registry gives it), first seen at.
- **Trust policy, deploy key**: see §7.
- **Audit event**: allocations, line changes, configuration changes, sign-ins.

### 5.2 Ecosystems

Each ecosystem plugs in a version parser and validator, name normalization, the feed sources it accepts (§4.1), and a manifest writer (§10).
It also says which schemes it accepts (§3.2): `nuget` accepts all of them; `semver`, `cargo` and `npm` only
three-part versions (`three-part`, and calendar patterns with three parts).

| Ecosystem | Names | Versions | Feed sources (§4.1) |
|---|---|---|---|
| `nuget` (v1) | case-insensitive | NuGet.Versioning: 4-part revision, SemVer 2 | `nuget-v3`, `git`, `file` |
| `semver` (v1, generic) | case-sensitive | strict SemVer 2.0 | `npm`, `cargo-sparse`, `git`, `file`; later `maven`, `oci` |
| `cargo` (v1.x) | crates.io rules (`-` and `_` count as the same) | SemVer 2 | `cargo-sparse`, `git`, `file` |
| `npm` (v1.x) | lowercase, `@scope/name` | SemVer 2 | `npm`, `git`, `file` |
| `pypi` (later) | PEP 503 | PEP 440 (different prerelease format, e.g. `1.2.5.dev20261124`) | `pypi-simple`, `git`, `file` |

### 5.3 Versioning logic is copied, with shared test cases **(decided)**

SPP's formatting and mode logic (`PackageVersioner`, `NamedFormatString` formats) is **re-implemented in
`Versioneer.Domain`**, used by the server and by `vnr` (which computes the modes that skip the counter, §3.2),
not shared as a library. The server is now .NET too, but SPP targets `netstandard2.0`, depends on NuGet.Protocol and
Sundew.Base, and isn't AOT-annotated, so a copy is still simpler than a shared package. SPP keeps its own copy for
offline local builds (§11).

To keep both producing the same versions there are two test-case files in
`Source/Versioneer.Development.Testing/Spec/`, run by both the server's and SPP's tests:
- **`Spec/test-vectors.json`** is **generated from SPP's actual code** by `Versioneer.Development.SppVectorGenerator`. It covers every
  mode, prerelease and metadata format, prefix and postfix, force and format versions. Regenerate it when SPP changes.
- **`Spec/bump-vectors.json`** is written by hand, because SPP has no bump. It covers the line and bump rules in §3.3.

Supported formats: `{Stage} {DateTime} {DateTimeValue} {Prefix} {Postfix} {Metadata} {Parameter}`.

### 5.4 Stage matching stays on the client

Regex stage matching contains feed URLs and push secrets, so it stays in the CI tool. The client sends only the
*result*: `stage`, `isStable`, the format strings, prefix, postfix, metadata, parameter and bump.
When spt matched the stage already (`spt stage --stage-file`), `vnr next --stage-file` reads that result instead
of matching again; `versioneer.yml` still supplies the stage's formats (ADR 0019).
`vnr next --force-version` records a forced version on a stable stage like `vnr record` (ADR 0020).

## 6. Names: claims and protected names

### 6.1 Claims are created with trust policies **(decided)**

There is no separate "claim a name" step. Creating a trust policy (§7.1) or a deploy key (§7.2) for a name or prefix
claims it for the account. The claim fails if it conflicts with the rules below.

### 6.2 Patterns and conflict rules

- Patterns are an exact name or a prefix: `Sundew*` (which also covers `SundewFoo`) or `Sundew.*`. They are matched
  case-insensitively, after the ecosystem's name normalization.
- A prefix needs **at least 4 characters before the `*`**.
- A claim can't overlap another account's claim.
- Claims are **per ecosystem by default** **(decided)**: each registry is its own namespace. A claim can cover all ecosystems (`*:Sundew*`), which applies the right
  normalization to each, e.g. npm `sundew*`, cargo `sundew*`.
- **Public instance, names already in a public registry:** claiming a name or prefix that covers packages which
  already exist in the registry needs evidence that you own them. The preferred evidence is a repository URL in the
  package metadata that points to a GitHub org where you are a verified owner (checked through GitHub sign-in with
  `read:org`). Otherwise the claim goes to manual review. Names not used yet in any registry are first come, first
  served.
- **Self-hosted:** none of the registry checks apply. Admins assign names. The protected-names list (§6.3) is
  configurable and can be turned off.

### 6.3 Protected names: well-known names require a verified domain or GitHub org **(decided)**

Some name patterns belong to well-known organizations, e.g. `Microsoft*`, `AWSSDK*`, `Google.*`. These may only be
claimed by an account that has proven it controls the matching domain. The list ships with the server in
[`Source/Versioneer.Server/protected-names.yaml`](../Source/Versioneer.Server/protected-names.yaml) and can be extended.

```yaml
- name: Microsoft
  domains: [microsoft.com]
  patterns:
    nuget: ["Microsoft*", "System.*", "Azure.*", "NuGet*"]
    npm:   ["@microsoft/*", "@azure/*", "typescript"]
```

**Exception for existing community packages:** brand patterns also cover community packages, e.g. a `Facebook.*`
wrapper that isn't made by Meta. An account that proves registry ownership of such an *existing* package (§6.2) may
claim that exact name. The exception never covers a prefix or a name that doesn't exist yet.

**Can this be done?** Yes. Matching the email domain alone isn't enough, though. A verified `@microsoft.com` address
proves the person works there, not that they speak for the company, and any employee could then lock out the real
owner. Both of these are therefore required:

1. **The organization verifies the domain** with a DNS TXT record (`_versioneer.microsoft.com TXT "versioneer-verification=<token>"`).
   This proves control of the domain. It is checked when the domain is added, and again regularly.
2. **The person creating the claim** is an `owner` of that Versioneer organization **and** has a verified email at that
   domain from their sign-in provider:
   - **Google:** `email_verified` plus the `hd` (hosted domain) claim.
   - **Microsoft Entra:** a work account whose email domain is verified in its tenant (the `xms_edov` optional claim).
   - **GitHub:** a verified email in the user's GitHub email list.

An organization with a verified domain can also let users with a verified email at that domain join as `reader`
automatically.

**Open-source projects without their own domain** can prove ownership through GitHub instead **(decided)**. An entry
in the list may name GitHub organizations as well as, or instead of, domains:

```yaml
- name: Serilog
  githubOrgs: [serilog]
  patterns:
    nuget: ["Serilog*"]
```

- The person creating the claim must be an **owner** (role `admin`) of that GitHub organization. This is checked with
  GitHub sign-in and the `read:org` scope (`GET /user/memberships/orgs/{org}`).
- The organization is pinned by its **numeric GitHub ID** when the list is loaded, so renaming the org, or someone
  re-registering a freed name, doesn't hand over the claim.
- Membership is re-checked regularly, like DNS records. If the person stops being an owner, the claim stays with the
  Versioneer organization, but new claims under the entry need another owner.
- This only applies to entries that list `githubOrgs`. The list's maintainers decide which GitHub org stands for a
  name, so owning *some* GitHub org whose name matches the brand is never enough.

**How patterns are written** (rules for the list):
- Distinctive brand names use `Brand*` (`Microsoft*`, `AWSSDK*`).
- Generic words use a separator, so ordinary names aren't blocked (`System.*`, `Azure.*`, `Google.*`, not `System*`).
- npm uses scopes (`@microsoft/*`).
- Detecting lookalike names (`Micr0soft*`) is a later item.

## 7. Security: trusted publishing first **(decided)**

No static API keys. Every non-human caller gets a token lasting at most 15 minutes from one exchange endpoint. That
endpoint accepts either an **OIDC token** (primary) or an assertion signed with a **deploy key** (fallback). **No
GitHub App is needed (decided)**: GitHub issues OIDC tokens to any workflow with `id-token: write`, and Versioneer
verifies them against GitHub's public signing keys.

```
POST /v1/auth/token
  grant_type=urn:ietf:params:oauth:grant-type:token-exchange  subject_token=<OIDC JWT>             (RFC 8693)
  grant_type=client_credentials  client_assertion_type=…:jwt-bearer  client_assertion=<signed JWT>  (RFC 7523)
→ { access_token, expires_in: 900, scope: "nuget/Sundew.Packaging.Publish:stable" }
```

### 7.1 OIDC trusted publishing

**Server-side issuers.** The public instance trusts GitHub, GitLab.com, Buildkite, CircleCI and Google out of the box.
Organization admins can add private issuers for their own account, such as GitHub Enterprise Server, self-managed
GitLab, an Entra tenant or Jenkins. A self-hosted instance configures them:

```yaml
Versioneer:
  Oidc:
    Audience: https://versioneer.example.com   # default: Versioneer:PublicUrl
    Issuers:
      - { Name: github,      Issuer: https://token.actions.githubusercontent.com, Kind: github }
      - { Name: gitlab-corp, Issuer: https://gitlab.corp.example,                 Kind: gitlab }
      - { Name: entra,       Issuer: https://login.microsoftonline.com/<tenant>/v2.0, Kind: entra, Audience: api://versioneer }
      - { Name: jenkins,     Issuer: https://jenkins.corp.example/oidc, Kind: generic,
          ClaimMap: { repository: repo, ref: branch, runId: build_tag } }
```

`Kind` picks a claim mapping. It translates each provider's claims into one common identity: provider, repo ID, repo
path, owner and its ID, ref, workflow, environment, run ID. `JwksUri` or `JwksFile` replace discovery, e.g. for an
issuer the server can't reach. Built in Phase 4 (ADR 0014); Buildkite and CircleCI use `generic` with a `ClaimMap`.

**Validation:**
- The signature is checked against the issuer's cached JWKS.
- `iss` must be one of the configured issuers, and `aud` must be the instance's audience.
- `exp` and `nbf` are checked, and `jti` is remembered in Postgres until the token expires, so a token can't be
  replayed against any server instance.

**Trust policies** are set per package or prefix. Creating one claims the name (§6.1).

```yaml
package: nuget/Sundew*
policies:
  - name: github-release
    issuer: github
    match:
      repository: sundews/Sundew.Packaging      # or "sundews/*" for every repo in the org
      workflow: .github/workflows/dotnet.yml
      ref: ["refs/heads/release/*", "refs/tags/release"]
    allow: [stable, prerelease, bump]
  - name: github-branches
    issuer: github
    match: { repository: "sundews/*", ref: "refs/heads/*" }
    allow: [prerelease]
```

**Repository-ID pinning.** Policies store `repository_id` and `owner_id`, so someone who recreates a deleted repo
under the same name isn't trusted. The IDs are resolved when the policy is created, using the signed-in user's GitHub
token. For `owner/*` patterns, the owner ID is pinned and repo IDs are pinned the first time each repo is used.
Until sign-in (Phase 7), `vnr trust apply` looks the IDs up on GitHub's API, a policy file may give them, and IDs
nobody gave are pinned the first time a token is exchanged (ADR 0014).

`allow` takes `stable`, `prerelease` and `bump`; bumping a line needs `bump` (deploy keys that allow stable versions
have it too). A policy file for `vnr trust apply -f` holds one `package` and its `policies`, as above, plus an
optional `account`.

**How each CI gets a token.** `vnr` detects most of these automatically:

| CI | Setup | Typical policy fields |
|---|---|---|
| GitHub Actions | `permissions: id-token: write` | repository, workflow / job_workflow_ref, ref, environment |
| GitLab CI | `id_tokens: { VERSIONEER_ID_TOKEN: { aud: <server> } }` | project, ref, ref_protected, environment |
| Buildkite | `buildkite-agent oidc request-token --audience <server>` | organization, pipeline, branch, step key |
| CircleCI | `circleci run oidc get --claims '{"aud":"<server>"}'` | org (from the issuer), project ID, VCS ref, contexts |
| Azure DevOps | Through Entra. A Versioneer app registration has a federated credential that trusts an ADO service connection. `AzureCLI@2` then runs `az account get-access-token --resource api://versioneer`. | Entra appid + tenant. Restrict branches with service-connection checks, because the token doesn't identify the pipeline. |
| Azure VM/AKS, GCP (e.g. cloud Jenkins) | Managed identity / IMDS, or the GCP metadata `identity?audience=` endpoint | object ID / service-account email. Use a dedicated build agent. |
| Jenkins | The OpenID Connect Provider plugin, added as a `generic` issuer | mapped claims |

### 7.2 Deploy keys (fallback when no OIDC is available)

```powershell
vnr deploy-key generate --out jenkins-release
vnr deploy-key add --account sundews --name jenkins-release --public-key jenkins-release.pub --allow stable prerelease --expires 2027-11-25 --allowed-networks 10.20.0.0/16 "nuget/Sundew*"
```

`add` prints the key ID (`dk_…`). In CI, `VERSIONEER_KEY_ID` holds it and `VERSIONEER_PRIVATE_KEY` the private key
(PEM text or a file), both as secrets; `vnr` never takes a key's contents on the command line (ADR 0013).

- `generate` creates an **ECDSA P-256 key pair; assertions are signed with ES256**. Also accepted: P-256 keys from
  `ssh-keygen -t ecdsa` and from `openssl`. Why not Ed25519: .NET 11 has no built-in Ed25519 (checked in the Phase 0
  spike), Microsoft.IdentityModel doesn't support EdDSA, and Azure Key Vault can't hold Ed25519 keys, which matters
  for vault signing later. Ed25519 can be added later through a library if users ask for it.
- The server stores **only public keys**. Expiry is mandatory. Several keys can be active at once, so keys can be
  rotated without downtime.
- In CI, the private key and key ID are secrets. `vnr` signs a 60-second assertion with a unique `jti`, and includes
  the run ID and ref from the CI's environment variables.
- The run identity is the key ID plus the reported run ID. That ID is self-reported, so use **one key per pipeline**.
- Later: sign through a vault (`--signer azure-keyvault://…`, PKCS#11, TPM) so the private key never sits in CI.
- **Bootstrap admin (decided, ADR 0012):** `Versioneer:Admin:PublicKey` holds a P-256 public key. The admin signs
  assertions with `kid` = `admin` like a deploy key, and gets the scope `admin`; no shared secret is stored. Until
  sign-in (Phase 7) the admin manages accounts, claims, deploy keys and package settings.

### 7.3 Human sign-in **(decided)**

| Provider | Protocol | Also gives us |
|---|---|---|
| **GitHub** | OAuth | Org membership and role (`read:org`), repo-ID resolution, verified emails |
| **Microsoft** (work and personal accounts) | OIDC, `common` endpoint | Work-account domain verification |
| **Google** | OIDC | `hd` hosted domain for Workspace accounts |
| **GitLab.com** | OIDC | Group membership |
| Self-host: any OIDC provider (Entra ID, Keycloak, Authentik, …) | OIDC | — |

- **Not supported:** Apple and email + password. Passkeys could come later.
- The CLI uses the OAuth device flow (`vnr login`). Tokens are short-lived with refresh, and are cached in the user
  profile. There are no personal API keys.
- **Self-host bootstrap:** a one-time admin key (`VERSIONEER__BOOTSTRAP_ADMIN_KEY`) for first setup. Disable it once
  the OIDC provider is connected.

### 7.4 Other protections

- TLS only. Rate limits per identity and per IP.
- An append-only audit log.
- Reading versions of public packages is anonymous, like reading a NuGet feed. Private packages need `versions:read`.
- The server fetches feeds only from an allow-list (§4.1), against SSRF.
- Go through the OWASP API Top 10 before going public.
- **GDPR:** host the public instance in an EU region. Store minimal personal data (identity, email, audit log), and
  have a data export and deletion flow.

## 8. Onboarding **(decided: explicit sign-in, no implicit ownership, no GitHub App)**

1. **Sign in** with GitHub, Microsoft, Google or GitLab. This creates the account. Optionally create an organization
   and verify its domain (§6.3).
2. **Add a trust policy** for a name or prefix. This claims the name. For GitHub: a policy file (§7.1) and
   `vnr trust apply -f trust.yml`.
3. **Optionally set expected feeds.** Default for `nuget`: nuget.org.
4. **Add `versioneer.yml`** and a `vnr` step to the pipeline (§10). The first run creates the
   package and imports its existing versions from public feeds. For private feeds, run `vnr import` once.

## 9. API (v1 sketch)

```
# Versions
POST /v1/packages/{eco}/{name}/versions:next
     { scheme?:"three-part", base?:"1.2", bump?:"none|minor|major|patch",
       stage:"production", isStable:true, prereleaseFormat?, prefix?, postfix?,
       metadata?, metadataFormat?, parameter? }
  → 200 { version:"1.2.5", fullVersion:"1.2.5+a1b2c3", line:"1.2", allocated:true, reused:false, lineMoved:false }
     # scheme is required while the package has none, otherwise a check (409 SchemeMismatch).
     # base and bump are checked against the scheme (409 OperationNotSupportedForScheme).
     # ADR 0021/0022: commit? (400 CommitMismatch when it isn't the OIDC token's sha), lease? (the run's held lease:
     # the bump applies to its release base; 409 LeaseLost, 409 OutOfOrder); the answer adds commit. A stable
     # request without a lease is 409 LeaseHeld (Retry-After) while another run holds the package's lease.
POST /v1/packages/{eco}/{name}/versions:record          # a version the client chose (SPP's forceVersion)
     { version:"1.2.9", metadata?, stage?, commit?, lease? }
  → 200 { version, fullVersion, line, allocated:true, reused, lineMoved }   # 409 VersionExists, 422 VersionNotInScheme

# Leases (ADR 0022): workload identities only (403 LeaseRequiresWorkload); one held lease per package, FIFO
POST   /v1/packages/{eco}/{name}/leases                  { stage, commit?, runId?, runAttempt?, holdSeconds? }
  → 200 { id, state:"waiting|held|ended", position, fence, expiresAt, holdUntil, endReason, baseSet, baseVersion,
          baseCommit, allocationId }
GET    /v1/packages/{eco}/{name}/leases/{id}             # poll; keeps it alive; 403 LeaseOwnedByAnotherRun, 404
PUT    /v1/packages/{eco}/{name}/leases/{id}/base        { baseVersion?, baseCommit? }  # held only; 409 LeaseNotHeld,
                                                         # 409 LeaseBaseConflict; idempotent for the same base
POST   /v1/packages/{eco}/{name}/leases/{id}/renew       # 410 LeaseEnded
DELETE /v1/packages/{eco}/{name}/leases/{id}             # 204, also when ended or unknown

GET  /v1/packages/{eco}/{name}/versions/latest?line=1.2&prerelease=false[&status=seen]
GET  /v1/packages/{eco}/{name}/versions/{version}       # allocated / seen / gap / unknown
GET  /v1/packages/{eco}/{name}/versions?status=&stage=&page=
     # ADR 0021: ?stable=true&withCommit=true&limit= lists the releases by version with commit, seen and allocationId,
     # plus hasExpectedFeeds.
GET/PUT /v1/packages/{eco}/{name}/line                  # the current line; PUT requires a maintainer, not for calendar
POST /v1/packages/{eco}/{name}/versions:import          # maintainer; idempotent (§4.1)
     { source:{ type:"npm", url:"https://registry.npmjs.org", name?:"@acme/tool" },
       versions?:[ { version:"1.2.3", state?:"yanked", publishedAt? } ] }     # without versions: server fetches
  → 200 { imported:12, alreadyKnown:3, skipped:[ { version:"latest", reason:"InvalidVersion" } ],
          line:"1.4", suggestedScheme:"three-part" }
POST /v1/packages/{eco}/{name}:sync                     # re-scan public expected feeds now

# Packages, names, trust
POST/GET/PATCH  /v1/packages/{eco}/{name}                # includes { scheme, bumps:[…], manualLine }; changing
                                                        # the scheme requires a maintainer (§3.2);
                                                        # patchStep 1/10/100, three-part only (ADR 0023)
POST/GET        /v1/accounts                             # admin until Phase 7
POST/GET        /v1/accounts/{account}/claims            # POST: admin; allowProtected overrides §6.3
PATCH           /v1/accounts/{account}/claims/{id}       # { defaultScheme }
POST/GET/DELETE /v1/accounts/{account}/trust-policies   # creates or extends claims (Phase 4)
POST/GET        /v1/accounts/{account}/deploy-keys      # creates or extends claims
DELETE          /v1/accounts/{account}/deploy-keys/{id} # revokes
POST/GET/DELETE /v1/accounts/{account}/domains          # DNS TXT verification (Phase 7)
GET  /v1/audit?target=                                  # admin
POST /v1/auth/token                                     # §7; OAuth error format
GET  /.well-known/jwks.json                             # the current and next signing key
GET  /openapi/v1.json
```

Other conventions: errors use RFC 9457 problem+json with a `code` (the token endpoint uses OAuth's format), and the
API is described with OpenAPI. `ETag`s on package settings come with the UI (Phase 7).

## 10. Clients and build-system integration **(decided)**

Principle: **the version is an input to the build.** It is decided before the build starts and passed in, as
`GlobalVersion` is today. The server computes the whole version string, so clients stay thin.

### 10.1 `versioneer.yml` (in the repo)

All integrations read the same file. It replaces long command lines.

```yaml
server: https://versioneer.example.com
package: nuget/Sundew.Packaging.Publish
scheme: three-part                  # or four-part, calendar:YYYY.MM.N (§3.2); vnr's default is three-part
base: { from: Source/Sundew.Packaging.Publish/Sundew.Packaging.Publish.csproj }   # or "1.2", or omit → server line
stages:
  production:  { match: "refs/(heads/release/.+|tags/release)" }
  integration: { match: "refs/heads/(?:master|main).*", prerelease: "u{DateTime}-{Stage}" }
  development: { match: "refs/heads/(?:develop.*|feature/(?<Postfix>.+)|bugfix/(?<Postfix>.+))",
                 prerelease: "u{DateTime}-{Stage}-{Postfix}" }
bump:            # taken from the current run, never fixed (§3.3)
  commitMessage: { major: "=>\\s*major", minor: "=>\\s*minor" }
  input: VERSIONEER_BUMP            # e.g. set from a workflow_dispatch input
write: [Directory.Build.props]      # optional: Cargo.toml, package.json, pyproject.toml, …
```

Built in Phase 3 (ADR 0013): `vnr` looks for the file in the current folder and above, up to the git root. Stages are
tried in order; a stage without `match` is a fallback; `stable: true|false` overrides the default (stable when there is
no `prerelease` format); `prefix`, `postfix`, `metadata` and `metadataFormat` may be set per stage. A fixed `base` stays
below the line after a bump and then counts as a maintenance build (§3.3), so projects that bump leave `base` out or
read it from a manifest that `write` updates.

### 10.2 `vnr`, the universal client

- Distributed as Native AOT single-file binaries (win/linux/mac, x64/arm64) on GitHub Releases, plus a .NET tool. npm
  and cargo users need no .NET SDK.
- Commands: `login`, `next`, `record`, `latest`, `status`, `await`, `import`, `trust`, `deploy-key`, `domains`,
  `packages`. `vnr` reads the package's scheme and refuses commands it doesn't support (e.g. `--bump` on a calendar
  package) with an explanation.
- `next` can:
  - print the version;
  - write CI outputs and environment variables (`>|version={Version}{NL}`, compatible with spt's `-o` / `-of`);
  - **write the version into manifests:**

    | Manifest | What is written |
    |---|---|
    | `Directory.Build.props` / `*.csproj` | `Version` |
    | `Cargo.toml` | `package.version`, and workspace versions |
    | `package.json` | `version` |
    | `pyproject.toml` | `project.version` |
    | `gradle.properties` | `version` |
    | `pom.xml` | `${revision}` |
- Detects GitHub, GitLab, Buildkite, CircleCI and Azure tokens automatically (§7.1).
- **Built in Phase 3** (ADR 0013): `next`, `record`, `latest`, `status`, `import` (`git`, `file`), `deploy-key`
  (`generate`, `add`, `list`, `revoke`) and `token`; in Phase 4 (ADR 0014) `trust` (`apply`, `list`, `remove`) and
  OIDC tokens from GitHub Actions, `VERSIONEER_ID_TOKEN` (GitLab), Buildkite and CircleCI. The run's ref, ID and commit message come from GitHub Actions, GitLab, Azure Pipelines, Buildkite, CircleCI and
  Jenkins variables. Exit codes: 0, 1 for errors, 2 when `latest` or `status` finds nothing.
- **Leases** (ADR 0022): `prepare` takes the package's lease for a stable build, waits in line, finds the release base
  on HEAD's history, stores it on the lease and starts the keeper (`lease keep`, a detached `vnr` that renews the
  lease every 15 s); a prerelease gets the lease `none`, without a server call unless it looks for a hotfix (below). `conclude` allocates
  with the lease (the version analysis' bump applied to the release base), or only releases it when the job didn't
  succeed. On a prerelease stage's hotfix branch (the `Hotfix` group of its pattern, or `hotfixBranch` in the stage
  file) `prepare`, `next` and `conclude` read the package's step and, above 1, find the release base and look for a
  hotfix without a lease, so the prerelease previews the hotfix (ADR 0023, 2026-12-19); `--hotfix auto|true|false`
  overrides the stage. `next`
  takes a lease itself on a stable stage with an OIDC token; `record` and lease-less stable requests wait while
  another run holds the lease. ADR 0021's `vnr base` and `next --analysis-base` are removed.

### 10.3 Ecosystem-specific integrations

| Ecosystem | Integration |
|---|---|
| .NET | **SPP** (MSBuild, §10.4) for local builds. In CI, `vnr next` replaces `spt stage-build`'s version lookup (same stages and output formats) and passes the version as `GlobalVersion`; `spt push` stays. spt needs no `--versioneer` option **(decided, ADR 0014)**. |
| Rust | `vnr next --write Cargo.toml` before `cargo build` / `cargo publish`. A thin `cargo versioneer` subcommand comes later. **`build.rs` doesn't work for this:** Cargo reads the version from `Cargo.toml` before `build.rs` runs, and `cargo publish` uses the manifest. `build.rs` can still embed the stage or git hash in the binary. |
| npm | `vnr next --write package.json` (equivalent to `npm version <v> --no-git-tag-version`) |
| Python (later) | A Hatch / setuptools dynamic-version plugin that calls the API |
| Gradle / Maven (later) | `-Pversion=` / `-Drevision=`, or a Gradle plugin |

### 10.4 SPP (MSBuild)

- New property `SppVersioneer` (server URL), or a `versioneer+https://…` entry in `SppLatestVersionSources`. It plugs
  into the existing `ILatestPackageVersionCommand` / `IPackageExistsCommand` seam.
- **Modes:** `AutomaticLatestPatch` and `AutomaticLatestRevision` call `next` and send `three-part` or `four-part` as
  the scheme, so a misconfigured project fails instead of getting the wrong shape. The other modes are computed in SPP
  as today; `forceVersion` on a stable CI build is also recorded (§3.2).
- **Local builds don't read Versioneer** (ADR 0022). They compute the local version as SPP does today (NuGet
  sources, then the base version) and append the `u<UTC>-local` suffix. `SppVersioneer` for local builds is dropped.
- **SPP as the only CI tool:** with gaps allowed, SPP may allocate stable versions itself.
  - Inside GitHub Actions it requests the OIDC token from the `ACTIONS_ID_TOKEN_REQUEST_*` variables, and uses the run
    ID for the same-version-on-re-run rule.
  - In a solution with several packages, each project would ask for its own package ID. Those IDs must be listed as
    co-versioned IDs, so they resolve to the same line and version. Otherwise use spt with `GlobalVersion`.
    **Needs verifying against how SPP caches publish info per project.**
- ~~**Offline cache:** the last known version for each line is cached under `%LocalAppData%\Sundew.Packaging.Publish\versioneer-cache.json`.~~
  Dropped with local Versioneer lookups (ADR 0022).
- **In CI** SPP builds the version `vnr conclude` allocated (`-p:SppForceVersion=<fullVersion>`) with the release notes
  `spt release-notes` wrote (`-p:SppReleaseNotesFile=release-notes.md`).

### 10.5 GitHub Action (optional)

`sundews/setup-versioneer@v1` installs `vnr`. It's a convenience; no post-step cleanup is needed.

## 11. Fallback when Versioneer can't be reached **(decided)**

| Context | Default behaviour |
|---|---|
| Local prerelease (SPP) | Not applicable: local builds don't read Versioneer (ADR 0022). SPP uses NuGet sources, then the base version, as today. |
| CI prerelease | Fall back with a warning: SPP and spt read the NuGet feeds as today; `vnr` reads the expected feed through its feed source (§4.1), or uses the base version. The timestamp keeps the version unique. |
| CI stable | **Fail the build.** There is no feed fallback. |
| Any bump | **Fail.** A line can't be moved offline. |

Requests use a short timeout (5 s outside CI, 10 s in CI) and retry with backoff in CI.

**Why stable builds have no feed fallback** (dropped in revision 5):
- It only works where a client can read the feed, which in practice means NuGet.
- It brings back the indexing lag Versioneer exists to remove. If the previous stable isn't indexed yet, the build
  computes a version that is already taken. With `--skip-duplicate` the push is then silently skipped and the build
  still passes.
- It creates versions the server didn't allocate. The server only learns about them through an expected feed.

An outage is handled by running several replicas (§12.1) and re-running the job. In an emergency the version can be
set explicitly (SPP's `forceVersion`, or `-p:Version=`) and recorded with `vnr record` once the server is back.

## 12. Technology choices

**Decided: C# on .NET 11, with Native AOT for both the server and `vnr`** (ADR 0006). Native AOT gives a small image,
fast start-up and low memory, close to what Rust would give, while staying in the same ecosystem as SPP and spt.

Native AOT rules out anything that depends on runtime reflection or code generation. That shapes most of the choices
below:

| Concern | Choice | Why / AOT note |
|---|---|---|
| Server | **ASP.NET Core Minimal APIs** on `WebApplication.CreateSlimBuilder`, `PublishAot=true` **(decided)** | Endpoints go through the Request Delegate Generator. JSON uses `System.Text.Json` source generation only (`JsonSerializerIsReflectionEnabledByDefault=false`). Configuration binding and options validation use their source generators. |
| Persistence | **PostgreSQL 17** **(decided)** | Atomic allocation (package row `FOR UPDATE`), unique indexes, JSONB settings. |
| Data access | **Npgsql** (`NpgsqlSlimDataSourceBuilder`) with hand-written SQL. Dapper.AOT if mapping gets tedious. **No EF Core.** **(proposed)** | EF Core's AOT support (precompiled queries) is still experimental. The schema is small, and the allocation query needs exact SQL anyway. |
| Migrations | Numbered `.sql` files embedded as resources, applied at start-up by a small runner under a Postgres advisory lock **(proposed)** | No reflection. Safe with several replicas starting at once. |
| Background work | A hosted worker in the same app, with a Postgres job table (`FOR UPDATE SKIP LOCKED`) **(decided)** | Feed watching, syncs and DNS re-checks without extra infrastructure. Safe with several replicas. |
| Token validation | `Microsoft.IdentityModel.JsonWebTokens` with Versioneer's own JWKS cache **(proposed, verify AOT warnings in the Phase 0 spike)** | Validates CI OIDC tokens (§7.1) and deploy-key assertions (§7.2). Versioneer's own access tokens are short-lived JWTs too. |
| Human sign-in | ASP.NET Core cookie + OAuth/OIDC handlers if they publish without AOT warnings. Otherwise a small hand-written authorization-code + PKCE flow. **(proposed, Phase 0 spike)** | Only four providers plus generic OIDC (§7.3), so a hand-written flow stays small. |
| YAML | **YamlDotNet** without reflection: the node model for `protected-names.yaml` (ADR 0012), the static (source-generated) context or the node model for `versioneer.yml` and trust policies **(proposed)** | The reflection-based deserializer doesn't work under AOT. |
| Versions | **NuGet.Versioning** for `nuget` and `semver` (strict `SemanticVersion` parsing for the latter) **(decided)**. Publishes without AOT warnings. | Same comparison and normalization rules as nuget.org and SPP. |
| OpenAPI | `Microsoft.AspNetCore.OpenApi`, document generated at build time **(proposed)** | Works with AOT; the published binary doesn't need the generator. |
| Web UI | **RazorSlices** (source-generated Razor templates) + htmx **(proposed)** | Razor Pages, MVC and Blazor aren't AOT-compatible. The UI has few pages. |
| `vnr` CLI | .NET 11 Native AOT single binary in the same repo **(decided)**. Command-line parser: **Sundew.CommandLine (decided, ADR 0013)**, 10.0.20 or later; publishes without AOT warnings. A dotnet tool with AOT packages per RID plus an `any` fallback. | Starts fast, no runtime needed. Logic in `Versioneer.Client`; the API types mirror the server's and are checked by end-to-end tests. |
| Container | `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled` (Ubuntu 26.04), non-root, multi-arch, SBOM + provenance, cosign, GHCR **(decided, ADR 0015)** | An AOT binary needs only `runtime-deps`. Native AOT can't cross-compile between operating systems, so the Linux binaries are built on Linux, per architecture. |
| Self-host | `docker compose` (versioneer + postgres) **(decided)** | One database engine to test. |
| Hosting targets | **Provider-neutral server** **(decided)**: one image, any PostgreSQL 16+, secrets (token signing key, Data Protection key) from a mounted file or environment variable everywhere. Azure Key Vault is an optional source, not a requirement. Deployment templates for **Azure** (Container Apps + PostgreSQL Flexible, Bicep) and **Fly.io + Neon** (`fly.toml`), next to `docker compose`. | Self-hosters pick their provider; nothing in the code depends on one. |
| Public instance | **Azure Container Apps** (at least 2 replicas across zones) + **zone-redundant Azure PostgreSQL Flexible** (General Purpose D2ds_v5) with its built-in PgBouncer, West Europe. **(decided, ADR 0008)** Database cost, list prices 2026-11: about $159/month without a standby, $318/month with the zone-redundant standby, $194/month with a 1-year reservation. Staging can use a Burstable B1ms (about $19/month, free for the first 12 months on a new account). | One write region (§12.1), so the public instance runs on one provider. Azure keeps the database in the same network and zones as the containers. With Fly.io + Neon, every query in the allocation transaction crosses providers, which lengthens the time the line row is locked. Neon's compute also runs in one zone, and scale-to-zero would have to be turned off to avoid cold starts. |
| Observability | OpenTelemetry → OTLP, `/health/live`, `/health/ready` **(proposed)** | The OpenTelemetry .NET SDK supports AOT. |
| Tests | **TUnit + AwesomeAssertions** (as in Sundew.Base) **(decided)**. A real PostgreSQL (`VERSIONEER_TEST_POSTGRES` or `.local/`; in CI the runner's own), concurrency tests, the test-case files (§5.3), later a fake OIDC issuer. **Plus an AOT smoke test in CI.** | Unit tests run on the JIT, which doesn't show AOT-only failures (trimmed members, missing source-generated JSON types). So CI also publishes the AOT binaries and runs a smoke test against them. |
| Code style | StyleCop.Analyzers + .NET analyzers, warnings as errors, `IsAotCompatible=true` on every library **(decided)** | `IsAotCompatible` turns on the trim and AOT analyzers at build time, so problems show up before publishing. |

### 12.1 Scaling and availability **(decided)**

The server keeps no state of its own; all state is in PostgreSQL. Any number of instances, on any number of VMs, can
run behind a load balancer **without sticky sessions**.

- **Allocation is safe across instances.** `next` locks the package row (`SELECT … FOR UPDATE`) and relies on unique
  indexes, never on in-process locks. Requests for the same package take turns; requests for different packages run
  in parallel. The package, not the line, is the lock unit because the current line, the last bump and the last
  prerelease timestamp live on the package (ADR 0009).
- **Everything that must be shared lives in the database or in shared configuration:**

  | Concern | Where it lives |
  |---|---|
  | Per-line rate limit (§3.5) | Counted in the allocation transaction. Per-IP and per-identity request throttling may stay per instance, or move to the load balancer. |
  | Prerelease timestamps (§3.5) | Database clock, plus the last timestamp stored for each line. |
  | `jti` replay protection (§7) | A Postgres table with a unique `jti` and an expiry; expired rows are deleted by a job. |
  | Signing key for Versioneer's access tokens | Shared configuration: a mounted file or secret, or optionally Key Vault on Azure. The JWKS endpoint publishes the current and the next key so keys can be rotated without downtime. |
  | ASP.NET Data Protection keys (sign-in cookies, OAuth `state`) | Postgres, through a small Npgsql `IXmlRepository` (the built-in database store uses EF Core, which doesn't work with Native AOT), encrypted with a shared certificate or Key Vault key. |
  | Background jobs | The job table (`SKIP LOCKED`), so each job runs once. Scheduled jobs (daily sync, DNS re-checks) are enqueued with a unique key per time slot, so two instances never schedule the same run. |
  | Migrations | Run at start-up under a transaction-level advisory lock (`pg_advisory_xact_lock`), so only one instance migrates. |
  | OIDC issuer keys (JWKS) | Cached per instance. That's fine: it's only a cache. |

- **The limit is one Postgres primary for all writes.** An allocation is a short transaction of a few queries, so this
  is far above CI build rates. Read replicas could serve `latest` and `status` later, but a lookup made right after a
  `next` must read from the primary.
- **Connections:** instances × pool size can exceed Postgres's connection limit. Use a connection pooler: Azure
  Postgres Flexible's built-in PgBouncer, or PgBouncer when self-hosting. In transaction mode, Versioneer must not use
  session-level advisory locks or other session state, and prepared statements need PgBouncer 1.21 or later.
- **One write region.** Instances may be spread across availability zones in one region. Writing from several
  regions at once would need a distributed SQL database (e.g. CockroachDB or YugabyteDB); not planned.
- **Availability matters more than scale.** CI stable builds fail when Versioneer can't be reached (§11). The public
  instance runs **at least 2 replicas across zones**, with a **zone-redundant Postgres standby**. Native AOT start-up
  is fast, so new replicas are ready almost at once.
- **Self-hosting:** `docker compose` covers one VM. For several VMs, run the same image on each, behind a load
  balancer, with one shared Postgres, signing key and Data Protection key ring. The self-host docs describe both.

## 13. Migration from package feeds

1. Sign in and add a trust policy for the prefix. Set the expected feeds. Versions on public registries are imported
   automatically; for private feeds, git tags or a version list, run `vnr import` (§4.1).
2. Add `versioneer.yml` and a `vnr next` step in place of `spt stage-build`, and `id-token: write` to the workflow.
3. Remove the `spt await` step. Keep the `concurrency:` group only if publish order matters.

## 14. Target CI workflow (GitHub)

```yaml
permissions: { contents: write, id-token: write }   # id-token: trusted publishing (§7.1), no secrets
steps:
  - uses: actions/checkout@v7
    with: { fetch-depth: 0 }          # the release base is found on HEAD's history
  - name: Stage
    id: stage
    run: >                            # the production pattern's Hotfix group marks hotfix branches (ADR 0023)
      spt stage --stage-file stage.json --production "refs/(heads/(main|release/.+)|heads/(?<Hotfix>hotfix/.+)) => ..."
      -o ">|stage={Stage}{NL}" ">|isStable={IsStable}{NL}" --output-file $GITHUB_OUTPUT
  - run: dotnet restore
  - name: Prepare
    id: prepare
    if: steps.stage.outputs.stage != 'none'
    run: >
      vnr prepare --stage-file stage.json
      -o ">|lease={Lease}{NL}" ">|baseVersion={BaseVersion}{NL}" ">|baseCommit={BaseCommit}{NL}"
      ">|hotfix={Hotfix}{NL}" --output-file $GITHUB_OUTPUT
  - name: Version analysis
    id: analysis
    if: steps.prepare.outputs.baseCommit != ''
    run: >
      sva --projects ... --since commit:${{ steps.prepare.outputs.baseCommit }}
      --base-version ${{ steps.prepare.outputs.baseVersion }} --base sources
      --max-bump "${{ steps.prepare.outputs.hotfix == 'true' && steps.stage.outputs.isStable == 'true' && 'patch' || '' }}"
  - name: Conclude
    id: version
    if: always() && steps.stage.outputs.stage != 'none'
    run: >
      vnr conclude --stage-file stage.json --lease "${{ steps.prepare.outputs.lease }}"
      --bump "${{ steps.analysis.outputs.bump }}" --job-status "${{ job.status }}"
      --force-version '"${{ secrets.SPP_FORCE_VERSION_IF_SET }}"'
      -o ">|version={Version}{NL}" ">|fullVersion={FullVersion}{NL}" --output-file $GITHUB_OUTPUT
  - run: spt version ...
  - run: spt release-notes --project-file ... --version ${{ steps.version.outputs.version }} --output release-notes.md
  - run: dotnet build ... -p:SppForceVersion=${{ steps.version.outputs.fullVersion }} -p:SppReleaseNotesFile=release-notes.md
  - run: dotnet test ...
  - run: spt push ... --skip-duplicate
  - if: steps.stage.outputs.isStable == 'true'
    run: gh release create "v.${{ steps.version.outputs.version }}" --target ${{ github.sha }} --notes-file release-notes.md
  # No 'Await stable package publish' step, and no callback to Versioneer
```

## 15. Implementation phases

Each phase ends with something usable and tested. The estimates assume one developer working part-time on the project.

### Phase 0: Foundations (≈1 week)
- [x] Decide the server language: .NET 11 with Native AOT (§12).
- [x] Repo layout, as in the Sundew repositories (restructured 2026-11-27): `Source/` holds every project side by
      side, with the build files (`Directory.Build.props/.targets`, `Directory.Packages.props`, `NuGet.config`,
      `global.json`, `Build/stylecop.json`) and `Versioneer.slnx` (`dotnet test` runs from `Source/`, where
      `global.json` selects Microsoft.Testing.Platform); development projects are named
      `*.Development.Tests` and `Versioneer.Development.*`. `Documentation/` holds the plan and the ADRs (`deploy/` in
      Phase 6). Analyzers and formatting rules, central package management, `IsAotCompatible` on libraries.
- [x] `Spec/test-vectors.json` generated from SPP's code by `Versioneer.Development.SppVectorGenerator` (65 cases).
      `Spec/bump-vectors.json` written by hand (21 cases).
- [x] ADRs 0001–0008 in `Documentation/adr/`.
- [x] AOT spike (`Source/Versioneer.Development.AotSpike/README.md`): the server, `vnr` and every candidate library publish with no warnings
      and work at run time. .NET has no built-in Ed25519, so deploy keys use P-256 (§7.2).

### Phase 1: Allocation engine (≈1–2 weeks)
- [x] Domain: packages, lines, allocations, observations, ecosystem plug-ins (`nuget`, `semver`).
- [x] Re-implement SPP's modes and formats so they pass the test vectors (`VersionCalculator`, all 65 cases).
- [x] Schema + migrations (`Versioneer.Infrastructure`, embedded SQL). Unique `(package_id, normalized_version)`,
      unique `(package_id, run_identity)` (ADR 0009).
- [x] `next`: lock the package row, apply the §3.2 rule and the bump rules (§3.3), reuse on re-run, rate limit,
      prerelease timestamp uniqueness. `POST /v1/packages/{eco}/{name}/versions:next`, problem+json errors with a
      `code`. Anonymous access only with `Versioneer:Api:AllowAnonymous=true` until Phase 2.
- [x] Tests: N parallel requests give distinct versions that only go up, re-runs get the same version, retried bumps
      don't bump twice, maintenance lines, and all test vectors pass. Concurrency tests run against **two server
      instances** sharing one database. Bump vectors run in memory and against PostgreSQL (except the two that set the
      clock).

### Phase 2: Schemes, API, deploy keys, bootstrap admin (≈1–2 weeks)
- [x] Versioning schemes (§3.2, ADR 0010), before the endpoints: `three-part`, `four-part` and `calendar:<pattern>` in
      the domain, with the line and bump rules per scheme; validation against the ecosystem; the package's scheme in a
      migration; `scheme` replaces `mode` in `next`; `forceVersion` and `versionFormat` leave the request;
      `versions:record`. `Spec/bump-vectors.json` uses `scheme` (31 cases, 10 of them new: schemes and calendar).
- [x] Endpoints (§9), OpenAPI, problem+json, rate limiting, audit log. Import takes uploaded lists (server fetching
      is Phase 5).
- [x] `/v1/auth/token` with the deploy-key assertion (RFC 7523) and `jti` replay protection in Postgres. Deploy keys
      create claims.
- [x] Shared signing key from configuration, JWKS with current and next key (§12.1).
- [x] Claim rules (§6.2): patterns, minimum length, overlaps, the protected-names list (`Source/Versioneer.Server/protected-names.yaml`). A
      default scheme on the claim. Protected names need an admin override until verification (Phase 7).
- [x] Bootstrap admin key for self-host (ADR 0012); `vnr token` signs since Phase 3.

### Phase 3: `vnr` (≈1–2 weeks)
- [x] `vnr` (ADR 0013): `versioneer.yml`, stage matching, bump detection (commit message or input), `next` / `record`
      / `latest` / `status` / `import` / `deploy-key` (`generate`, `add`, `list`, `revoke`) / `token` (signing
      assertions, replacing `New-VersioneerToken.ps1`), spt-compatible output formats. `vnr import` with the `git` and
      `file` sources and `--dry-run`. Logic in `Versioneer.Client`; end-to-end tests run `vnr` against a real server.
- [x] Manifest writers: `Directory.Build.props`/csproj, `Cargo.toml`, `package.json`.
- [x] ~~spt `--versioneer` and `--bump-*` options~~: dropped; `vnr next` gives spt workflows the version (ADR 0014).
- [x] Native AOT binaries + `dotnet tool` package: AOT packages for `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`
      and an `any` fallback, built in CI as artifacts; `Source/Build/Test-AotSmoke.ps1` runs the AOT server and `vnr`
      end to end in CI. Not pushed to a feed yet; the package ID is `Versioneer.Tool` **(decided)**.

### Phase 4: OIDC trusted publishing (≈1–2 weeks)
- [x] Token-exchange grant (RFC 8693, ADR 0014): issuer config, JWKS caching, claim mappings for `github`, `gitlab`,
      `entra`, `generic`. Tested against a fake issuer, and in the AOT smoke test.
- [x] Trust policies (CLI, `vnr trust apply -f`), repository and owner ID pinning, policies create claims. A `bump`
      permission of its own.
- [x] `vnr` automatic token detection: GitHub Actions, `VERSIONEER_ID_TOKEN` (GitLab and others), Buildkite, CircleCI.
- [ ] Migrate the Sundew.Packaging workflow as the first real user. Waits for a running instance (Phase 6 or 8).

### Phase 5: Feed sources, expected feeds and SPP (≈2 weeks)
- [x] `Versioneer.Feeds` (§4.1, ADR 0011, ADR 0016) with the `nuget-v3`, `npm` and `cargo-sparse` sources, shared by
      the server and `vnr`. Each source tested against recorded registry responses, including unlisted, yanked and
      unpublished versions.
- [x] Allow-list and SSRF guard for server-side fetching (`Versioneer:Feeds:*`). Observation state and published
      time (migration 0004, Phase 2); re-imports now update them.
- [x] `versions:import` with upload or server fetch; `vnr import --from nuget-v3|npm|cargo-sparse`, `--fetch-on-server`.
- [x] Expected feeds per package (ADR 0017): storage, `GET/PUT …/feeds`, `vnr feeds list|add|remove|sync`, nuget.org
      as the default for `nuget` packages. Co-versioned IDs and `expectedFeeds` in `versioneer.yml` still to come.
- [x] Watcher on those sources (ADR 0017): a job table claimed with `FOR UPDATE SKIP LOCKED`, import on package
      creation before the first allocation, post-allocation checks with backoff, the daily sync and `…/feeds:sync`,
      `seen`/`gap`/`unknown`, versions pushed outside Versioneer, safe re-bump.
- [x] Self-host only: encrypted read-only credentials for private feeds (ADR 0018): AES-256-GCM with
      `Versioneer:Feeds:CredentialKey`, `/v1/feed-credentials`, `vnr feed-credentials`; `vnr import` reads a feed's
      credential from `VERSIONEER_FEED_TOKEN` or `VERSIONEER_FEED_USERNAME`/`PASSWORD`.
- [ ] SPP: the CI pipeline of ADR 0022 (`SppForceVersion`, `SppReleaseNotesFile`), fallback rules (§11), the
      multi-package check (§10.4). SPP's tests run the test vectors. `SppVersioneer` for local builds and the offline
      cache are dropped (ADR 0022).

### Phase 6: Container and self-host (≈1 week)
- [x] Multi-arch image, non-root, healthchecks, configuration through env/appsettings, migrations run on startup
      (opt-out). Secrets also as files (`/run/secrets`), proxies trusted by network (ADR 0015). CI smoke-tests the
      image on amd64 and arm64.
- [x] `docker-compose.yml`, self-host docs (reverse proxy/TLS, backups, upgrades, OIDC provider, protected-names
      override, running on several VMs with PgBouncer, §12.1): `Deployment/compose`, `Documentation/self-hosting.md`.
      CI starts the compose stack.
- [x] Deployment templates: Azure (Bicep, Container Apps + PostgreSQL Flexible) and Fly.io + Neon (`fly.toml`), in
      `Deployment/`; built and checked in CI.
- [ ] Deploy each template once (needs an Azure subscription and a Fly.io account).
- [x] GHCR publish with SBOM, provenance, cosign: for a release tag or a manual run of the workflow.
- [x] Unraid templates and a demo guide (`Deployment/unraid`, `Documentation/unraid.md`); `vnr account create|list`;
      the server waits up to a minute for a database that is still starting.

### Phase 7: Accounts, domains and UI (≈2 weeks)
- [ ] Sign-in: GitHub, Microsoft, Google, GitLab.com (public instance), generic OIDC (self-host). CLI device flow.
      Explicit identity linking. Data Protection key ring in Postgres (§12.1).
- [ ] Organizations, roles, DNS TXT domain verification with regular re-checks, joining by verified email domain.
- [ ] Protected-name claims (§6.3), by verified domain or by GitHub org ownership (org pinned by ID, re-checked).
      Registry-evidence checks for existing NuGet names, with a manual review queue.
- [ ] Minimal UI: packages, the current line, version history with `seen`/`gap`, claims, trust policies, deploy keys,
      domains, audit log.

### Phase 8: Public instance launch (≈1 week)
- [ ] Bicep: Azure Container Apps (at least 2 replicas across zones) + Azure PostgreSQL Flexible D2ds_v5 with the
      zone-redundant standby and the built-in PgBouncer (private networking, point-in-time-restore backups), Key Vault
      for secrets, custom domain, West Europe. Staging on Burstable B1ms without a standby.
- [ ] Decide on a 1-year reservation once the size is confirmed under real traffic.
- [ ] CD: image → staging → smoke tests → production. Dashboards and alerts. Status page.
- [ ] Terms, privacy and GDPR (export and deletion), name-dispute process.

### Later
- [ ] npm and cargo writers polished. The `pypi` ecosystem with the `pypi-simple` source; the `maven` and `oci`
      sources. `cargo versioneer`, Python and Gradle plugins.
- [ ] Vault/HSM signers for deploy keys. Passkeys.
- [ ] Detection of lookalike names for protected names.
- [ ] Webhooks: notify when a version is first seen in its feed.
- [ ] Opt-in "dense" mode with leases, only if someone needs consecutive numbers.
- [ ] Calendar schemes: a time zone per package, ISO-week patterns.

## 16. Open questions

1. ~~**Server language**~~: decided, .NET 11 with Native AOT (§12, ADR 0006).
2. ~~**Public instance hosting**~~: decided, Azure (§12, ADR 0008). Fly.io + Neon stays a supported deployment target.
3. ~~**Protected-names list**~~: reviewed 2026-11-26. Cross-check against nuget.org's verified prefixes before launch.
4. ~~**Org verification through GitHub**~~: decided, GitHub org ownership is enough for entries that list the org
   (§6.3, ADR 0005).
5. ~~**Cross-ecosystem claims**~~: decided, claims are per ecosystem by default, with `*:Sundew*` as an opt-in (§6.2).
