# Versioneer – Design & Implementation Plan

> Revision 23, 2026-12-20. Versioneer releases and deploys itself from GitHub (ADR 0028), and runs at
> https://versioneer.net. Updated: §15.
> Revision 22, 2026-12-20. The server also runs in IIS on a Windows web host, and leases that ended 90 days ago are
> deleted (ADR 0027). Updated: §15.
> Revision 21, 2026-12-20. The server also runs on SQL Server and Azure SQL Database (ADR 0026), and there is a free
> setup on Azure. Updated: §12, §12.1 and §15.
> Revision 20, 2026-12-20. SPP's tests run the shared test cases, and `vnr` is tested on Linux. The pipeline examples
> name their shell, and the migration steps say what to remove. Updated: §5.3, §7.1, §13, §14 and §15.
> Revision 19, 2026-12-20. The `vnr tag` tools (step 4 of the tag store, §15) are built: `list`, `fetch`, `check`,
> `create` and `prune` (ADR 0024 decision 14). Updated: §4.1, §10.2 and §15.
> Revision 18, 2026-12-20. The tag store is tested on GitHub, except rulesets (ADR 0024, "Tested on GitHub"). Updated:
> §15 and §16.
> Revision 17, 2026-12-20. Versioneer was never deployed, so one initial migration replaces the numbered ones before it
> and there is nothing to upgrade; `packages.is_private` is dropped, and CI without OIDC tokens having no stable version
> is accepted (Kim, ADR 0025). Updated: §5.1, §7.2, §15 and §16.
> Revision 16, 2026-12-20. The server shrink (step 3 of the tag store, §15) is built: the server keeps only the lease,
> with accounts, claims, trust policies, OIDC and the audit log (ADR 0025). Stored versions, expected feeds, import,
> `Versioneer.Feeds`, feed credentials, deploy keys and the server's scheme and patch step are gone, and so are `vnr
> feeds` and `vnr feed-credentials`; `vnr deploy-key generate` became `vnr key generate`. Updated: §1, §3 to §7, §9 to
> §12.1, §15 and §16.
> Revision 15, 2026-12-20. Git is the version store (ADR 0024): release tags and pending markers, numbered by `vnr
> prepare`, `vnr conclude` and `vnr complete`; the server keeps the per-package lease, accounts, claims, trust policies,
> OIDC and the audit log. `vnr next` and `vnr record` (ADR 0024 decision 13), `vnr latest` and `vnr status` (they
> read the server's stored versions) and `vnr import` (nothing reads what it stores) are removed (Kim, 2026-12-20).
> Stored versions, expected feeds and the server's import go in the server shrink (§15). Rewritten: §1, §3 to §5, §8
> to §11, §12.1 and §13 to §16; §2, §7 and §12 updated; this revision also takes in ADRs 0019 to 0023.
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
> A decision that was replaced says so in one line and points to the record that replaced it.

## 1. Problem

Sundew.Packaging.Publish (SPP) and `spt stage-build` work out the next version by asking a NuGet feed for the latest
version (`ILatestPackageVersionCommand` / `IPackageExistsCommand` in `Sundew.Packaging/Versioning`). That causes two problems:

1. **Indexing latency.** A stable build has to wait for nuget.org to index the package it just pushed (`spt await`).
   If it doesn't, the next build reads a stale "latest" and calculates a duplicate version.
2. **NuGet-only.** Other ecosystems (npm, cargo, PyPI, containers, plain zip artifacts) can't use it.

Versioneer gives each build its version without reading a feed. **The repository is the version store (decided, ADR
0024)**: a released version is its release tag, and a version a run has reserved but not yet published is a pending
marker next to the tags. `vnr` numbers versions locally from them. The Versioneer server keeps only what can't live in
git: the per-package **lease** that lets one stable build at a time find its release base and reserve its version,
plus accounts, name claims, trust policies, OIDC trusted publishing and the audit log (ADR 0025). Prereleases need no
server. No build waits for a feed.

The design started with the server as the store: it allocated every version and watched feeds for the ones pushed
outside it (revisions 1 to 14). ADR 0024 replaced that; the parts it replaced say so below.

Versioneer runs as a **public instance** and can also be **self-hosted** **(decided)**. Both use the same container
image; the differences are configuration.

## 2. Does this already exist?

Not as a whole. The parts that exist:

| Category | Examples | Why it isn't enough |
|---|---|---|
| Build-number counters | [increment.build](https://github.com/CS6/increment.build), [buildnumber.dev](https://github-redirect.dependabot.com/ldiqual/buildnumber.dev), [liejuntao001/buildnumber](https://github.com/liejuntao001/buildnumber), Azure DevOps `counter()`, TeamCity counters | One integer per key. No semver lines, stages or prerelease formats, no name ownership, no feed awareness. |
| Semver bump APIs | [samuelngs/semver](https://github.com/samuelngs/semver), [SemVerProvider](https://github.com/MisterGoodcat/SemVerProvider), [vbump](https://beta.pkg.go.dev/github.com/christle/vbump), [next_semver](https://docs.rs/crate/next_semver/1.0.0), [bump-api](https://hub.docker.com/r/saidsef/bump-api) | Mostly small or stale personal projects. No multi-tenancy, no OIDC. |
| Git-derived versioning | [GitVersion](https://gitversion.net/docs/), Nerdbank.GitVersioning, MinVer, semantic-release | Derive a version from tags, but nothing stops two concurrent builds from tagging the same one: no lease or reservation, no re-run that gets its version back, no ecosystem-neutral numbering, no name ownership. (Versioneer reads one repository's tags too, and needs the full history for stable builds.) |

**The honest alternative won:** SPP already tags `v.X.Y.Z` on stable builds, and reading the tags avoids indexing
latency. Tags alone don't stop two concurrent builds from computing the same version, or a build from analysing its
changes against a release base that moves before it reserves; the lease and create-only pending markers do (ADR 0024).
What Versioneer adds on top of tags: ecosystem-neutral numbering (`vnr`), one stable build at a time per package,
re-runs that get their version back, name ownership with trusted publishing, and auditing.

## 3. Versioning model

### 3.1 Versions only go up; stable builds reserve them **(decided, ADR 0022, ADR 0024)**

In SPP's `PackageVersioner`, prerelease versions never consume a number. `AutomaticLatestPatch` reads the latest
*stable* `Major.Minor.*` and adds 1. The prerelease is made unique by the `u{DateTime}-{Stage}-{Postfix}` suffix. Only
**stable** builds take a number.

The first design handed out stable versions with no leases and no callback from the build. Replaced: ADR 0022 added
the lease, and ADR 0024 moved the store into git. A stable build now:

1. takes the package's lease and finds its release base A (`vnr prepare`);
2. runs the version analysis against A (`sva --since`);
3. numbers its version locally, reserves it with a create-only push of a pending marker, and releases the lease
   (`vnr conclude`);
4. after the publish, turns the marker into the release tag, or deletes it when nothing was published
   (`vnr complete`).

| Situation | Result |
|---|---|
| Two stable builds run at the same time | The second waits for the lease (first come, first served), then numbers above the first's marker. |
| The build or the tests fail, so the publish is skipped | `vnr complete` deletes the run's marker; the number is free again. |
| The publish fails, or the job is cancelled | The marker stays, so a re-run of the run publishes the same version (§3.4). A new run numbers above it. |
| A job crashes while it holds the lease | The lease lapses 120 s after its last renewal. Nothing else to clean up. |
| The job is re-run | It gets the **same** version back (§3.4). |

### 3.2 Versioning schemes **(decided, ADR 0010; read from `versioneer.yml` since ADR 0024)**

Each package has a **versioning scheme**. It fixes the shape of the version, what a *line* is (the part of the
version the counter runs inside) and which operations exist.

| Scheme | Line | Result | Bumps |
|---|---|---|---|
| `three-part` | `1.2` | `1.2.<latest+1>` | `minor`, `major` (`patch` counts as none) |
| `four-part` (nuget only) | `1.2.3` | `1.2.3.<latest+1>` | `patch`, `minor`, `major` |
| `calendar:<pattern>`, e.g. `calendar:YYYY.MM.N` | the period, e.g. `2026.11`, from the runner's clock in UTC | `2026.11.<latest+1>`, from `0` in a new period | none |

- Calendar patterns are dot-separated date parts (`YYYY`, `YY`, `MM`, `DD`, `MMDD`), coarse to fine, ending in `N`.
  Numbers are never zero-padded. `semver`, npm and Cargo allow only three parts.
- `vnr` takes the scheme from `scheme` in `versioneer.yml` (default `three-part`); `vnr conclude --scheme` overrides it.
  The server stores no scheme (ADR 0025).
- Internally `three-part` and `four-part` are SPP's `AutomaticLatestPatch` and `AutomaticLatestRevision`, so
  `VersionCalculator` and the SPP test vectors are unchanged.
- NuGet writes a zero revision as three parts: the first `four-part` version in line `1.2.3` is `1.2.3` (= `1.2.3.0`).

SPP's other modes take no number, so they **stay on the client** (ADR 0010):

| SPP option | Where it is computed |
|---|---|
| `NoChange`, `AlwaysIncrementPatch`, `versionFormat` | Locally in SPP, as today |
| `IncrementPatchIfStableExistForPrerelease` | Locally in SPP; it also counts release tags and pending markers |
| `forceVersion` | `vnr conclude --force-version` reserves it under the lease like any stable version (ADR 0020, ADR 0024) |

The counter rule (`ReleaseNumbering`, §5.3):

```
taken      = every release tag and pending marker that matches tagPattern, merged into HEAD or not
A          = the highest taken version on HEAD's history (the release base)
stable     = the next number in the target line above every taken version in it (the bump applies to A, §3.3);
             without A: the base as-is (--base or base in versioneer.yml); 0 in a new calendar period
