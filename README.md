# Versioneer

A version authority for package builds. CI asks Versioneer for the next version instead of reading it from a package
feed, so builds no longer wait for nuget.org to index the previous package, and the same service works for NuGet,
npm, Cargo and other ecosystems.

Status: Phases 0–4 and 6 done; Phase 5 mostly done (feed sources, expected feeds and the watcher that marks versions
`seen`, `gap` or `unknown`, and credentials for private feeds; SPP's integration remains): trusted publishing (CI jobs authenticate with their OIDC token, no secrets), and a
container image with compose and Azure and Fly.io templates ([self-hosting](Documentation/self-hosting.md)). See the
[implementation plan](Documentation/implementation-plan.md) and the
[architecture decision records](Documentation/adr/README.md).

## Layout

Everything that builds is in `Source/`, next to `Versioneer.slnx` and the shared build files. The server's
`Dockerfile` is at the root, and `Deployment/` has the `docker compose` setup, the Azure (Bicep) and Fly.io
templates ([self-hosting](Documentation/self-hosting.md)) and Unraid templates ([guide](Documentation/unraid.md)).

| Project | Contents |
|---|---|
| `Versioneer.Domain` | Versioning rules: schemes (`VersioningScheme`), SPP's modes and formats (`VersionCalculator`), lines and bumps (`LinePlanner`), ecosystems, claim patterns, and `NextVersionService` |
| `Versioneer.Feeds` | The feed sources (`nuget-v3`, `npm`, `cargo-sparse`) and the fetch guard the server reads registries through, shared by the server and `vnr` (ADR 0016) |
| `Versioneer.Infrastructure` | PostgreSQL: embedded SQL migrations, the allocation transaction (`PostgresVersionStore`), accounts, claims and deploy keys (`AccountStore`), package settings and imports (`PackageStore`), the audit log, and the protected-names loader |
| `Versioneer.Server` | ASP.NET Core server (`versioneer`), published with Native AOT: the v1 API (`Api/`), tokens and OIDC trusted publishing (`Auth/`) and `protected-names.yaml` |
| `Versioneer.Client` | What `vnr` does: `versioneer.yml`, stage matching, bump detection, the API client, deploy-key signing, CI OIDC tokens, trust policy files, manifest writers, import sources and the commands |
| `Versioneer.Cli` | `vnr`, the command-line client: argument parsing (Sundew.CommandLine) over `Versioneer.Client`. Published with Native AOT, and packed as a dotnet tool |
| `*.Development.Tests` | Unit tests, PostgreSQL tests, and server tests (two instances on one database; the API with real tokens; trusted publishing against a fake OIDC issuer; `vnr` end to end) |
| `Versioneer.Development.Testing` | Shared test support, and the test cases shared with Sundew.Packaging in `Spec/` ([README](Source/Versioneer.Development.Testing/Spec/README.md)) |
| `Versioneer.Development.SppVectorGenerator` | Generates `Spec/test-vectors.json` from SPP's code. Not in the solution, since it needs a Sundew.Packaging checkout. |
| `Versioneer.Development.AotSpike` | Phase 0 check of candidate libraries under Native AOT ([results](Source/Versioneer.Development.AotSpike/README.md)) |
| `Build/` | StyleCop settings, and `Test-AotSmoke.ps1`, which runs the published (Native AOT) server, or the container image with `-Image`, and `vnr` end to end on a scratch database |

## Build and test

Needs the .NET 11 SDK. Native AOT publishing on Windows also needs the Visual Studio C++ build tools.

```powershell
dotnet build Source/Versioneer.slnx
```

Run the tests from `Source/`: `dotnet` finds `global.json` by looking upwards from the current folder, and without it
`dotnet test` uses VSTest, which doesn't know `--solution`.

```powershell
cd Source; dotnet test --solution Versioneer.slnx
```

The tests use [TUnit](https://tunit.dev) on Microsoft.Testing.Platform (set in `Source/global.json`) with
AwesomeAssertions. TUnit runs tests in parallel; the database test projects run at most three tests at a time, with
small connection pools, so they stay below PostgreSQL's default limit of 100 connections.

The database tests need a PostgreSQL 16+ server where they may create and drop databases. Without one they are
skipped. Point them at a server with the `VERSIONEER_TEST_POSTGRES` environment variable, or put the connection
string in `.local/test-postgres.connstring` (git-ignored), e.g.
`Host=127.0.0.1;Port=5432;Username=postgres;Password=…;Database=postgres`.

Unit tests run on the JIT, so CI also publishes the server and `vnr` with Native AOT and runs them end to end. Locally
(needs `psql`, on the PATH or in `PGBIN`):

```powershell
dotnet publish Source/Versioneer.Server -r win-x64 -c Release -o artifacts/publish/server; dotnet publish Source/Versioneer.Cli -r win-x64 -c Release -o artifacts/publish/vnr; ./Source/Build/Test-AotSmoke.ps1
```

## Run the server

To run it in a container, with PostgreSQL, see [self-hosting](Documentation/self-hosting.md), or for a demo on an
Unraid server, [the Unraid guide](Documentation/unraid.md). To run the binary:

```powershell
dotnet publish Source/Versioneer.Server -r win-x64 -c Release -o artifacts/publish/server; dotnet publish Source/Versioneer.Cli -r win-x64 -c Release -o artifacts/publish/vnr
```

The server needs two ECDSA P-256 key pairs, which `vnr` creates (`<name>.pem` is the private key, `<name>.pub` the
public key):
- **The token-signing key** (`Versioneer:Auth:SigningKey`): every instance uses the same private key. The public half
  is published at `/.well-known/jwks.json`.
- **The bootstrap admin key** (`Versioneer:Admin:PublicKey`): only the public key goes to the server. Keep the
  private key to sign admin requests.

```powershell
artifacts/publish/vnr/vnr deploy-key generate --out signing; artifacts/publish/vnr/vnr deploy-key generate --out admin
```

```powershell
artifacts/publish/server/versioneer.exe --urls=http://127.0.0.1:5080 "--ConnectionStrings:Versioneer=Host=127.0.0.1;Database=versioneer;Username=…;Password=…" --Versioneer:Auth:SigningKey=signing.pem --Versioneer:Admin:PublicKey=admin.pub
```

The server applies its migrations at start-up (turn off with `--Versioneer:Database:MigrateOnStartup=false`). Set
`Versioneer:PublicUrl` when it runs behind a proxy or under another name; it is the tokens' issuer and the audience of
client assertions. The API is described at `/openapi/v1.json`.

Create an account with an admin token, then a deploy key for CI. `deploy-key add` prints the key ID (`dk_…`):

```powershell
$token = vnr token --server http://127.0.0.1:5080 --key-id admin --private-key admin.pem; Invoke-RestMethod http://127.0.0.1:5080/v1/accounts -Method Post -Headers @{ Authorization = "Bearer $token" } -ContentType application/json -Body '{"name":"sundews","kind":"organization"}'
```

```powershell
vnr deploy-key generate --out ci; vnr deploy-key add --account sundews --name ci --public-key ci.pub --expires 1y --server http://127.0.0.1:5080 --key-id admin --private-key admin.pem "nuget/Sundew*"
```

For development only, `--Versioneer:Api:AllowAnonymous=true` serves requests without a token with full access, and
in the Development environment the signing key may be left out (a key is generated at start-up).

## Use `vnr` in CI

Add a `versioneer.yml` to the repository (plan §10.1):

```yaml
server: https://versioneer.example.com
package: nuget/Sundew.Base
scheme: three-part
stages:
  production:  { match: "refs/heads/(main|release/.+|(?<Hotfix>hotfix/.+))" }
  development: { match: "refs/heads/feature/(?<Postfix>.+)", prerelease: "u{DateTime}-{Stage}-{Postfix}" }
bump:
  commitMessage: { major: "=>\\s*major", minor: "=>\\s*minor" }
write: [Source/Directory.Build.props]
```

Give the job `permissions: id-token: write` and a trust policy (below), or a deploy key as the secrets
`VERSIONEER_KEY_ID` and `VERSIONEER_PRIVATE_KEY` (the contents of `ci.pem`), and run `vnr next`. It finds the stage
from the CI system's ref, takes a bump from the commit message, writes the
version into the manifests, and prints it (or writes spt-style outputs with `-o`). A re-run of the same CI run gets the
same version back. The first request for a new package also needs a base, e.g. `vnr next --base 1.2`; after that the
server keeps the current line. Leave `base` out of `versioneer.yml` when you bump, or read it from a manifest that
`write` updates: a fixed base below the line counts as a maintenance build.

```yaml
permissions: { contents: read, id-token: write }
steps:
  - name: Version
    id: version
    run: vnr next -o ">|fullVersion={FullVersion}{NL}" --output-file $env:GITHUB_OUTPUT
  - run: dotnet build -p:GlobalVersion=${{ steps.version.outputs.fullVersion }}
```

This replaces `spt stage-build` in spt workflows: same stages and output formats, and `spt push` stays. A stage's
`match` fills in the prerelease prefix and postfix from its `Prefix` and `Postfix` groups, like spt, and its `Hotfix`
group marks the stage's hotfix branches (ADR 0023, below): when that group takes part in the match, even with an empty
capture, the build is on a hotfix branch.

When spt selects the stage before restore (`spt stage`, which picks the feeds restore needs but computes no
version), pass its stage file to `vnr next --stage-file` instead of matching the ref a second time (ADR 0019). The
stage is the one in `versioneer.yml` named like the file's `versionStage`, else its `stage`; that stage's prerelease
format, `stable`, metadata and metadata format apply, its `match` isn't used, and its `prefix` and `postfix` win over
the file's (sanitized like matched groups). Without such a stage, the file's stage is used as it is: stable if spt
builds a stable version, otherwise it needs `--prerelease-format`. A build spt promotes arrives as its production
stage (`prod`), so it is versioned like any production build. `--stage-file` can't be combined with `--stage` or `--ref`
(a blank value counts as not given); the other options (`--prerelease-format`, `--prerelease-prefix`, `--metadata`,
...) override as usual.

```yaml
steps:
  - uses: actions/checkout@v7
    with: { fetch-depth: 0 }
  - run: >
      spt stage --stage "${{ github.ref }}" --stage-file stage.json
      --production "refs/heads/main => ${{ env.source }}"
      --development "refs/heads/feature/(?<Postfix>.+) => ${{ env.dev-source }}"
  - run: dotnet restore
  - name: Version
    id: version
    run: vnr next --stage-file stage.json -o ">|fullVersion={FullVersion}{NL}" --output-file $env:GITHUB_OUTPUT
  - run: dotnet build --no-restore -p:SppForceVersion=${{ steps.version.outputs.fullVersion }}
```

A forced version, such as spt workflows pass in `SPP_FORCE_VERSION_IF_SET`, goes to `vnr next --force-version`: on a
stable stage it is recorded as `vnr record` does instead of allocated, and the run fails if the version is taken; a
prerelease stage ignores it, and a blank value is none, so the option can always be passed (ADR 0020).

Other commands: `prepare` and `conclude` (the release base under a lease, below), `record`, `latest`, `status`, `import` (from NuGet, npm or Cargo
feeds, git tags or a version list, e.g. `vnr import -p nuget/Sundew.Base --from nuget-v3`), `feeds` (the feeds a
package's versions are expected on), `trust`, `feed-credentials` (private feeds, self-hosted), `deploy-key`, `account`
and `token`; `vnr <command> -?` shows the options.

### The commit of each version and the release base

Versioneer records the commit every stable version is built from (ADR 0021). `vnr next`, `vnr record`, `vnr prepare`
and `vnr conclude` send `--commit` (a full commit name or a revision), else git's `HEAD` (the commit that is built),
else, outside a repository, the CI's commit (`GITHUB_SHA`, `CI_COMMIT_SHA`, `BUILD_SOURCEVERSION`, `BUILDKITE_COMMIT`,
`CIRCLE_SHA1`, `GIT_COMMIT`); `vnr` warns when the CI's commit isn't `HEAD`, and `vnr record` logs the commit it
sends. When the CI job's OIDC token has a commit (`sha`), the one sent must be the same, or the server answers `400
CommitMismatch`. `vnr import --from git` stores the commit each tag points to (`--tag-format v.{Version}` for SPP's
tags; the default is `v{Version}`), and a JSON version list may give a `commit` per version.

A stable build bumps from its release base A, the highest stable version on its own history, and the version
analysis compares HEAD with A. So that A can't change between the analysis and the allocation, a stable build holds
the package's **lease** from finding A to allocating (ADR 0022): one build at a time, first come, first served.

- `vnr prepare --stage-file stage.json` (after restore, before the analysis). On a prerelease stage it writes the
  lease `none` and takes none. It looks for a hotfix on a hotfix branch or with `--hotfix auto|true` (not with
  `--hotfix false`): it then reads the step and, above 1, finds A and looks for a hotfix of it without a lease
  (below); otherwise it writes empty bases without asking the server, so `{Hotfix}` and the bases say what
  `vnr conclude` will preview. On a stable stage it needs the full history
  (`actions/checkout` with `fetch-depth: 0`; a shallow clone fails before the lease is taken), takes the lease and
  waits in line, logging its place. Once it holds the lease, A is the highest stable version whose recorded commit is
  on HEAD's history, else the highest tag matching `--tag-pattern` (a git glob, default `v.*`; the version follows the
  text before the first wildcard) on it, else none (no release yet). It stores A on the lease, starts the lease keeper
  and writes `{Lease}`, `{BaseVersion}`, `{BaseCommit}`, `{BaseSource}` (`versioneer` or `tag`), `{Hotfix}` (`true`
  when the build is a hotfix of A, below; `--hotfix auto|true|false` overrides the stage, blank follows it), `{Stage}`, `{IsStable}`, `{Package}`, `{PackageId}`, `{Ecosystem}`, `{DQ}`
  and `{NL}` with `-o`; without formats it prints the lease. `--lease-time` (default `15m`, the server caps it at an hour) is how long the build may hold the lease. Ctrl-C
  or SIGTERM while waiting releases the place in line, and any failure after the lease was taken releases the lease.
- The **lease keeper** (`vnr lease keep`, started by `vnr prepare` in the background, holding none of the step's
  handles, logging to `$RUNNER_TEMP/vnr-lease-<id>.log`) renews the lease every 15 s, so a crashed job's lease lapses 2
  minutes after its last renewal. It stops when the lease ends or its hold time passes. The server exchanges an OIDC
  token only once: with a fixed token in `VERSIONEER_ID_TOKEN` (GitLab's `id_tokens`, Azure DevOps, a generic issuer)
  the keeper renews with `vnr prepare`'s access token (15 minutes), and `vnr conclude` needs a token of its own, e.g.
  a second `id_tokens` entry on GitLab passed as `VERSIONEER_ID_TOKEN` to the conclude command. GitHub, Buildkite and
  CircleCI hand out a new token per request, so nothing is needed there.
- `vnr conclude --stage-file stage.json --lease <lease> --bump <bump> --job-status <status>` (after the analysis, also
  when an earlier step failed). It reads the job status first: when the job didn't succeed it only releases the lease
  and exits with 0. Otherwise it allocates with the lease, the bump applied to A: `none` and (on `three-part`) `patch`
  give the next number in A's line, `minor` and `major` A's next minor or major; a calendar scheme ignores the bump,
  its line follows the date. On a stable stage `--force-version`
  records the forced version with the lease. A build whose target line already has a stable version above A (an older
  commit built after a newer release) fails with `409 OutOfOrder`; a maintenance line (18.0.5 from 18.0.4 while main
  is at 19.x) is fine. A package with releases of which none is on the history fails the same way: import the tags
  with their commits. The lease `none` on a prerelease stage versions as `vnr next --stage-file` does, a hotfix
  preview included (below); an empty lease is an error (`vnr prepare` didn't run). Its outputs are those of
  `vnr next`, `{Hotfix}` included.
- `vnr next` on a stable stage with a CI job's OIDC token takes a lease itself, without a release base. `vnr record`,
  `vnr next --force-version` and stable `vnr next` with a deploy key or API key take no lease: while another run holds
  it, the server answers `409 LeaseHeld` with `Retry-After`, and `vnr` waits and retries for up to 15 minutes.
  Prereleases never wait.

```yaml
permissions: { contents: write, id-token: write }
steps:
  - uses: actions/checkout@v7
    with: { fetch-depth: 0 }
  - name: Stage
    id: stage
    run: >
      spt stage --stage "${{ github.ref }}" --stage-file stage.json
      --production "refs/(heads/(main|release/.+)|heads/(?<Hotfix>hotfix/.+)) => ..." --development "..."
      -o ">|stage={Stage}{NL}" ">|isStable={IsStable}{NL}" --output-file $env:GITHUB_OUTPUT
  - run: dotnet restore
  - name: Prepare
    id: prepare
    if: steps.stage.outputs.stage != 'none'
    run: >
      vnr prepare --stage-file stage.json
      -o ">|lease={Lease}{NL}" ">|baseVersion={BaseVersion}{NL}" ">|baseCommit={BaseCommit}{NL}"
      ">|hotfix={Hotfix}{NL}" --output-file $env:GITHUB_OUTPUT
  - name: Version analysis
    id: analysis
    if: steps.prepare.outputs.baseCommit != ''
    run: >
      "bump=$(sva --projects Source/Shop.slnx --result prediction.json
      --since commit:${{ steps.prepare.outputs.baseCommit }} --base-version ${{ steps.prepare.outputs.baseVersion }}
      --max-bump "${{ steps.prepare.outputs.hotfix == 'true' && steps.stage.outputs.isStable == 'true' && 'patch' || '' }}"
      --base sources)" >> $env:GITHUB_OUTPUT
  - name: Version
    id: version
    if: always() && steps.stage.outputs.stage != 'none'
    run: >
      vnr conclude --stage-file stage.json --lease "${{ steps.prepare.outputs.lease }}"
      --bump "${{ steps.analysis.outputs.bump }}" --job-status "${{ job.status }}"
      --force-version '"${{ secrets.SPP_FORCE_VERSION_IF_SET }}"'
      -o ">|version={Version}{NL}" ">|fullVersion={FullVersion}{NL}" --output-file $env:GITHUB_OUTPUT
  - run: spt version ...
  - run: spt release-notes ... --version ${{ steps.version.outputs.version }} --output release-notes.md
  - run: >
      dotnet build --no-restore -p:SppForceVersion=${{ steps.version.outputs.fullVersion }}
      -p:SppReleaseNotesFile=release-notes.md
  - run: dotnet test --no-build
  - run: spt push ...
  - if: steps.stage.outputs.isStable == 'true'
    run: gh release create "v.${{ steps.version.outputs.version }}" --target ${{ github.sha }} --notes-file release-notes.md
```

The server side (ADR 0022): `POST /v1/packages/{eco}/{name}/leases` takes a lease (`{ stage, commit, runId,
runAttempt, holdSeconds }`; only a CI job's OIDC identity may, otherwise `403 LeaseRequiresWorkload`) and answers `{
id, state, position, fence, expiresAt, holdUntil, endReason, baseSet, baseVersion, baseCommit, allocationId, hotfix,
patchStep }`; `GET
…/leases/{id}` polls (and keeps the entry in line), `PUT …/leases/{id}/base` stores the release base `{ baseVersion,
baseCommit, hotfix }`, `POST …/leases/{id}/renew` renews it and `DELETE …/leases/{id}` releases it. A lease is `waiting`,
`held` or `ended` (`released`, `allocated`, `expired`, `abandoned` past its hold time, or `dropped` from the line when
its waiter stopped polling). `versions:next` and `versions:record` take `lease`; `versions:next` for a prerelease
without a lease takes `hotfixBase` and `hotfixBaseCommit` (ADR 0023, below). The problems: `404 LeaseNotFound`,
`403 LeaseOwnedByAnotherRun`, `409 LeaseNotHeld` (the base is set once held), `409 LeaseBaseConflict`, `410
LeaseEnded`, `409 LeaseLost` (the lease isn't the held one any more), `409 LeaseHeld` with `Retry-After`, `409
OutOfOrder`, `400 CommitMismatch`, and for hotfixes `409 HotfixNotAllowed`, `409 HotfixRoomTaken` and `409
HotfixRoomFull` (ADR 0023). The server settings `Versioneer:Leases:ExpirySeconds` (default 120) and
`Versioneer:Leases:MaxHoldSeconds` (default 3600) set how long a lease lives without renewals and the longest hold.
`GET /v1/packages/{eco}/{name}/versions?stable=true&withCommit=true` lists the releases newest version first with
`commit`, `seen` and `allocationId`, plus `hasExpectedFeeds`.

### Patch steps and hotfixes

A `three-part` package can count its ordinary patches in steps of 10 or 100, which leaves room for hotfixes of older
releases (ADR 0023): main releases 1.3.0, 1.3.10, 1.3.20, and 1.3.11 to 1.3.19 are the room for hotfixes of 1.3.10.
The step is a package setting (`PATCH /v1/packages/{eco}/{name}` with `{ "patchStep": 10 }`; 1, the default, counts as
before; four-part and calendar schemes refuse a step above 1). The next ordinary patch is the boundary after the
latest stable version in the line, `(patch / step + 1) * step`: after a hotfix 1.3.11 comes 1.3.20. A new line starts
at `.0`, and `--force-version` and `vnr record` take any number.

**Hotfix branches are set per stage.** The `Hotfix` group of a stage's pattern marks its hotfix branches, e.g. spt's
`--production "refs/(heads/(main|release/.+)|heads/(?<Hotfix>hotfix/.+)) => ..."` or a `match` in `versioneer.yml`;
`spt stage` writes `hotfixBranch` into the stage file (`false` when absent), and `vnr` reads it there, or, matching
the ref itself (`vnr next` without a stage file), from the group. A hotfix is looked for on a hotfix branch only;
without a `Hotfix` group no build is a hotfix unless it is forced. That keeps main from being taken for a hotfix: a
release tagged on a branch that is later squash-merged or rebased isn't on main's history, so main would look like a
hotfix and release 1.3.1, 1.3.2, ... instead of 1.3.20. `--hotfix` of `vnr prepare`, `vnr next` and `vnr conclude`
overrides the stage: `auto` looks also off a hotfix branch, `true` makes a hotfix without looking, `false` none; blank
(the default) follows the stage. `vnr` logs why: "On a hotfix branch (stage production matched Hotfix)", "Not a
hotfix branch (...), so not a hotfix" or "--hotfix auto: looking ... although not on a hotfix branch".

A build is a **hotfix** of its release base A when a release at or above the boundary after A exists in A's line and
HEAD isn't on its history: the build branched off A after main had moved on. On a hotfix branch `vnr prepare` finds
that out once it holds the lease (only when the package's step is above 1), stores it with the base and writes
`{Hotfix}` = `true`.
`vnr conclude` then allocates A's patch + 1 (1.3.11 for a hotfix of 1.3.10), whatever the bump is, as long as it isn't
minor or major. It fails with `409 HotfixRoomTaken` when A's room already holds a stable version (a second hotfix
branch off the same release: build from a commit that contains the first hotfix, or release an ordinary patch or a
minor from main), and with `409 HotfixRoomFull` when A's next patch is the next ordinary one. A build of an older
commit that is on the history of a newer release is a stale run, not a hotfix, and stays `409 OutOfOrder`; so is a
build when git can't tell (a release's commit is missing from the clone). When a branch released at or above the
boundary after A and main didn't merge it (a squash merge), main's next ordinary patch of A is `409 OutOfOrder`:
merge that history, or bump main to a new line. `--hotfix true` makes a hotfix without the detection. An ordinary
build from A ignores A's hotfixes on other branches, and a hotfix merged back into main is main's base. In the
workflow above, a stable hotfix run may skip the version analysis or run it with `sva --max-bump patch`, which fails
the build when the change needs more than a patch; a prerelease runs it without the cap, since a minor or major bump
there previews the new line instead of failing.

**Prereleases preview hotfixes**, as SPP does: a prerelease takes no lease, so on a hotfix branch (or with
`--hotfix auto|true`) `vnr next` and `vnr conclude` read the package's step (`GET /v1/packages/{eco}/{name}`), and
when it is above 1 find A on HEAD's history and look for a hotfix as `vnr prepare` does. A hotfix branch off 1.3.10,
while main has released 1.3.20, then builds 1.3.11-u20261219-... instead of main's next ordinary 1.3.30-...: `vnr`
sends `hotfixBase` (and `hotfixBaseCommit`) with the prerelease, and the server checks it like a stable hotfix,
without the lease (`409 HotfixNotAllowed` for step 1 or another scheme, `409 HotfixRoomFull`, `409 HotfixRoomTaken`;
prereleases in the room don't count). A base the server doesn't know as a stable version, one that only a release tag
shows, isn't refused: the prerelease previews an ordinary build, and `vnr` warns that importing the tags with their
commits (`vnr import --from git`) lets it preview hotfixes. A minor or major bump, or a base
in a newer line, isn't refused on a prerelease: it previews the new line as an ordinary build. A stable request can't
carry `hotfixBase` (`400 InvalidRequest`): a stable hotfix takes the lease's base. A prerelease asks the server
nothing more than before only when it doesn't look for a hotfix (off a hotfix branch without `--hotfix auto|true`, or
with `--hotfix false`); when it looks, it reads the step (one request, all with step 1) and, above 1, the releases. `--tag-pattern` of `vnr next` and `vnr conclude` is the
tag fallback for A, as in `vnr prepare`.

## Trusted publishing

The server exchanges a CI job's OIDC token for an access token when a trust policy matches the job
([ADR 0014](Documentation/adr/0014-trusted-publishing-as-built.md)). Configure the issuers it trusts:

```powershell
versioneer --Versioneer:PublicUrl=https://versioneer.example.com --Versioneer:Oidc:Issuers:0:Name=github --Versioneer:Oidc:Issuers:0:Issuer=https://token.actions.githubusercontent.com --Versioneer:Oidc:Issuers:0:Kind=github …
```

`Kind` is `github`, `gitlab`, `entra` or `generic` (with `ClaimMap:repository=<claim>` and the like, e.g. for
Jenkins, Buildkite or CircleCI). Tokens must be issued for the server's public URL; `/v1/oidc/issuers` shows the
audience. Then apply a policy file with the admin key:

```yaml
account: sundews
package: nuget/Sundew*
policies:
  - name: release
    issuer: github
    match:
      repository: sundews/Sundew.Packaging     # or sundews/*
      workflow: .github/workflows/dotnet.yml   # optional, like ref and environment; one value or a list
      ref: ["refs/heads/release/*", "refs/tags/release"]
    allow: [stable, prerelease, bump]
  - name: branches
    issuer: github
    match: { repository: "sundews/*", ref: "refs/heads/*" }
    allow: [prerelease]
```

```powershell
vnr trust apply -f trust.yml --server http://127.0.0.1:5080 --key-id admin --private-key admin.pem
```

`apply` replaces the package's policies with the file's, claims the package, and pins the GitHub owner's and
repository's IDs (looked up on GitHub's API, with `GITHUB_TOKEN` for private repositories), so a recreated repository
isn't trusted. `vnr trust list` shows the policies and pins. `vnr` finds the job's token in GitHub Actions
(`id-token: write`), Buildkite and CircleCI, or in `VERSIONEER_ID_TOKEN` (GitLab's `id_tokens`, Azure DevOps through
`az account get-access-token`).