prerelease = the same number with the -u{DateTime}-{Stage}[-{Postfix}] suffix from the runner's UTC clock;
             never reserved
```

- **Patch steps (ADR 0023, ADR 0024).** A `three-part` package may count its ordinary patches in steps of 10 or 100
  (`patchStep` in `versioneer.yml`, default 1): the next ordinary patch is the boundary after the latest, `(patch /
  step + 1) * step`, so 1.3.0, 1.3.10, 1.3.20, and 1.3.11 to 1.3.19 are the room for hotfixes of 1.3.10. A hotfix is
  A's patch + 1 and is refused when its room already holds a stable version (`HotfixRoomTaken`) or is full
  (`HotfixRoomFull`). A hotfix is only looked for on a stage's hotfix branches (the `Hotfix` group of its pattern)
  unless `--hotfix` says otherwise; `vnr prepare` decides it under the lease and `vnr conclude --hotfix` takes its
  `{Hotfix}`. A prerelease on a hotfix branch previews A's patch + 1, numbered locally like any prerelease.
- Prereleases build on the taken versions, so `1.2.7-u…-dev` matches the stable version that comes next (`1.2.7`).
- A version pushed to a feed by hand, without a release tag, isn't seen. Tag it (`v.1.2.9`) and it counts.

### 3.3 Bump and the release base **(decided, ADR 0022, ADR 0024)**

The server-stored current line of ADR 0002 is replaced (ADR 0024): the line is the line of the release base A, the
highest release tag or marker on HEAD's history. A bump is `none` (the default), `minor` or `major`, applied to A;
`four-part` also allows `patch`, and on `three-part` `patch` counts as none. Calendar schemes have no bump: the line
moves with the date.

| Build | Result |
|---|---|
| `bump: none` | A's line: `1.2.<latest+1>` |
| `bump: minor` / `major` | A's next minor or major: `1.3.0`, `2.0.0` |
| A in an older line (18.0.4 while main is at 19.x) | 18.0.5: maintenance branches keep working |
| The target line holds a taken version above A (an older commit built after a newer release, or another run's marker this history doesn't contain) | Stable: refused, `OutOfOrder` |
| No A, no release anywhere | The base as-is: the first version needs `--base` or `base` in `versioneer.yml`. With A, `base` isn't used. |
| No A, but releases on other histories | Stable: refused; a prerelease numbers from the base and logs it |
| Any prerelease, also with a bump | Numbered the same way as a preview (`2.0.0-u…-dev`). Never reserved, never refused for order. |

- **A bump is a one-off request, not workflow config.** If `bump: major` sat in the workflow, every release build would
  bump the major. The bump comes from the current run: the version analysis (`vnr conclude --analysis`, sva's result
  file: its `bump`; a missing file is no bump, `bumpAllowed: false` fails), `--bump`, or, without either, a
  commit-message regex (`=> major`) or a workflow input named in `versioneer.yml`. A calendar scheme ignores a bump
  from `--analysis`.
- **Retried bumps don't bump twice.** Replaced (ADR 0024): the feed rule and the 24-hour window are gone with the
  server's line. A re-run reuses its reserved version (§3.4), and a skipped publish deletes the marker, so a new run
  bumps from the same A again. A marker kept after a failed publish counts like a release: on the history, it is A.
- **The lease** keeps A fixed from finding it to reserving the version: one stable build at a time per package, first
  come, first served. It lapses 120 s after its last renewal (the lease keeper renews it every 15 s) and ends at its
  hold time (`--lease-time`, default 15 minutes, at most an hour). `vnr conclude` renews it right before the
  reservation and needs it to last another 60 s (the fence); the create-only push refuses a taken version anyway.
- ADR 0021's watermark, `StaleBase` and the release list stored on the server are retired; so is the base stored on
  the lease (ADR 0024).

### 3.4 Same version on re-runs **(decided, ADR 0024)**

A run is `<host>/<repository>/<run id>` with an attempt, from the CI system (GitHub, GitLab, Azure Pipelines, Buildkite,
CircleCI, Jenkins) or from `--run` and `--run-attempt`. The marker and the release tag carry it as trailers
(`Versioneer-Run`, `Versioneer-Run-Attempt`). The server's allocation key `(package, run identity)` (ADR 0009) is gone
(ADR 0025); the lease recognises a run by its token's run, so the same run gets its live lease back.

- A re-run of the same run, whatever the attempt, finds its trailer and gets the same version back (`{ReusedVersion}`
  from `vnr prepare`, `{Reused}` from `vnr conclude`) and pushes nothing. The commit must be the same.
- If the first attempt had published, the re-run's push hits a duplicate, which `--skip-duplicate` /
  `SppSkipDuplicate=true` handles; `vnr complete` finds the tag and changes nothing.
- A *new* run gets a new number. CircleCI's "rerun workflow" and a Jenkins rebuild get new run IDs; pass a `--run`
  that stays the same across re-runs there.
- Without a run identity `vnr` warns, writes no run trailers and can't reuse a version.

### 3.5 Other rules

- **Rate limit:** there is no limit per line; the server's went with its allocation (ADR 0025). The lease lets one stable
  build in at a time, and git push rights decide who may reserve.
- **Prerelease uniqueness:** `{DateTime}` comes from the runner's clock in UTC, not the database's. Two runs of a line
  in the same second get the same label, and clock skew between runners can sort a later build first (ADR 0024 R3).
- **Publish order:** concurrent stable builds take turns for the lease but may publish in any order. "Latest" still
  resolves correctly. Workflows that care can keep a `concurrency:` group, which no longer has to wait for indexing.

## 4. Expected feeds **(removed, ADR 0024, ADR 0025)**

Expected feeds (ADR 0003, ADR 0017), the feed watcher and import (ADR 0011, ADR 0016) were built in Phase 5 to keep
the server's counter right: versions pushed outside Versioneer raised it, and the `seen`/`gap` status made retried
bumps safe. With the tags as the store none of that is needed: a version counts when its release tag or marker exists,
re-runs are found by their trailers, and nothing needs to wait for a feed. `vnr record` and `vnr import` went with step
1 of the tag store, the rest with step 3 (§15): the stored versions, expected feeds, the watcher with its job table,
`versions:import` and `vnr feeds`. Taking the first lease of a package reads no feed any more.

### 4.1 Feed sources per package manager **(removed, ADR 0025)**

Built in Phase 5 (`Versioneer.Feeds`: `nuget-v3`, `npm` and `cargo-sparse`, with an allow-list and SSRF guard for
server-side fetching; ADR 0011, ADR 0016) for import and watching, with read-only credentials for private feeds on
self-hosted instances (ADR 0018). The server and the numbering read no feed any more, so the library, the credentials and
`vnr feed-credentials` are removed (Kim, 2026-12-20).

An existing package's history now comes in as tags: SPP's `v.X.Y.Z` tags already match the default `tagPattern`;
other histories get tags with `vnr tag create`.

## 5. Domain model

### 5.1 Entities

- **Account**: a user or an organization. Organizations have members with roles (`owner`, `maintainer`, `reader`) and
  may have **verified domains** (§6.3).
- **Identity**: a sign-in method linked to a user (GitHub, Microsoft, Google, GitLab, or a self-host OIDC provider).
  One user can link several. Linking only happens explicitly while signed in, **never automatically by matching email**.
- **Name claim**: `(ecosystem, pattern)` owned by an account. Created implicitly with the first trust policy for that
  name (§6), or by the admin.
- **Package**: `(ecosystem, name)` under a claim; the unit the lease serializes. The first lease creates its row, with
  the caller's account. It has no settings: the scheme and the patch step are in `versioneer.yml` (ADR 0025).
  - *Co-versioned IDs*: SPP/spt workflows version one "versioning project" and apply that version to every package in
    the solution via `GlobalVersion`. The package carries those sibling IDs, protected by the same claim.
- **Lease** (ADR 0022): package, stage, commit, run identity, state (`waiting`, `held`, `ended`), position, fence,
  expiry, hold time, end reason (`released`, `expired`, `abandoned`, `dropped`).
- **Release tag and pending marker** (in git, not on the server; ADR 0024): `<tag prefix><version>` in `refs/tags/`,
  and an annotated tag object at `<marker prefix><tag name>` (`refs/versioneer/pending/v.1.3.20`), with the trailers
  `Versioneer-Run`, `Versioneer-Run-Attempt`, `Versioneer-Base`, `Versioneer-Stage` and `Versioneer-Bump`.
- **Trust policy**: see §7. Deploy keys, and the allocations and observations of the first design, are gone (ADR 0025).
- **Audit event**: configuration changes (accounts, claims, trust policies and pinned IDs) and the creation of a package
  by its first lease. Events of removed features (deploy keys, package settings, feeds, imports) stay readable. Sign-ins
  come with Phase 7. Leases aren't audited; auditing them would be new work.

### 5.2 Ecosystems

Each ecosystem plugs in a version parser and validator, name normalization and a manifest writer (§10). It also says
which schemes it accepts (§3.2): `nuget` accepts all of them; `semver`, `cargo` and `npm` only three-part versions
(`three-part`, and calendar patterns with three parts).

| Ecosystem | Names | Versions |
|---|---|---|
| `nuget` (v1) | case-insensitive | NuGet.Versioning: 4-part revision, SemVer 2 |
| `semver` (v1, generic) | case-sensitive | strict SemVer 2.0 |
| `cargo` (v1.x) | crates.io rules (`-` and `_` count as the same) | SemVer 2 |
| `npm` (v1.x) | lowercase, `@scope/name` | SemVer 2 |
| `pypi` (later) | PEP 503 | PEP 440 (different prerelease format, e.g. `1.2.5.dev20261124`) |

### 5.3 Versioning logic lives in `Versioneer.Domain`, used by `vnr` **(decided; the shared numbering is ADR 0024 C1)**

SPP's formatting and mode logic (`PackageVersioner`, `NamedFormatString` formats) is **re-implemented in
`Versioneer.Domain`** (`VersionCalculator`), not shared with SPP as a library: SPP targets `netstandard2.0`, depends on
NuGet.Protocol and Sundew.Base, and isn't AOT-annotated. SPP keeps its own copy for local builds (§10.4).

The numbering rules moved into `Versioneer.Domain` too (ADR 0024 decision 14), and `vnr` numbers with them, with the
taken versions from git:
- `ReleaseRules`: in order, hotfix, hotfix room, hotfix preview, no release on the history. The ways out the messages
  suggest are a parameter (`ReleaseRemedies`, by default `.Client`: "set patchStep in versioneer.yml").
- `ReleaseNumbering.Next`: forced version, calendar, hotfix, ordinary, no A.
- The server numbers nothing: its `NextVersionService` is gone (ADR 0025).

To keep everything producing the same versions there are two test-case files in
`Source/Versioneer.Development.Testing/Spec/`:
- **`Spec/test-vectors.json`** is **generated from SPP's actual code** by `Versioneer.Development.SppVectorGenerator`.
  It covers every mode, prerelease and metadata format, prefix and postfix, force and format versions. Regenerate it
  when SPP changes.
- **`Spec/bump-vectors.json`** is written by hand, because SPP has no schemes and no out-of-order rule. Every request runs through `ReleaseNumbering`
  (`ReleaseNumberingVectorTests`): `release-base/*`, `patch-step/*` and `calendar/*`. The cases only the server's
  allocation ran (current line, retried bumps) are deleted.

SPP's tests run copies of both files, so a change of SPP's numbering fails there; the cases where SPP is meant to differ
are listed in its `VersionFacadeBumpVectorTests`.

Supported formats: `{Stage} {DateTime} {DateTimeValue} {Prefix} {Postfix} {Metadata} {Parameter}`.

### 5.4 Stage matching stays on the client

Regex stage matching contains feed URLs and push secrets, so it stays in the CI tool. `vnr prepare` and
`vnr conclude` find the stage the same way: from spt's stage file (`--stage-file`, ADR 0019), or by matching the git ref
(`-r`/`--ref`; default the CI system's ref, else git's current branch) against the stages in `versioneer.yml`, or from
`-s`/`--stage`; there is one way to give it, never both. The stage file or `--stage` named `none`, with no stage of
that name in `versioneer.yml`, is the built-in stage `none`: always a prerelease, `[Prefix-]u{DateTime}-none[-Postfix]`
(ADR 0024 decision 12).

## 6. Names: claims and protected names

### 6.1 Claims are created with trust policies **(decided)**

There is no separate "claim a name" step. Creating a trust policy (§7.1) for a name or prefix claims it for the account. The claim fails if it conflicts with the rules below.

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

No static API keys. Every non-human caller gets a token lasting at most 15 minutes from one exchange endpoint. A CI job
sends its **OIDC token**; the bootstrap admin sends an assertion signed with the **admin key** (§7.2). **No GitHub App
is needed (decided)**: GitHub issues OIDC tokens to any workflow with `id-token: write`, and Versioneer verifies them
against GitHub's public signing keys. The fallback for CI without OIDC, deploy keys, is removed (ADR 0025).

The server guards only the lease: taking it needs a CI job's workload identity and the `stable` grant. What a build
reserves and releases is decided by git push rights to `refs/tags/` and the marker prefix; `vnr complete` needs no
token, and prereleases need none at all.

```
POST /v1/auth/token
  grant_type=urn:ietf:params:oauth:grant-type:token-exchange  subject_token=<OIDC JWT>             (RFC 8693)
  grant_type=client_credentials  client_assertion_type=…:jwt-bearer  client_assertion=<signed JWT>  (RFC 7523, admin)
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
- `exp` and `nbf` are checked, and `jti` is remembered in the database until the token expires, so a token can't be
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
      ref: ["refs/heads/main", "refs/heads/release/*", "refs/heads/hotfix/*"]   # every ref that builds stable versions
    allow: [stable]
```

**Repository-ID pinning.** Policies store `repository_id` and `owner_id`, so someone who recreates a deleted repo
under the same name isn't trusted. The IDs are resolved when the policy is created, using the signed-in user's GitHub
token. For `owner/*` patterns, the owner ID is pinned and repo IDs are pinned the first time each repo is used.
Until sign-in (Phase 7), `vnr trust apply` looks the IDs up on GitHub's API, a policy file may give them, and IDs
nobody gave are pinned the first time a token is exchanged (ADR 0014).

`allow` takes `stable`, `prerelease` and `bump`. `stable` lets a job take the lease. `prerelease` and `bump` were grants
for the server's allocation; they are still accepted and stored, but authorize nothing (ADR 0025). A policy file for
`vnr trust apply -f` holds one `package` and its `policies`, as above, plus an optional `account`.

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

With a fixed token (GitLab's `id_tokens`, Azure DevOps, a generic issuer) the server exchanges it only once: the lease
keeper renews with `vnr prepare`'s access token, and `vnr conclude` needs a token of its own (ADR 0024 R7).

### 7.2 The admin key, and no deploy keys

**Bootstrap admin (decided, ADR 0012):** `Versioneer:Admin:PublicKey` holds a P-256 public key. The admin signs client
assertions (RFC 7523) with `kid` = `admin` and gets the scope `admin`; no shared secret is stored. Until sign-in
(Phase 7) the admin manages accounts, claims and trust policies, reads the audit log, and may read and release any
lease, but can't take one.

```powershell
vnr key generate --out versioneer-admin
vnr account create sundews --key-id admin --private-key versioneer-admin.pem
```

- `vnr key generate` creates an **ECDSA P-256 key pair; assertions are signed with ES256**. The server also accepts P-256
  public keys from `ssh-keygen -t ecdsa` and from `openssl`. Why not Ed25519: .NET 11 has no built-in Ed25519 (checked
  in the Phase 0 spike), Microsoft.IdentityModel doesn't support EdDSA, and Azure Key Vault can't hold Ed25519 keys,
  which matters for vault signing later. Ed25519 can be added later through a library if users ask for it.
- `VERSIONEER_KEY_ID` (`admin`) and `VERSIONEER_PRIVATE_KEY` (PEM text or a file) can hold the key instead; `vnr` never
  takes a key's contents on the command line (ADR 0013). `vnr` signs a 60-second assertion with a unique `jti`.
- Later: sign through a vault (`--signer azure-keyvault://…`, PKCS#11, TPM) so the private key isn't a file.

**Deploy keys**, the fallback for CI without OIDC (ADR 0004, ADR 0012), are removed (ADR 0025): they couldn't take the
lease, and prereleases need no key, so nothing was left for them to do. CI without OIDC tokens (e.g. Jenkins without the
OpenID Connect plugin) gets no stable version, which is accepted (Kim, 2026-12-20).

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
- **Self-host bootstrap:** the bootstrap admin's key, `Versioneer:Admin:PublicKey` (§7.2, ADR 0012), for first setup.
  Remove the setting once the OIDC provider is connected.

### 7.4 Other protections

- TLS only. Rate limits per identity and per IP.
- An append-only audit log.
- Versions are read from git, not from the server. The server makes no outgoing requests except for the OIDC issuers'
  keys.
- Pushes of `vnr` use `--no-verify` and `--porcelain`; its git calls never prompt (`GIT_TERMINAL_PROMPT=0`).
- Go through the OWASP API Top 10 before going public.
- **GDPR:** host the public instance in an EU region. Store minimal personal data (identity, email, audit log), and
  have a data export and deletion flow.

## 8. Onboarding **(decided: explicit sign-in, no implicit ownership, no GitHub App)**

1. **Sign in** with GitHub, Microsoft, Google or GitLab. This creates the account. Optionally create an organization
   and verify its domain (§6.3). (Until Phase 7 the admin creates the account.)
2. **Add a trust policy** for a name or prefix that allows `stable`. This claims the name. For GitHub: a policy file
   (§7.1) and `vnr trust apply -f trust.yml`.
3. **Bring the releases as tags.** ~~Set expected feeds~~ (superseded, ADR 0024). Releases count when their tags match
   `tagPattern`; SPP's `v.X.Y.Z` tags already do. Otherwise tag them, or give the first build a `base`.
4. **Add `versioneer.yml`** and the `vnr` steps to the pipeline (§10, §14), with `contents: write` and
   `id-token: write`.

## 9. API (v1)

The API since the server shrink (ADR 0025).

```
# Leases (ADR 0022): taken by workload identities only (403 LeaseRequiresWorkload) with the stable grant; one held lease
# per package, first come, first served. The first lease creates the package.
POST   /v1/packages/{eco}/{name}/leases                  { stage, commit?, runId?, runAttempt?, holdSeconds? }
  → 200 { id, state:"waiting|held|ended", position, fence, expiresAt, holdUntil,
          endReason:"released|expired|abandoned|dropped" }           # 400 CommitMismatch
GET    /v1/packages/{eco}/{name}/leases/{id}             # poll; keeps it alive; 403 LeaseOwnedByAnotherRun, 404
POST   /v1/packages/{eco}/{name}/leases/{id}/renew       # 410 LeaseEnded
DELETE /v1/packages/{eco}/{name}/leases/{id}             # 204, also when ended or unknown

# Accounts, names, trust
POST/GET        /v1/accounts                             # admin until Phase 7
POST/GET        /v1/accounts/{account}/claims            # POST { pattern, allowProtected }: admin; the latter overrides §6.3
  → { id, pattern, protectedOverride, createdAt }
GET/PUT         /v1/accounts/{account}/trust-policies   # PUT: one pattern's policies; creates or extends claims
DELETE          /v1/accounts/{account}/trust-policies/{name}
POST/GET/DELETE /v1/accounts/{account}/domains          # DNS TXT verification (Phase 7)
GET  /v1/audit?target=                                  # admin
GET  /v1/info, /v1/oidc/issuers                         # the instance, and the issuers and audience it trusts
POST /v1/auth/token                                     # §7: a CI job's OIDC token, or the admin key; OAuth error format
GET  /.well-known/jwks.json                             # the current and next signing key
GET  /openapi/v1.json
GET  /health/live, /health/ready
```

Other conventions: errors use RFC 9457 problem+json with a `code` (the token endpoint uses OAuth's format), and the
API is described with OpenAPI. There are no package endpoints: a package is only a row its leases lock. The UI (Phase 7)
needs a read of packages and their leases; today a lease is found by its ID only.

## 10. Clients and build-system integration **(decided)**

Principle: **the version is an input to the build.** It is decided before the build starts and passed in, as
`GlobalVersion` is today. `vnr` computes the whole version string from the release tags and markers; the server only
serializes stable builds.

### 10.1 `versioneer.yml` (in the repo)

All integrations read the same file. It replaces long command lines.

```yaml
server: https://versioneer.example.com   # the lease; prereleases don't call it
package: nuget/Sundew.Packaging.Publish
scheme: three-part                       # or four-part, calendar:YYYY.MM.N (§3.2); default three-part
patchStep: 10                            # 1 (default), 10 or 100; above 1 only on three-part (§3.2)
tagPattern: "v.*"                        # release tags: a literal prefix and one trailing *; default v.*
markerPrefix: refs/versioneer/pending/   # pending markers: under refs/, outside refs/tags/, refs/heads/, refs/remotes/
remote: origin                           # where tags and markers are fetched from and pushed to
base: { from: Source/Sundew.Packaging.Publish/Sundew.Packaging.Publish.csproj }   # or "1.2"; only before the first release
stages:
  production:  { match: "refs/heads/(main|release/.+|(?<Hotfix>hotfix/.+))" }
  integration: { match: "refs/heads/develop", prerelease: "u{DateTime}-{Stage}" }
  development: { match: "refs/heads/(?:feature/(?<Postfix>.+)|bugfix/(?<Postfix>.+))",
                 prerelease: "u{DateTime}-{Stage}-{Postfix}" }
bump:            # taken from the current run, never fixed (§3.3)
  commitMessage: { major: "=>\\s*major", minor: "=>\\s*minor" }
  input: VERSIONEER_BUMP            # e.g. set from a workflow_dispatch input
write: [Directory.Build.props]      # optional: Cargo.toml, package.json, …
```

Built in Phase 3 (ADR 0013): `vnr` looks for the file in the current folder and above, up to the git root. Stages are
tried in order; a stage without `match` is a fallback; `stable: true|false` overrides the default (stable when there is
no `prerelease` format); `prefix`, `postfix`, `metadata` and `metadataFormat` may be set per stage; a stage's
`Hotfix` group marks its hotfix branches (ADR 0023). `patchStep`, `tagPattern`, `markerPrefix` and `remote` came with
ADR 0024 (decision 7); `--tag-pattern` and `--remote` override them in `vnr prepare`, `vnr conclude` and
`vnr complete` alike. Globs don't let `*` cross `/`, so a unit's pattern keeps the version in the last path segment
(`Unit/v.*`).

### 10.2 `vnr`, the universal client

- Distributed as Native AOT single-file binaries (win/linux/mac, x64/arm64) on GitHub Releases, plus a .NET tool. npm
  and cargo users need no .NET SDK. Needs git 2.31 or later.
- Commands: `prepare`, `conclude`, `complete`, `tag list|fetch|check|create|prune`, `lease keep`, `trust`, `account`,
  `key generate` and `token`; planned: `login`, `domains` and `packages`. Removed: `next` and `record` (ADR 0024 decision 13),
  `latest`, `status` and `import` (Kim, 2026-12-20: they read or filled the server's stored versions), `feeds` and
  `feed-credentials` (Kim, 2026-12-20, ADR 0025) and `deploy-key` (ADR 0025; its `generate` is `key generate`). `await`,
  planned for the feed status, has nothing left to wait for.
- **`vnr tag`** (ADR 0024 decision 14), for people outside a pipeline: `list` and `check` read the remote's release tags
  and markers, `fetch` makes the local ones the same, `create` makes a release tag by hand, and `prune` settles markers
  no run will complete, by what a NuGet v3 feed has.
- **`vnr prepare`** (ADR 0024 decision 8), on a stable stage: needs the full history, takes the lease and waits in line,
  fetches the release tags and markers (`git fetch --prune --no-tags` with their two refspecs only), finds A, detects a
  re-run, refuses a commit that is released already or reserved by another run unless `--force-version` is given,
  decides a hotfix, and starts the lease keeper (`vnr lease keep`, a detached `vnr` that renews the lease every 15 s).
  Outputs `{Lease}`, `{BaseVersion}`, `{BaseCommit}`, `{BaseSource}` (`tag` or `marker`), `{BaseSince}`
  (`commit:<sha>`, for `sva --since`), `{ReusedVersion}` and `{Hotfix}`. On a prerelease stage it takes no lease
  (`none`) and reads one `git ls-remote` merged with the local refs (`--offline`: local refs only).
- **`vnr conclude`** (decision 9): when the job didn't succeed it only releases the lease. Otherwise it numbers the
  version locally with the bump from `--analysis` or `--bump` (else the commit message); on a stable stage it fetches
  again, reuses a re-run's version, renews the lease (the fence), checks the remote, reserves the version with a
  create-only marker push read back with `ls-remote`, and releases the lease. Prereleases and the stage `none` are
  numbered with the runner's UTC clock, without a push or the server. Outputs the version's fields plus `{MarkerId}`,
  `{Reused}` and `{LineMoved}`. It alone takes the prerelease options (`--prerelease-format`, `-pp`, `-ps`).
- **`vnr complete --version <v> --publish-outcome <o> [--marker <oid>]`** (decision 10) needs no server. `success`
  turns this build's marker into the release tag in one `git push --atomic` (on a host without atomic pushes, the
  tag first and then the marker); `skipped` deletes the marker when it is this run attempt's own; `failure`,
  `cancelled`, blank or unknown keep it. A blank or prerelease version does nothing, so CI runs it with
  `if: always()`. Outputs `{Version}`, `{Outcome}`, `{Result}` (`completed`, `already-completed`, `kept`, `abandoned`,
  `nothing`) and `{Tag}`.
- `conclude` can print the version, write CI outputs and environment variables (`>|version={Version}{NL}`, compatible
  with spt's `-o` / `-of`), and **write the version into manifests** (`--write`, or `write` in `versioneer.yml`):

    | Manifest | What is written |
    |---|---|
    | `Directory.Build.props` / `*.csproj` | `Version` |
    | `Cargo.toml` | `package.version`, and workspace versions |
    | `package.json` | `version` |
    | `pyproject.toml` (later) | `project.version` |
    | `gradle.properties` (later) | `version` |
    | `pom.xml` (later) | `${revision}` |
- Detects GitHub, GitLab, Buildkite, CircleCI and Azure tokens automatically (§7.1). The run's ref, ID, attempt and
  commit message come from GitHub Actions, GitLab, Azure Pipelines, Buildkite, CircleCI and Jenkins variables. Exit
  codes: 0, or 1 for errors (exit code 2 went with `vnr import`); numbering errors print their code
  (`vnr: OutOfOrder: …`).
- History: Phase 3 (ADR 0013) built `next`, `record`, `latest`, `status`, `import` (`git`, `file`), `deploy-key` and
  `token`; Phase 4 (ADR 0014) `trust` and the OIDC tokens; ADR 0022 `prepare`, `conclude` and the lease keeper; ADR
  0024 the git store, `complete`, and the removals above.

### 10.3 Ecosystem-specific integrations

| Ecosystem | Integration |
|---|---|
| .NET | **SPP** (MSBuild, §10.4) for local builds. In CI, `vnr prepare` and `vnr conclude` replace `spt stage-build`'s version lookup (same stages and output formats) and pass the version as `SppForceVersion` or `GlobalVersion`; `spt stage` and `spt push` stay. spt needs no `--versioneer` option **(decided, ADR 0014)**. |
| Rust | `vnr conclude --write Cargo.toml` before `cargo build` / `cargo publish`. A thin `cargo versioneer` subcommand comes later. **`build.rs` doesn't work for this:** Cargo reads the version from `Cargo.toml` before `build.rs` runs, and `cargo publish` uses the manifest. `build.rs` can still embed the stage or git hash in the binary. |
| npm | `vnr conclude --write package.json` (equivalent to `npm version <v> --no-git-tag-version`) |
| Python (later) | A Hatch / setuptools dynamic-version plugin that reads the release tags |
| Gradle / Maven (later) | `-Pversion=` / `-Drevision=`, or a Gradle plugin |

### 10.4 SPP (MSBuild)

- ~~`SppVersioneer` (server URL) and a `versioneer+https://…` entry in `SppLatestVersionSources`~~: superseded (ADR
  0022, ADR 0024). SPP doesn't call the server.
- **Local builds** compute the local version as SPP does today (NuGet sources, then the base version) and append the
  `u<UTC>-local` suffix (ADR 0022).
- **In CI** SPP builds the version `vnr conclude` reserved (`-p:SppForceVersion=<fullVersion>`) with the release notes
  `spt release-notes` wrote (`-p:SppReleaseNotesFile=release-notes.md`).
- SPP and spt read pending markers next to the release tags they already read (step 2, §15), so a version they
  compute never takes one a run has reserved.
- ~~SPP as the only CI tool, allocating stable versions itself~~: superseded; a stable version needs the lease and a
  marker, which `vnr` handles. ~~The offline cache~~: dropped (ADR 0022).

### 10.5 GitHub Action (optional)

`sundews/setup-versioneer@v1` installs `vnr`. It's a convenience; no post-step cleanup is needed.

## 11. Fallback when Versioneer or the remote can't be reached

Prereleases and `vnr complete` follow from ADR 0024; the stable fallback is open (§16 item 8).

| Context | Default behaviour |
|---|---|
| Local prerelease (SPP) | Not applicable: local builds don't read Versioneer (ADR 0022). SPP uses NuGet sources, then the base version, as today. |
| CI prerelease (`vnr`) | Needs no server. Reads one `git ls-remote` merged with the local refs; when that fails, the local refs with a warning; `--offline` reads only the local refs. |
| CI stable | **Fail the build.** The lease needs the server, and the reservation needs a push to the remote. |
| `vnr complete` | Needs no server, only git. A failed push fails the step and keeps the marker; a re-run completes it. |

Requests use a short timeout (5 s outside CI, 10 s in CI) and retry with backoff in CI.

The feed fallback for stable builds was dropped in revision 5; it would bring back the indexing lag and create
versions nothing reserved. An outage is handled by running several replicas (§12.1) and re-running the job. In an
emergency, build with an explicit version (`-p:Version=`) and create its release tag by hand, so later builds count
it; ~~record it with `vnr record`~~ (removed, ADR 0024). Whether a stable build may go on without the lease when the
server can't be reached is open (§16).

## 12. Technology choices

**Decided: C# on .NET 11, with Native AOT for both the server and `vnr`** (ADR 0006). Native AOT gives a small image,
fast start-up and low memory, close to what Rust would give, while staying in the same ecosystem as SPP and spt.

Native AOT rules out anything that depends on runtime reflection or code generation. That shapes most of the choices
below:

| Concern | Choice | Why / AOT note |
|---|---|---|
| Server | **ASP.NET Core Minimal APIs** on `WebApplication.CreateSlimBuilder`, `PublishAot=true` **(decided)** | Endpoints go through the Request Delegate Generator. JSON uses `System.Text.Json` source generation only (`JsonSerializerIsReflectionEnabledByDefault=false`). Configuration binding and options validation use their source generators. |
| Persistence | **PostgreSQL 17**, or SQL Server 2019+/Azure SQL Database (ADR 0026) **(decided)** | The lease line (package row `FOR UPDATE`), unique indexes. |
| Data access | **Npgsql** (`NpgsqlSlimDataSourceBuilder`) with hand-written SQL. Dapper.AOT if mapping gets tedious. **No EF Core.** **(proposed)** | EF Core's AOT support (precompiled queries) is still experimental. The schema is small, and the lease queries need exact SQL anyway. |
| Migrations | Numbered `.sql` files embedded as resources, applied at start-up by a small runner under a lock of the database **(proposed)** | No reflection. Safe with several replicas starting at once. |
| Background work | A hosted worker in the same app, with a Postgres job table (`FOR UPDATE SKIP LOCKED`) **(decided)** | No job runs today: the job table went with the feeds (ADR 0025), and expired leases end when the next call looks at them. Phase 7's DNS re-checks need a new table, without extra infrastructure and safe with several replicas. |
| Token validation | `Microsoft.IdentityModel.JsonWebTokens` with Versioneer's own JWKS cache **(proposed, verify AOT warnings in the Phase 0 spike)** | Validates CI OIDC tokens (§7.1) and the admin key's assertions (§7.2). Versioneer's own access tokens are short-lived JWTs too. |
| Human sign-in | ASP.NET Core cookie + OAuth/OIDC handlers if they publish without AOT warnings. Otherwise a small hand-written authorization-code + PKCE flow. **(proposed, Phase 0 spike)** | Only four providers plus generic OIDC (§7.3), so a hand-written flow stays small. |
| YAML | **YamlDotNet** without reflection: the node model for `protected-names.yaml` (ADR 0012), the static (source-generated) context or the node model for `versioneer.yml` and trust policies **(proposed)** | The reflection-based deserializer doesn't work under AOT. |
| Versions | **NuGet.Versioning** for `nuget` and `semver` (strict `SemanticVersion` parsing for the latter) **(decided)**. Publishes without AOT warnings. | Same comparison and normalization rules as nuget.org and SPP. |
| OpenAPI | `Microsoft.AspNetCore.OpenApi`, document generated at build time **(proposed)** | Works with AOT; the published binary doesn't need the generator. |
| Web UI | **RazorSlices** (source-generated Razor templates) + htmx **(proposed)** | Razor Pages, MVC and Blazor aren't AOT-compatible. The UI has few pages. |
| `vnr` CLI | .NET 11 Native AOT single binary in the same repo **(decided)**. Command-line parser: **Sundew.CommandLine (decided, ADR 0013)**, 10.0.20 or later; publishes without AOT warnings. A dotnet tool with AOT packages per RID plus an `any` fallback. The git store runs `git` 2.31 or later as a process (ADR 0024). | Starts fast, no runtime needed. Logic in `Versioneer.Client`; the API types mirror the server's and are checked by end-to-end tests. |
| Container | `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled-extra` (Ubuntu 26.04, with ICU for the SQL Server driver), non-root, multi-arch, SBOM + provenance, cosign, GHCR **(decided, ADR 0015)** | An AOT binary needs only `runtime-deps`. Native AOT can't cross-compile between operating systems, so the Linux binaries are built on Linux, per architecture. |
| Self-host | `docker compose` (versioneer + postgres) **(decided)** | PostgreSQL is the default. |
| Hosting targets | **Provider-neutral server** **(decided)**: one image, any PostgreSQL 16+, secrets (token signing key, Data Protection key) from a mounted file or environment variable everywhere. Azure Key Vault is an optional source, not a requirement. Deployment templates for **Azure** (Container Apps + PostgreSQL Flexible, Bicep) and **Fly.io + Neon** (`fly.toml`), next to `docker compose`. | Self-hosters pick their provider; nothing in the code depends on one. |
| Public instance | **Azure Container Apps** (at least 2 replicas across zones) + **zone-redundant Azure PostgreSQL Flexible** (General Purpose D2ds_v5) with its built-in PgBouncer, West Europe. **(decided, ADR 0008)** Database cost, list prices 2026-11: about $159/month without a standby, $318/month with the zone-redundant standby, $194/month with a 1-year reservation. Staging can use a Burstable B1ms (about $19/month, free for the first 12 months on a new account). | One write region (§12.1), so the public instance runs on one provider. Azure keeps the database in the same network and zones as the containers. With Fly.io + Neon, every query of a lease call crosses providers, which lengthens the time the package row is locked. Neon's compute also runs in one zone, and scale-to-zero would have to be turned off to avoid cold starts. |
| Observability | OpenTelemetry → OTLP, `/health/live`, `/health/ready` **(proposed)** | The OpenTelemetry .NET SDK supports AOT. |
| Tests | **TUnit + AwesomeAssertions** (as in Sundew.Base) **(decided)**. A real PostgreSQL (`VERSIONEER_TEST_POSTGRES` or `.local/`; in CI the runner's own), concurrency tests, the test-case files (§5.3), a fake OIDC issuer, scratch git repositories with a local bare remote for the git store. **Plus an AOT smoke test in CI.** | Unit tests run on the JIT, which doesn't show AOT-only failures (trimmed members, missing source-generated JSON types). So CI also publishes the AOT binaries and runs a smoke test against them. |
| Code style | StyleCop.Analyzers + .NET analyzers, warnings as errors, `IsAotCompatible=true` on every library **(decided)** | `IsAotCompatible` turns on the trim and AOT analyzers at build time, so problems show up before publishing. |

### 12.1 Scaling and availability **(decided)**

The server keeps no state of its own; all state is in its database (PostgreSQL below; SQL Server has its own locks for
the same, ADR 0026). Any number of instances, on any number of VMs, can
run behind a load balancer **without sticky sessions**.

- **Leases are safe across instances.** Taking, polling, renewing and releasing a lease lock the package row
  (`SELECT … FOR UPDATE`) and rely on unique indexes, never on in-process locks. Calls for the same package take turns;
  calls for different packages run in parallel. Versions themselves are reserved in git, not in the database (ADR
  0024).
- **Everything that must be shared lives in the database or in shared configuration:**

  | Concern | Where it lives |
  |---|---|
  | The lease line | The package's lease rows, under the package row lock. Per-IP and per-identity request throttling may stay per instance, or move to the load balancer. |
  | `jti` replay protection (§7) | A Postgres table with a unique `jti` and an expiry; expired rows are deleted when new ones are added. |
  | Signing key for Versioneer's access tokens | Shared configuration: a mounted file or secret, or optionally Key Vault on Azure. The JWKS endpoint publishes the current and the next key so keys can be rotated without downtime. |
  | ASP.NET Data Protection keys (sign-in cookies, OAuth `state`) | Postgres, through a small Npgsql `IXmlRepository` (the built-in database store uses EF Core, which doesn't work with Native AOT), encrypted with a shared certificate or Key Vault key. |
  | Background jobs | None today (ADR 0025). Phase 7's DNS re-checks get a job table (`SKIP LOCKED`), so each job runs once, with a unique key per time slot, so two instances never schedule the same run. |
  | Migrations | Run at start-up under a transaction-level advisory lock (`pg_advisory_xact_lock`), so only one instance migrates. |
  | OIDC issuer keys (JWKS) | Cached per instance. That's fine: it's only a cache. |

- **The limit is one Postgres primary for all writes.** A lease call is a short transaction of a few queries, and only
  stable builds make them, so this is far above CI build rates.
- **Connections:** instances × pool size can exceed Postgres's connection limit. Use a connection pooler: Azure
  Postgres Flexible's built-in PgBouncer, or PgBouncer when self-hosting. In transaction mode, Versioneer must not use
  session-level advisory locks or other session state, and prepared statements need PgBouncer 1.21 or later.
- **One write region.** Instances may be spread across availability zones in one region. Writing from several
  regions at once would need a distributed SQL database (e.g. CockroachDB or YugabyteDB); not planned.
- **Availability matters more than scale.** CI stable builds fail when Versioneer can't be reached (§11); prereleases
  and `vnr complete` don't need it. The public instance runs **at least 2 replicas across zones**, with a
  **zone-redundant Postgres standby**. Native AOT start-up is fast, so new replicas are ready almost at once.
- **Self-hosting:** `docker compose` covers one VM. For several VMs, run the same image on each, behind a load
  balancer, with one shared Postgres, signing key and Data Protection key ring. The self-host docs describe both.

## 13. Migration from package feeds

1. Sign in and add a trust policy for the prefix that allows `stable` (§7.1).
2. Make sure the existing releases are tags that match `tagPattern`: SPP's `v.X.Y.Z` tags already do. Otherwise tag
   them, or give the first build a `base`. ~~Set the expected feeds and run `vnr import`~~ (superseded, ADR 0024;
   `vnr import` is removed): the tags are the import.
3. Let the CI job push `refs/tags/` and the marker prefix (`refs/versioneer/pending/`); a host that hides or refuses
   that namespace needs another `markerPrefix`.
4. Add `versioneer.yml` and the steps of §14 in place of `spt stage-build`'s version lookup, with `fetch-depth: 0`,
   `contents: write` and `id-token: write`.
5. Remove the steps `vnr` replaces: the one that tags the stable version, and `spt await`. Remove or narrow a step that
   deletes the ref that triggered the build (the Sundew repositories' "Remove release tag"): when `main` or a `hotfix/`
   branch builds stable versions, it would try to delete that branch. Keep the `concurrency:` group only if publish
   order matters.
6. Decide what releases. With `main` as a production ref every push to it releases, the migration's own commit too.
   To keep releasing by `=> release` or a tag, give `main` a prerelease stage in `versioneer.yml`, named like spt's
   (e.g. `ci`). The trust policy must allow every ref that builds stable versions: a build spt promotes on `main` has
   the ref `refs/heads/main`.

## 14. Target CI workflow (GitHub)

The pipeline of the README (ADR 0024): Prepare → Version analysis → Version → build with the version → Publish →
Complete → the GitHub release.

```yaml
permissions: { contents: write, id-token: write }   # contents: the tag and marker pushes; id-token: the lease (§7.1)
defaults: { run: { shell: pwsh } }   # in bash, write $GITHUB_OUTPUT instead of $env:GITHUB_OUTPUT
steps:
  - uses: actions/checkout@v7
    with: { ref: '${{ github.sha }}', fetch-depth: 0 }  # by commit, so a re-run works when the starting tag is gone
  - name: Stage
    id: stage
    run: >                            # the production pattern's Hotfix group marks hotfix branches (ADR 0023)
      spt stage --stage "${{ github.ref }}" --stage-file stage.json
      --production "refs/(heads/(main|release/.+)|heads/(?<Hotfix>hotfix/.+)) => ..." --development "..."
      -o ">|stage={Stage}{NL}" ">|isStable={IsStable}{NL}" --output-file $env:GITHUB_OUTPUT
  - run: dotnet restore
  - name: Prepare
    id: prepare
    run: >
      vnr prepare --stage-file stage.json --force-version '"${{ secrets.SPP_FORCE_VERSION_IF_SET }}"'
      -o ">|lease={Lease}{NL}" ">|baseVersion={BaseVersion}{NL}" ">|baseSince={BaseSince}{NL}"
      ">|hotfix={Hotfix}{NL}" --output-file $env:GITHUB_OUTPUT
  - name: Version analysis
    if: steps.prepare.outputs.baseSince != ''
    run: >
      sva --projects Source/Shop.slnx --result prediction.json
      --since ${{ steps.prepare.outputs.baseSince }} --base-version ${{ steps.prepare.outputs.baseVersion }}
      --max-bump "${{ steps.prepare.outputs.hotfix == 'true' && steps.stage.outputs.isStable == 'true' && 'patch' || '' }}"
      --base sources
  - name: Version
    id: version
    if: always()
    run: >
      vnr conclude --stage-file stage.json --lease "${{ steps.prepare.outputs.lease }}"
      --analysis prediction.json --hotfix "${{ steps.prepare.outputs.hotfix }}" --job-status "${{ job.status }}"
      --force-version '"${{ secrets.SPP_FORCE_VERSION_IF_SET }}"'
      -o ">|version={Version}{NL}" ">|fullVersion={FullVersion}{NL}" ">|markerId={MarkerId}{NL}"
      --output-file $env:GITHUB_OUTPUT
  - run: spt release-notes ... --version ${{ steps.version.outputs.version }} --output release-notes.md
  - run: >
      dotnet build --no-restore -p:SppForceVersion=${{ steps.version.outputs.fullVersion }}
      -p:SppReleaseNotesFile=release-notes.md
  - run: dotnet test --no-build
  - name: Publish
    id: publish
    run: spt push ... --skip-duplicate
  - name: Complete
    id: complete
    if: always()
    run: >
      vnr complete --version "${{ steps.version.outputs.version }}" --marker "${{ steps.version.outputs.markerId }}"
      --publish-outcome "${{ steps.publish.outcome }}"
      -o ">|result={Result}{NL}" ">|tag={Tag}{NL}" --output-file $env:GITHUB_OUTPUT
  - if: steps.complete.outputs.result == 'completed' || steps.complete.outputs.result == 'already-completed'
    env: { GH_TOKEN: "${{ github.token }}" }
    run: >
      gh release view "${{ steps.complete.outputs.tag }}" ||
      gh release create "${{ steps.complete.outputs.tag }}" --verify-tag --notes-file release-notes.md
  # No 'Await stable package publish' step, and no callback to Versioneer
```

`actions/checkout` keeps its token for the pushes of `vnr conclude` and `vnr complete`. Prepare and conclude run on
every stage, `none` included; the values are quoted, so a step that gives none passes a blank value, which counts as
not given. When the build or the tests fail, the publish is skipped and `vnr complete` deletes the run's marker; when
the publish fails, the marker stays and a re-run of the job publishes the same version.

## 15. Implementation phases

Each phase ends with something usable and tested. The estimates assume one developer working part-time on the project.
Phases 0 to 6 built the server-allocation design; items ADR 0024 and ADR 0025 superseded are marked *(superseded)* and
are gone from the code.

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
      `code`. Anonymous access only with `Versioneer:Api:AllowAnonymous=true` until Phase 2. *(Superseded: the
      allocation, line, rate limit and timestamps.)*
- [x] Tests: N parallel requests give distinct versions that only go up, re-runs get the same version, retried bumps
      don't bump twice, maintenance lines, and all test vectors pass. Concurrency tests run against **two server
      instances** sharing one database. Bump vectors run in memory and against PostgreSQL (except the two that set the
      clock).

### Phase 2: Schemes, API, deploy keys, bootstrap admin (≈1–2 weeks)
- [x] Versioning schemes (§3.2, ADR 0010), before the endpoints: `three-part`, `four-part` and `calendar:<pattern>` in
      the domain, with the line and bump rules per scheme; validation against the ecosystem; the package's scheme in a
      migration; `scheme` replaces `mode` in `next`; `forceVersion` and `versionFormat` leave the request;
      `versions:record` *(superseded)*. `Spec/bump-vectors.json` uses `scheme` (31 cases, 10 of them new: schemes and
      calendar).
- [x] Endpoints (§9), OpenAPI, problem+json, rate limiting, audit log. Import takes uploaded lists (server fetching
      is Phase 5) *(superseded: the package, version and import endpoints)*.
- [x] `/v1/auth/token` with the deploy-key assertion (RFC 7523) and `jti` replay protection in Postgres. Deploy keys
      create claims. *(Superseded: deploy keys (ADR 0025); the assertion stays for the admin key.)*
- [x] Shared signing key from configuration, JWKS with current and next key (§12.1).
- [x] Claim rules (§6.2): patterns, minimum length, overlaps, the protected-names list (`Source/Versioneer.Server/protected-names.yaml`). A
      default scheme on the claim *(superseded)*. Protected names need an admin override until verification (Phase 7).
- [x] Bootstrap admin key for self-host (ADR 0012); `vnr token` signs since Phase 3.

### Phase 3: `vnr` (≈1–2 weeks)
- [x] `vnr` (ADR 0013): `versioneer.yml`, stage matching, bump detection (commit message or input), `next` / `record`
      / `latest` / `status` / `import` / `deploy-key` (`generate`, `add`, `list`, `revoke`) / `token` (signing
      assertions, replacing `New-VersioneerToken.ps1`), spt-compatible output formats. `vnr import` with the `git` and
      `file` sources and `--dry-run`. Logic in `Versioneer.Client`; end-to-end tests run `vnr` against a real server.
      *(Superseded: `next`, `record`, `latest`, `status` and `import` are removed (ADR 0024, Kim, 2026-12-20), and `deploy-key`
      is `key generate` (ADR 0025).)*
- [x] Manifest writers: `Directory.Build.props`/csproj, `Cargo.toml`, `package.json`.
- [x] ~~spt `--versioneer` and `--bump-*` options~~: dropped; `vnr` gives spt workflows the version (ADR 0014).
- [x] Native AOT binaries + `dotnet tool` package: AOT packages for `win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`
      and an `any` fallback, built in CI as artifacts; `Source/Build/Test-AotSmoke.ps1` runs the AOT server and `vnr`
      end to end in CI. Not pushed to a feed yet; the package ID is `Versioneer.Tool` **(decided)**.

### Phase 4: OIDC trusted publishing (≈1–2 weeks)
- [x] Token-exchange grant (RFC 8693, ADR 0014): issuer config, JWKS caching, claim mappings for `github`, `gitlab`,
      `entra`, `generic`. Tested against a fake issuer, and in the AOT smoke test.
- [x] Trust policies (CLI, `vnr trust apply -f`), repository and owner ID pinning, policies create claims. A `bump`
      permission of its own (no longer guards `vnr` since ADR 0024).
- [x] `vnr` automatic token detection: GitHub Actions, `VERSIONEER_ID_TOKEN` (GitLab and others), Buildkite, CircleCI.
- [ ] ~~Migrate the Sundew.Packaging workflow as the first real user~~: now step 5 of the tag store (below).

### Phase 5: Feed sources, expected feeds and SPP (≈2 weeks)
- [x] `Versioneer.Feeds` (§4.1, ADR 0011, ADR 0016) with the `nuget-v3`, `npm` and `cargo-sparse` sources, shared by
      the server and `vnr`. Each source tested against recorded registry responses, including unlisted, yanked and
      unpublished versions. *(Superseded.)*
- [x] Allow-list and SSRF guard for server-side fetching (`Versioneer:Feeds:*`). Observation state and published
      time (migration 0004, Phase 2); re-imports now update them. *(Superseded.)*
- [x] `versions:import` with upload or server fetch; `vnr import --from nuget-v3|npm|cargo-sparse`,
      `--fetch-on-server`. *(Superseded: `vnr import` is removed (Kim, 2026-12-20), `versions:import` with step
      3.)*
- [x] Expected feeds per package (ADR 0017): storage, `GET/PUT …/feeds`, `vnr feeds list|add|remove|sync`, nuget.org
      as the default for `nuget` packages. *(Superseded.)*
- [x] Watcher on those sources (ADR 0017): a job table claimed with `FOR UPDATE SKIP LOCKED`, import on package
      creation before the first allocation, post-allocation checks with backoff, the daily sync and `…/feeds:sync`,
      `seen`/`gap`/`unknown`, versions pushed outside Versioneer, safe re-bump. *(Superseded, with the job table.)*
- [x] Self-host only: encrypted read-only credentials for private feeds (ADR 0018): AES-256-GCM with
      `Versioneer:Feeds:CredentialKey`, `/v1/feed-credentials`, `vnr feed-credentials`; `vnr import` reads a feed's
      credential from `VERSIONEER_FEED_TOKEN` or `VERSIONEER_FEED_USERNAME`/`PASSWORD`. *(Superseded.)*
- [ ] SPP: ~~the server seam, fallback rules and the multi-package check~~ (superseded); the CI pipeline of ADR 0022
      (`SppForceVersion`, `SppReleaseNotesFile`) and reading pending markers move to step 2 of the tag store.

### Phase 6: Container and self-host (≈1 week)
- [x] Multi-arch image, non-root, healthchecks, configuration through env/appsettings, migrations run on startup
      (opt-out). Secrets also as files (`/run/secrets`), proxies trusted by network (ADR 0015). CI smoke-tests the
      image on amd64 and arm64.
- [x] `docker-compose.yml`, self-host docs (reverse proxy/TLS, backups, upgrades, OIDC provider, protected-names
      override, running on several VMs with PgBouncer, §12.1): `Deployment/compose`, `Documentation/self-hosting.md`.
      CI starts the compose stack.
- [x] Deployment templates: Azure (Bicep, Container Apps + PostgreSQL Flexible) and Fly.io + Neon (`fly.toml`), in
      `Deployment/`; built and checked in CI.
- [x] A setup without a monthly bill for a trial (2026-12-20): `Deployment/azure/free.bicep`, one container app and an
      Azure SQL database of the free offer, which both sleep when idle ([guide](azure-free.md)). For it the server
      runs on SQL Server too (ADR 0026), and `vnr prepare` waits for a sleeping server. Not deployed yet. Making it
      showed that the server couldn't connect to any PostgreSQL that requires TLS (Npgsql's slim data source leaves TLS
      out), so no cloud template could have worked: fixed, with a test.
- [x] IIS on a Windows web host ([guide](iis.md), ADR 0027), for a trial at a cheap host. It runs at https://versioneer.net,
  released and deployed from GitHub (ADR 0028).
- [ ] Deploy each template once (needs an Azure subscription and a Fly.io account).
- [x] GHCR publish with SBOM, provenance, cosign: for a release tag or a manual run of the workflow.
- [x] Unraid templates and a demo guide (`Deployment/unraid`, `Documentation/unraid.md`); `vnr account create|list`;
      the server waits up to a minute for a database that is still starting.

### Leases, release base and patch steps (ADR 0021 to ADR 0023)
- [x] The commit of each version (ADR 0021), the package lease with `vnr prepare`, `vnr conclude` and the lease keeper
      (ADR 0022), patch steps and hotfixes (ADR 0023), the stage file (ADR 0019) and forced versions (ADR 0020).
      The lease stays; the base stored on the lease and the allocation under it are superseded by ADR 0024.

### The tag store (ADR 0024)
- [x] **Step 1: the `vnr` client** (built 2026-12-20). `ReleaseRules` and `ReleaseNumbering` in `Versioneer.Domain`
      (§5.3), the server's `NextVersionService` calling `ReleaseRules`. The git store in
      `Versioneer.Client/ReleaseStore/` (`GitReleaseStore` behind `IReleaseStore`, `GitRepositoryHistory` behind
      `IRepositoryHistory`): release tags and pending markers, the scoped fetch, `ls-remote` for prereleases,
      create-only reservation read back, atomic complete with the ordered fallback. `vnr prepare` and `vnr conclude`
      on the git store (`--analysis`, re-runs by run trailers, the fence), the new `vnr complete`, run identities
      from six CI systems, the built-in stage `none`, the `versioneer.yml` keys `patchStep`, `tagPattern`,
      `markerPrefix` and `remote`. `vnr next` and `vnr record` removed (decision 13), `vnr latest`, `vnr status` and
      `vnr import` removed (Kim, 2026-12-20). Tested on scratch git repositories with a local bare remote and as CI
      jobs against a real server (`VnrLeaseTests`, `VnrTests`, `VnrTrustTests`).
- [x] **Step 2: SPP and spt read pending markers** (built 2026-12-20 in Sundew.Packaging, branch `pending-markers`).
      They count every release tag and every `refs/versioneer/pending/<tag name>` as taken, merged or not, so a version
      they compute never takes a reserved one; for release notes only tags are releases. Only with
      `SppReleaseTagFormat`, and only for markers the clone has fetched (SPP's README, 3.8).
- [x] **SPP's tests run the test vectors** (built 2026-12-20, split off from step 2). `SppVectorGenerator` compiles again
      and gives the same 65 cases. SPP's tests run copies of both files: `test-vectors.json` twice, with the known
      versions on the feed and as release tags, and `bump-vectors.json` through `spt version`, without the calendar
      cases. Five requests are meant to differ and are pinned with what SPP does: four `OutOfOrder`, a rule SPP doesn't
      have, and a `patch` bump of a four-part version, which SPP treats like `none`.
- [x] **Step 3: server shrink** (built 2026-12-20, ADR 0025). The server keeps the lease, accounts, claims, trust
      policies, OIDC, the admin key and the audit log. Deleted: the stored versions and the allocation, record, import,
      version, line, package, feed, feed credential and deploy key endpoints, `PUT …/leases/{id}/base`, the feed worker,
      `Versioneer.Feeds`, `vnr feeds`, `vnr feed-credentials` and `vnr deploy-key` (`generate` is `vnr key generate`),
      and the patch step check of `vnr prepare`. The schema is one migration, `0001_initial`: Versioneer
      was never deployed, so there is nothing to upgrade. `Spec/bump-vectors.json` is format 3: only what
      `ReleaseNumbering` numbers.
- [x] **Step 4: `vnr tag` tools** (built 2026-12-20, ADR 0024 decision 14): `list`, `fetch`, `check`, `create` (a
      release tag for a version published outside the pipeline) and `prune` (pending markers no run will complete, by
      what a NuGet v3 feed has; a dry run without `--apply`). Tried on GitHub and nuget.org with a native `vnr`.
- [ ] **Step 5: switch the Sundew pipelines** to §14, the first real users (Phase 4's last item). Needs a running
      instance (Phase 6's templates deployed, or Phase 8) and `Versioneer.Tool` on a feed. Before that package is
      published, look at Linux: its `linux-x64` build needs the glibc of the machine that linked it (`ubuntu-latest`),
      and NuGet's RID graph prefers it over the `any` package on Alpine, where it can't start. Add `linux-musl-*`
      packages and link against an older glibc, or document what is supported.
      The first one is Sundew.Reactive (one package no other Sundew repository uses). A draft is on its local branch
      `versioneer-pipeline` (2026-12-20, not pushed): `main` stays a prerelease stage, `=> release` and the `release` tag
      release, `sva` gives the bump, and `vnr` is built from source until its package is published. Its steps ran locally
      on Linux with a local server, a bare remote and a faked publish; it has not run on GitHub.
- [ ] Later: other git hosts behind `IRepositoryHistory` and `IReleaseStore`; several units per repository (tags
      `<Unit>/v.X`, `SppReleaseUnit`); rulesets on tags and `refs/versioneer/*`
      on GitHub (the rest is tested there, ADR 0024 "Tested on GitHub").

### Phase 7: Accounts, domains and UI (≈2 weeks)
- [ ] Sign-in: GitHub, Microsoft, Google, GitLab.com (public instance), generic OIDC (self-host). CLI device flow.
      Explicit identity linking. Data Protection key ring in Postgres (§12.1).
- [ ] Organizations, roles, DNS TXT domain verification with regular re-checks (needs a job table of its own, §12.1),
      joining by verified email domain.
- [ ] Protected-name claims (§6.3), by verified domain or by GitHub org ownership (org pinned by ID, re-checked).
      Registry-evidence checks for existing NuGet names, with a manual review queue.
- [ ] Minimal UI: packages and their leases, claims, trust policies, domains, audit log. ~~The current
      line and the version history with `seen`/`gap`~~ (superseded: the history is the repository's tags).

### Phase 8: Public instance launch (≈1 week)
- [ ] Bicep: Azure Container Apps (at least 2 replicas across zones) + Azure PostgreSQL Flexible D2ds_v5 with the
      zone-redundant standby and the built-in PgBouncer (private networking, point-in-time-restore backups), Key Vault
      for secrets, custom domain, West Europe. Staging on Burstable B1ms without a standby.
- [ ] Decide on a 1-year reservation once the size is confirmed under real traffic.
- [ ] CD: image → staging → smoke tests → production. Dashboards and alerts. Status page.
- [ ] Terms, privacy and GDPR (export and deletion), name-dispute process.

### Later
- [ ] npm and cargo writers polished; `pyproject.toml`, `gradle.properties` and `pom.xml` writers. The `pypi`
      ecosystem. `cargo versioneer`, Python and Gradle plugins. ~~The `pypi-simple`, `maven` and `oci` feed
      sources~~ (superseded with the feeds).
- [ ] Vault/HSM signers for the admin key. Passkeys.
- [ ] Detection of lookalike names for protected names.
- [ ] ~~Webhooks: notify when a version is first seen in its feed~~ (superseded with the feeds).
- [ ] ~~Opt-in "dense" mode with leases~~ (superseded: stable builds take the lease, and a skipped publish frees its
      number).
- [ ] Calendar schemes: ISO-week patterns. ~~A time zone per package~~: the period comes from the runner's clock in
      UTC (§3.2).

## 16. Open questions

1. ~~**Server language**~~: decided, .NET 11 with Native AOT (§12, ADR 0006).
2. ~~**Public instance hosting**~~: decided, Azure (§12, ADR 0008). Fly.io + Neon stays a supported deployment target.
3. ~~**Protected-names list**~~: reviewed 2026-11-26. Cross-check against nuget.org's verified prefixes before launch.
4. ~~**Org verification through GitHub**~~: decided, GitHub org ownership is enough for entries that list the org
   (§6.3, ADR 0005).
5. ~~**Cross-ecosystem claims**~~: decided, claims are per ecosystem by default, with `*:Sundew*` as an opt-in (§6.2).
6. **ADR 0024's unconfirmed choices.** The choices made while specifying and building step 1 are Kim's to confirm;
   they are listed in ADR 0024 under "Choices not yet confirmed by Kim".
7. ~~**The scope of the server shrink (step 3)**~~: decided and built (ADR 0025). No package settings stay, feed
   credentials and `Versioneer.Feeds` go (Kim, 2026-12-20), and so do deploy keys, for which nothing was left.
8. **Stable builds without the server** (§11): fail, as now, or go on without the lease (the create-only push still
   refuses a taken version, but A may change between the analysis and the reservation).
9. **Hosts and the marker namespace** (ADR 0024 R6): GitHub accepts and shows `refs/versioneer/*`, so the default
   `markerPrefix` can stay for it. Open: hosts that hide or refuse the namespace, and GitHub rulesets.
10. **Prerelease labels from the runner's clock** (ADR 0024 R3): two runs of a line in the same second get the same
    label.
11. **ADR 0025's unconfirmed choices**, listed there under "Choices not yet confirmed by Kim".
