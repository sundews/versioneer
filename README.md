# Versioneer

A version authority for package builds. `vnr` numbers a build from the repository's release tags and pending markers
instead of reading the last version from a package feed, so builds no longer wait for nuget.org to index the previous
package, and the same works for NuGet, npm, Cargo and other ecosystems. The server lets one stable build at a time
number a package (the **lease**) and decides which CI jobs may, with accounts, name claims, trust policies and an audit
log.

Status: Phases 0–4 and 6 are done, and so are steps 1 to 4 of the tag store: `vnr` numbers from git (ADR 0024), the
server keeps only the lease (ADR 0025), and SPP and spt read the pending markers. Phase 5's feeds were built and are
removed again. Step 5 is under way: the first repositories switch their pipelines. CI jobs authenticate with their OIDC token, no secrets (trusted publishing), and there is
a container image with compose and Azure and Fly.io templates ([self-hosting](Documentation/self-hosting.md)). See the
[implementation plan](Documentation/implementation-plan.md) and the
[architecture decision records](Documentation/adr/README.md).

## Layout

Everything that builds is in `Source/`, next to `Versioneer.slnx` and the shared build files. The server's
`Dockerfile` is at the root, and `Deployment/` has the `docker compose` setup, the Azure (Bicep) and Fly.io
templates ([self-hosting](Documentation/self-hosting.md)) and Unraid templates ([guide](Documentation/unraid.md)).

| Project | Contents |
|---|---|
| `Versioneer.Domain` | Versioning rules: schemes (`VersioningScheme`), the release numbering `vnr` uses (`ReleaseNumbering`), SPP's modes and formats (`VersionCalculator`); and ecosystems, claim patterns, trust policy matching and the package lease (`LeaseService`) |
| `Versioneer.Infrastructure` | PostgreSQL and SQL Server/Azure SQL (`VersioneerDatabase`, ADR 0026): embedded SQL migrations, the leases (`DatabaseLeaseStore`), accounts, claims and trust policies (`AccountStore`), the audit log, and the protected-names loader |
| `Versioneer.Server` | ASP.NET Core server (`versioneer`), published with Native AOT: the v1 API (`Api/`), tokens and OIDC trusted publishing (`Auth/`) and `protected-names.yaml` |
| `Versioneer.Client` | What `vnr` does: `versioneer.yml`, stage matching, bump detection, the API client, CI OIDC tokens, the admin key (`Auth/`), trust policy files, manifest writers, the release store in git (`ReleaseStore/`) and the commands |
| `Versioneer.Cli` | `vnr`, the command-line client: argument parsing (Sundew.CommandLine) over `Versioneer.Client`. Published with Native AOT, and packed as a dotnet tool |
| `*.Development.Tests` | Unit tests, database tests, and server tests (two instances on one database; the API with real tokens; trusted publishing against a fake OIDC issuer; `vnr` end to end) |
| `Versioneer.Development.Testing` | Shared test support, and the test cases shared with Sundew.Packaging in `Spec/` ([README](Source/Versioneer.Development.Testing/Spec/README.md)) |
| `Versioneer.Development.SppVectorGenerator` | Generates `Spec/test-vectors.json` from SPP's code. Not in the solution, since it needs a Sundew.Packaging checkout. |
| `Versioneer.Development.AotSpike` | Phase 0 check of candidate libraries under Native AOT ([results](Source/Versioneer.Development.AotSpike/README.md)) |
| `Build/` | StyleCop settings, the scripts CI packs, checks and publishes with, and `Test-AotSmoke.ps1`, which runs the published (Native AOT) server, or the container image with `-Image`, and `vnr` end to end on a scratch database |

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

The database tests need a PostgreSQL 16+ server and a SQL Server 2019+ where they may create and drop databases. Without
one, its tests are skipped. Point them at a server with the environment variable `VERSIONEER_TEST_POSTGRES` or
`VERSIONEER_TEST_SQLSERVER`, or put the connection string in `.local/test-postgres.connstring` or
`.local/test-sqlserver.connstring` (git-ignored), e.g.
`Host=127.0.0.1;Port=5432;Username=postgres;Password=…;Database=postgres` and, for the LocalDB of Visual Studio,
`Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Initial Catalog=master`. The store tests run on
both; the server's tests run on PostgreSQL, or on SQL Server with `VERSIONEER_TEST_PROVIDER=sqlserver`.

Unit tests run on the JIT, so CI also publishes the server and `vnr` with Native AOT and runs them end to end. Locally
(needs `psql`, on the PATH or in `PGBIN`):

```powershell
dotnet publish Source/Versioneer.Server -r win-x64 -c Release -o artifacts/publish/server; dotnet publish Source/Versioneer.Cli -r win-x64 -c Release -o artifacts/publish/vnr; ./Source/Build/Test-AotSmoke.ps1
```

## Release and deploy

The last commit message on `main` decides, or a pushed tag of the same name (without the spaces):

| Message | Tag | |
|---|---|---|
| `=> release` | `release` | Releases a stable version, the next patch, without deploying it |
| `=> release minor` | | The same with that bump: `patch`, `minor` or `major` |
| `=> publish` | `publish` | Deploys a prerelease to https://versioneer.net |
| `=> release + publish` | `release+publish` | Releases a stable version and deploys it |
| none of these | | Builds a prerelease |

`+` separates the actions, e.g. `=> release minor + publish`. See
[ADR 0028](Documentation/adr/0028-releasing-and-deploying.md).

## Run the server

To run it in a container, with PostgreSQL, see [self-hosting](Documentation/self-hosting.md), for a Windows web host [IIS](Documentation/iis.md), or for a demo on an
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
artifacts/publish/vnr/vnr key generate --out signing; artifacts/publish/vnr/vnr key generate --out admin
```

```powershell
artifacts/publish/server/versioneer.exe --urls=http://127.0.0.1:5080 "--ConnectionStrings:Versioneer=Host=127.0.0.1;Database=versioneer;Username=…;Password=…" --Versioneer:Auth:SigningKey=signing.pem --Versioneer:Admin:PublicKey=admin.pub
```

The server applies its migrations at start-up (turn off with `--Versioneer:Database:MigrateOnStartup=false`). Set
`Versioneer:PublicUrl` when it runs behind a proxy or under another name; it is the tokens' issuer and the audience of
client assertions. The API is described at `/openapi/v1.json`.

Create an account with the admin key:

```powershell
vnr account create sundews --server http://127.0.0.1:5080 --key-id admin --private-key admin.pem
```

Then apply a trust policy (below, [Trusted publishing](#trusted-publishing)): it claims the package names for the
account and says which CI jobs may take their leases. For calling the API directly, `vnr token` prints a 15-minute
access token, with the same options.

For development only, `--Versioneer:Api:AllowAnonymous=true` gives requests without a token the admin's access. That
doesn't include a lease, which only a CI job's OIDC identity takes. In the Development environment the signing key may
be left out (a key is generated at start-up).

## Use `vnr` in CI

Install `vnr` from nuget.org, with the .NET SDK 10 or later (11 on platforms without a native package, such as Windows on
Arm64). While the major version is 0, a minor version may change the command line, so stay on a line:

```powershell
dotnet tool update Versioneer.Tool -g --version 0.1.*
```

Then add a `versioneer.yml` to the repository (plan §10.1):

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

A build gets its version from `vnr prepare` and `vnr conclude`, which number it from the repository's release tags and
pending markers (ADR 0024; the workflow is below). A stable build needs `permissions: id-token: write` and a trust
policy (below): `vnr prepare` takes the package's lease, which only a CI job's workload identity may. A prerelease
needs neither the server nor a key: `vnr conclude --lease none` numbers it locally. Both commands find the stage from
the CI system's ref; `vnr conclude` takes a bump from the commit message, writes the version into the manifests, and
prints it (or writes spt-style outputs with `-o`). A re-run of the same CI run gets the same version back. The first
version of a package needs a base, e.g. `--base 1.2`, or `base` in `versioneer.yml`; after that the release tags keep
the line. Leave `base` out of `versioneer.yml` when you bump, or read it from a manifest that `write` updates.
Releases from before Versioneer come along as release tags: tags that match `tagPattern` (SPP's `v.X.Y.Z` tags already
do; otherwise tag the released commits) are read like the ones `vnr complete` creates, so there is nothing to import.

```yaml
permissions: { contents: write, id-token: write }
defaults: { run: { shell: pwsh } }   # in bash, write $GITHUB_OUTPUT instead of $env:GITHUB_OUTPUT
steps:
  - uses: actions/checkout@v7
    with: { ref: '${{ github.sha }}', fetch-depth: 0 } # by commit: a tag that started the build may be gone in a re-run
  - run: dotnet tool update Versioneer.Tool -g --version 0.1.*
  - name: Prepare
    id: prepare
    run: vnr prepare -o ">|lease={Lease}{NL}" --output-file $env:GITHUB_OUTPUT
  - name: Version
    id: version
    run: >
      vnr conclude --lease "${{ steps.prepare.outputs.lease }}"
      -o ">|version={Version}{NL}" ">|fullVersion={FullVersion}{NL}" --output-file $env:GITHUB_OUTPUT
  - run: dotnet build -p:GlobalVersion=${{ steps.version.outputs.fullVersion }}
  - if: always()
    run: vnr complete --version "${{ steps.version.outputs.version }}" --publish-outcome "${{ job.status }}"
```

**On a Windows runner, put a format in extra quotes:** `-o '">|version={Version}{NL}"'`. The native tool starts through
`vnr.cmd` there, and Windows reads an unquoted `>|` as a redirect (`| was unexpected at this time.`). The examples here
are for Linux and macOS runners, where the extra quotes must be left out.

**The stage.** This replaces `spt stage-build` in spt workflows: same stages and output formats, and `spt push` stays.
Without a stage file, `vnr prepare` and `vnr conclude` match the git ref against the stages in `versioneer.yml`: the
CI system's ref, else git's current branch, or the ref given with `-r`/`--ref`. A stage's `match` fills in the
prerelease prefix and postfix from its `Prefix` and `Postfix` groups, like spt, and its `Hotfix` group marks the
stage's hotfix branches (ADR 0023, below): when that group takes part in the match, even with an empty capture, the
build is on a hotfix branch. A stage without `match` takes any ref, as a fallback. `-s`/`--stage` names the stage
instead: a stage in `versioneer.yml` (its groups are filled in when the ref matches its `match`), the built-in stage
`none` (below), or otherwise a stable stage of its own. Pass the same stage options to both commands.

When spt selects the stage before restore (`spt stage`, which picks the feeds restore needs but computes no
version), pass its stage file to `--stage-file` of both commands instead of matching the ref a second time (ADR 0019).
The stage is the one in `versioneer.yml` named like the file's `versionStage`, else its `stage`; that stage's
prerelease format, `stable`, metadata and metadata format apply, its `match` isn't used, and its `prefix` and `postfix`
win over the file's (sanitized like matched groups). Without such a stage, the file's stage is used as it is: stable
if spt builds a stable version, otherwise `vnr conclude` needs `--prerelease-format`. A build spt promotes arrives as
its production stage (`prod`), so it is versioned like any production build. There is one way to give the stage:
`--stage-file`, or `--ref` and `--stage`; `--stage-file` can't be combined with either (a blank value counts as not
given).

`vnr conclude` alone takes the prerelease options, which override the stage's: `--prerelease-format` (a stable stage
with it builds a prerelease), `-pp`/`--prerelease-prefix`, `-ps`/`--prerelease-postfix`, `--metadata` and
`--metadata-format`.

A forced version, such as spt workflows pass in `SPP_FORCE_VERSION_IF_SET`, goes to `--force-version` of
`vnr prepare` and `vnr conclude`: on a stable stage `vnr conclude` reserves it under the lease instead of numbering,
and the run fails if the version is taken. It then reads no bump, analysis or base (it logs the options it ignores),
and `{Bump}` is `none`. A prerelease stage ignores it, and a blank value is none, so the option can
always be passed (ADR 0020).

Other commands: `complete` and `tag` (below), `trust`, `account`, `key generate` (key pairs for the server and its admin) and
`token`; `vnr <command> -?` shows the options. `vnr` exits with 0, or 1 on an error.

The versions are the release tags and pending markers in git; `vnr tag list` (below) shows them.

### The commit of each version and the release base

A release tag and a pending marker point to the commit their version is built from. `vnr prepare` and `vnr conclude` use
`--commit` (a full commit name or a revision), else git's `HEAD` (the commit that is built), else, outside a
repository, the CI's commit (`GITHUB_SHA`, `CI_COMMIT_SHA`, `BUILD_SOURCEVERSION`, `BUILDKITE_COMMIT`, `CIRCLE_SHA1`,
`GIT_COMMIT`); `vnr` warns when the CI's commit isn't `HEAD`. `vnr prepare` sends it with the lease: when the CI job's
OIDC token has a commit (`sha`), the two must be the same, or the server answers `400 CommitMismatch`.

A stable build bumps from its release base A, the highest release on its own history, and the version analysis
compares HEAD with A. So that A can't change between the analysis and the reservation, a stable build holds the
package's **lease** from finding A to reserving its version (ADR 0022): one build at a time, first come, first served.

### Release tags and pending markers: `vnr prepare`, `vnr conclude` and `vnr complete`

The pipeline keeps its versions in git (ADR 0024): a released version is its **release tag** (`v.1.3.20`, an
annotated tag), and a version a run has reserved but not yet published is its **pending marker**, an annotated tag
object at `refs/versioneer/pending/v.1.3.20` (outside `refs/tags/`, so nobody mistakes it for a release). The server
only keeps the lease. A marker carries trailers that the release tag later copies:

```text
vnr pending release 1.3.20

Versioneer-Run: github.com/acme/Shop/123456789
Versioneer-Run-Attempt: 1
Versioneer-Base: 1.3.10 4f2c9e1...
Versioneer-Stage: production
Versioneer-Bump: none
```

`vnr` numbers with the settings in `versioneer.yml`; the server has none: `scheme` (default `three-part`),
`patchStep` (1, 10 or 100; above 1 only on `three-part`; below), `tagPattern` (default `v.*`: a literal prefix and one
trailing `*`, the version follows the prefix; `Unit/v.*` for a unit of a repository with several versions),
`markerPrefix` (default `refs/versioneer/pending/`) and `remote` (default `origin`). `--tag-pattern` and `--remote`
override them, the same way in all three commands. A release tag and a marker of the same version count as released,
and every release tag and marker counts as taken, merged into HEAD or not. The commands need git 2.31 or later and
the right to push `refs/tags/` and the marker prefix; a host that hides the marker prefix from fetches
(`uploadpack.hideRefs`) can't protect versions and fails `vnr conclude`.

- `vnr prepare --stage-file stage.json` (after restore, before the analysis; or `--ref`/`--stage`, above). On a **stable** stage it needs the full
  history (`actions/checkout` with `fetch-depth: 0`; a shallow clone fails before the lease is taken), takes the lease
  and waits in line, logging its place. Once it holds the lease it fetches the release tags and markers
  (`git fetch --prune --no-tags <remote>` with the two refspecs only; other tags and refs are left alone), and A is
  the highest of them on HEAD's history. A re-run of a run that reserved a version already (its `Versioneer-Run`
  trailer, whatever the attempt) gets it as `{ReusedVersion}`. A commit that is released already, or reserved by
  another run, is refused unless `--force-version` is given (pass a forced version to both `vnr prepare` and
  `vnr conclude`). `--hotfix true` fails here, before the build, with a patch step of 1 or without a release base. It
  starts the lease keeper and writes `{Lease}`, `{BaseVersion}`, `{BaseCommit}`, `{BaseSource}` (`tag` or `marker`),
  `{BaseSince}` (`commit:<sha>`, for `sva --since`), `{ReusedVersion}`, `{Hotfix}` (`true` when the build is a hotfix of
  A, below), `{Stage}`, `{IsStable}`, `{Package}`, `{PackageId}`, `{Ecosystem}`, `{DQ}` and `{NL}` with `-o`; without formats it
  prints the lease. `--lease-time` (default `15m`, the server caps it at an hour) is how long the build may hold the
  lease. Ctrl-C or SIGTERM while waiting releases the
  place in line, and any failure after the lease was taken releases the lease. GitHub Actions signals only the step's
  shell when a run is cancelled, so in a bash step write `exec vnr prepare`: `vnr` then takes the shell's place
  and gets the signal. Without `exec` a cancelled run keeps its place in line until it lapses, 2 minutes later.
  On a **prerelease** stage it takes no lease (`none`) and fetches nothing: the base fields come from one `git ls-remote` merged with the local refs, or the
  local refs only with `--offline` or when `ls-remote` fails (with a warning). In a shallow clone a prerelease's A is
  the highest release on any history, with a log line; a prerelease on a hotfix branch still needs the full history.
- The **lease keeper** (`vnr lease keep`, started by `vnr prepare` in the background, holding none of the step's
  handles, logging to `$RUNNER_TEMP/vnr-lease-<id>.log`) renews the lease every 15 s, so a crashed job's lease lapses 2
  minutes after its last renewal. It stops when the lease ends or its hold time passes. The server exchanges an OIDC
  token only once: with a fixed token in `VERSIONEER_ID_TOKEN` (GitLab's `id_tokens`, Azure DevOps, a generic issuer)
  the keeper renews with `vnr prepare`'s access token (15 minutes), and `vnr conclude` needs a token of its own, e.g.
  a second `id_tokens` entry on GitLab passed as `VERSIONEER_ID_TOKEN` to the conclude command. GitHub, Buildkite and
  CircleCI hand out a new token per request, so nothing is needed there. `vnr complete` needs no token, only git.
- `vnr conclude --stage-file stage.json --lease <lease> --analysis prediction.json --job-status <status>` (after the
  analysis, also when an earlier step failed). It reads the job status first: when the job didn't succeed it only
  releases the lease and exits with 0. Otherwise it numbers the version locally, the bump applied to A. The bump comes
  from `--analysis`, sva's result file (its `bump`; a missing file is no bump, and `bumpAllowed: false` fails), or from
  `--bump`, not both; without either, from the commit message (`bump` in `versioneer.yml`, `--bump-input`). `none` and (on `three-part`) `patch`
  give the next number in A's line, `minor` and `major` A's next minor or major; a calendar scheme ignores a bump from
  `--analysis`, its line follows the date. On a stable stage it also reads from the result what sva compared: a commit
  other than A's fails with `ReleaseBaseChanged` (another run dropped its version after `vnr prepare` had found it as A;
  re-run the job), and a public API sva couldn't compare fails with `ApiNotCompared` unless the bump is `major` already,
  since sva only warns there and its bump may be too low. On a stable stage it needs the full history, fetches again, and fails with
  `OutOfOrder` when the target line has a release tag or marker above A (an older commit built after a newer release,
  or another run's marker this history doesn't contain; a maintenance line, 18.0.5 from 18.0.4 while main is at 19.x,
  is fine), and the same way when releases exist but none is on the history. It then renews the lease once more and
  needs it to last at least another 60 s, checks that the remote has no tag or marker of the version, and reserves it
  with a create-only push of its marker, which it reads back; then it releases the lease. A re-run of a run that
  reserved a version already gets it back (`{Reused}` = `true`, and no `{MarkerId}`: the marker is the earlier
  attempt's, which a skipped publish of this attempt must not delete) and pushes nothing. `--force-version` reserves the
  forced version instead (it fails if the version is taken or doesn't fit the scheme), and `--hotfix` takes
  `vnr prepare`'s `{Hotfix}`. On a prerelease stage (lease `none`) the label comes from the runner's UTC clock, without
  a push or the server: two runs of the same line in the same second get the same label. An empty lease is an error
  (`vnr prepare` didn't run). Errors print their code, e.g. `vnr: OutOfOrder: ...`, and exit with 1, the lease
  released. Its outputs are the version's fields (`{Version}`, `{FullVersion}`, `{Stage}`, `{IsStable}`, ...; `vnr
  conclude -?` lists them), plus `{MarkerId}` (the marker's object) and `{LineMoved}` (`true` for a stable version
  without A or above A's line).
- `vnr complete --version <version> --publish-outcome <outcome>` (after the publish, `if: always()`). With `success`
  it turns the marker into the release tag, `v.1.3.20` annotated with the marker's trailers, in one atomic push that
  also deletes the marker (on a host without atomic pushes, the tag first and then the marker); a repeated call finds
  the tag and changes nothing, and a tag another run released only warns. It completes only this build's marker: its
  object is `--marker`, or, without `--marker`, its `Versioneer-Run` names no other run; otherwise it fails and keeps
  the marker. With `skipped` it deletes the marker only when it is this run attempt's own: its `Versioneer-Run` is
  this run, and its object is `--marker` (conclude's `{MarkerId}`; its `Versioneer-Run-Attempt`, if it has one, must
  still be this attempt) or, without `--marker`, its `Versioneer-Run-Attempt` is this attempt. `failure`,
  `cancelled`, a blank or an unknown outcome keep the marker, so a re-run of the run reuses the version. A blank
  `--version` (conclude failed) or a prerelease does nothing. It fails when neither the marker nor the tag exists, or
  when the tag points to another commit. `-o` takes `{Version}`, `{Outcome}`, `{Result}` (`completed`,
  `already-completed`, `kept`, `abandoned` or `nothing`), `{Tag}`, `{DQ}` and `{NL}`.
- **Runs.** A run is `<host>/<repository>/<run id>` with an attempt, from the CI system (GitHub, GitLab, Azure
  Pipelines, Buildkite, CircleCI, Jenkins) or from `--run` and `--run-attempt` of the three commands. GitLab, CircleCI
  and Jenkins name no attempt: their markers get no `Versioneer-Run-Attempt`, so `vnr complete --publish-outcome
  skipped` needs `--marker` there. A CircleCI "rerun workflow" gets a new `CIRCLE_WORKFLOW_ID` and a Jenkins rebuild a
  new `BUILD_TAG`, so their re-runs don't reuse the version; pass a `--run` that stays the same across re-runs. Without
  a run identity, `vnr` warns, writes no run trailers and can't reuse versions or delete a skipped marker.
- **The stage `none`.** A stage file named `none` (spt's stage for builds it doesn't version) or `--stage none`,
  without a stage of that name in `versioneer.yml`, is the built-in stage `none`: always a prerelease,
  `[Prefix-]u{DateTime}-none[-Postfix]`, numbered locally by `vnr prepare` and `vnr conclude`, without a lease or the
  server. Only lowercase `none` is built in.

```yaml
permissions: { contents: write, id-token: write }
defaults: { run: { shell: pwsh } }   # in bash, write $GITHUB_OUTPUT instead of $env:GITHUB_OUTPUT
steps:
  - uses: actions/checkout@v7
    with: { ref: '${{ github.sha }}', fetch-depth: 0 } # by commit: a tag that started the build may be gone in a re-run
  - run: dotnet tool update Versioneer.Tool -g --version 0.1.*
  - name: Stage
    id: stage
    run: >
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
    run: spt push ... --skip-duplicate   # a re-run after a partial publish skips what is on the feed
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
```

`actions/checkout` keeps its token for the pushes of `vnr conclude` and `vnr complete` (`contents: write`). Without
that permission `vnr conclude` fails, after the build. GitHub starts no workflow for pushes made with that token, so the
release tag of `vnr complete` doesn't trigger workflows on `push: tags`: do what follows a release in this job, or give
`actions/checkout` another token. Pending markers never trigger a workflow, whoever pushes them. Prepare
and conclude run on every stage, `none` included; `--version` and the other values are quoted, so a step that gives
none passes a blank value, which counts as not given. When the build or the tests fail, the publish is skipped and
`vnr complete` deletes the run's marker; when the publish fails, the marker stays and a re-run of the job publishes
the same version.

The server side (ADR 0022, ADR 0025): `POST /v1/packages/{eco}/{name}/leases` takes a lease (`{ stage, commit, runId,
runAttempt, holdSeconds }`; only a CI job's OIDC identity may, with a trust policy that allows `stable`) and answers
`{ id, state, position, fence, expiresAt, holdUntil, endReason }`; `GET …/leases/{id}` polls (and keeps the entry in
line), `POST …/leases/{id}/renew` renews it and `DELETE …/leases/{id}` releases it. A lease is `waiting`, `held` or
`ended`, and `endReason` says why it ended: `released`, `expired` (not renewed in time), `abandoned` (past its hold
time) or `dropped` (its waiter stopped polling). The first lease of a package creates its row on the server. The
problems of a lease: `400 CommitMismatch`, `403 LeaseRequiresWorkload` (not a CI job's OIDC identity), `403 Forbidden`
(no policy allows `stable` for the package), `403 LeaseOwnedByAnotherRun`, `404 LeaseNotFound` and `410 LeaseEnded` (when
renewing). `OutOfOrder`, `HotfixRoomTaken` and the other numbering errors come from `vnr`, not from the server. The
server settings `Versioneer:Leases:ExpirySeconds` (default 120) and `Versioneer:Leases:MaxHoldSeconds` (default 3600)
set how long a lease lives without renewals and the longest hold.

### Look at and mend the versions: `vnr tag`

`vnr tag` is for people, outside the pipeline. It needs no server, reads `tagPattern`, `markerPrefix`, `remote` and
`package` from `versioneer.yml`, and takes `--tag-pattern` and `--remote` like the other commands.

| Command | What it does |
| --- | --- |
| `vnr tag list` | Lists the remote's highest 20 release tags (`--count`, 0 for all) and all its pending markers, with commit, age, run and whether HEAD's history has them. It changes no local tag. `--offline` lists the clone's own; `-o` writes a format per entry, e.g. `-o "{Version} {State}{NL}"`. |
| `vnr tag fetch` | Makes the local release tags and markers the remote's, as `vnr prepare` does, e.g. so `spt version` counts the markers. A local tag that matches the pattern and isn't on the remote is deleted; the output says how to bring it back. |
| `vnr tag check` | Finds a version at two commits, leftover markers, tags `vnr` ignores (not a version, a prerelease, not at a commit), lightweight tags, markers without a run, and tags that differ in the clone. `--project <file>` also compares the project's `SppPatchStep`, `SppReleaseTagFormat` and `SppReleaseMarkerPrefix` with `versioneer.yml`; the project must be restored. An error exits 1, warnings don't. |
| `vnr tag create <version>` | Creates the release tag of a version released outside a pipeline, at `--commit` (default HEAD), or pushes the annotated tag the clone already has there. It never moves a tag, and refuses a version a run has reserved. |
| `vnr tag prune` | Settles the markers no run will complete. It only says what it would do until `--apply`. |

A failed publish keeps its marker, so a re-run can reuse the version. When nobody re-runs it, `vnr tag prune` settles
it by looking at the feed:

```bash
vnr tag prune --feed https://api.nuget.org/v3/index.json            # what would happen
vnr tag prune --feed https://api.nuget.org/v3/index.json --apply    # do it
```

- The feed has the version: the marker becomes the release tag, as `vnr complete` does it.
- The feed knows the package but not the version: the marker is deleted, and the number is free again.
- The feed has only some of the `--packages`, or doesn't know one at all: the marker is kept.
- The release tag exists at the same commit: the marker is a leftover and deleted, whatever its age and also without
  `--feed`.

**Name every package that is released together**, e.g. `--packages nuget/Acme.Shop nuget/Acme.Shop.Api`. By default
only `package` is looked up, and a version of which only another package was published would look unpublished.

Markers younger than 7 days (`--older-than`) are kept, because their run may still publish. GitHub lets a job wait up
to 30 days for an approval, so use `--older-than 30` where jobs wait for approvals, and don't prune while an old run is
being re-run. `--version 1.3.20` looks at one version only: it is completed whatever its age when the feed has it, but an
unpublished marker younger than `--older-than` is still kept, and `--older-than 0` deletes it at once.

The feed must be a NuGet v3 feed that can be read without credentials. Settle other versions by hand, with
`vnr complete --version <version> --publish-outcome success` or by deleting the marker.

### Patch steps and hotfixes

A `three-part` package can count its ordinary patches in steps of 10 or 100, which leaves room for hotfixes of older
releases (ADR 0023): main releases 1.3.0, 1.3.10, 1.3.20, and 1.3.11 to 1.3.19 are the room for hotfixes of 1.3.10.
`vnr prepare` and `vnr conclude` take the step from `patchStep` in `versioneer.yml` (ADR 0024; 1, the default, counts
as before; four-part and calendar schemes refuse a step above 1). The next ordinary patch is the boundary after the
latest stable version in the line, `(patch / step + 1) * step`: after a hotfix 1.3.11 comes 1.3.20. A new line starts at
`.0`, and `--force-version` takes any number.

**Hotfix branches are set per stage.** The `Hotfix` group of a stage's pattern marks its hotfix branches, e.g. spt's
`--production "refs/(heads/(main|release/.+)|heads/(?<Hotfix>hotfix/.+)) => ..."` or a `match` in `versioneer.yml`;
`spt stage` writes `hotfixBranch` into the stage file (`false` when absent), and `vnr` reads it there, or, matching
the ref itself (without a stage file), from the group. A hotfix is looked for on a hotfix branch only;
without a `Hotfix` group no build is a hotfix unless it is forced. That keeps main from being taken for a hotfix: a
release tagged on a branch that is later squash-merged or rebased isn't on main's history, so main would look like a
hotfix and release 1.3.1, 1.3.2, ... instead of 1.3.20. `--hotfix` of `vnr prepare` and `vnr conclude`
overrides the stage: `auto` looks also off a hotfix branch, `true` makes a hotfix without looking, `false` none; blank
(the default) follows the stage. `vnr` logs why: "On a hotfix branch (stage production matched Hotfix)", "Not a
hotfix branch (...), so not a hotfix" or "--hotfix auto: looking ... although not on a hotfix branch".

A build is a **hotfix** of its release base A when a release tag or marker at or above the boundary after A exists in
A's line and HEAD isn't on its history: the build branched off A after main had moved on. On a hotfix branch
`vnr prepare` finds that out once it holds the lease (only when the step is above 1) and writes `{Hotfix}` = `true`;
the pipeline passes it to `vnr conclude --hotfix`, which otherwise looks again.
`vnr conclude` then reserves A's patch + 1 (1.3.11 for a hotfix of 1.3.10), whatever the bump is, as long as it isn't
minor or major. It fails with `HotfixRoomTaken` when A's room already holds a stable version (a second hotfix branch
off the same release: build from a commit that contains the first hotfix, or release an ordinary patch or a minor
from main), and with `HotfixRoomFull` when A's next patch is the next ordinary one. A build of an older commit that is
on the history of a newer release is a stale run, not a hotfix, and stays `OutOfOrder`; so is a build when git can't
tell (a release's commit is missing from the clone). When a branch released at or above the boundary after A and main
didn't merge it (a squash merge), main's next ordinary patch of A is `OutOfOrder`: merge that history, or bump main to
a new line. `--hotfix true` makes a hotfix without the detection. An ordinary build from A ignores A's hotfixes on
other branches, and a hotfix merged back into main is main's base. In the workflow above, a stable hotfix run may skip
the version analysis or run it with `sva --max-bump patch`, which fails the build when the change needs more than a
patch; a prerelease runs it without the cap, since a minor or major bump there previews the new line instead of
failing.

**Prereleases preview hotfixes**, as SPP does: a prerelease takes no lease, so on a hotfix branch (or with
`--hotfix auto|true`) `vnr conclude` finds A among the release tags and markers (`ls-remote` merged with the local
refs, or the local refs with `--offline`) and, with a step above 1, looks for a hotfix as `vnr prepare` does. A hotfix
branch off 1.3.10, while main has released 1.3.20, then builds 1.3.11-u20261219-... instead of main's next ordinary
1.3.30-..., checked like a stable hotfix (`HotfixNotAllowed` for step 1 or another scheme, `HotfixRoomFull`,
`HotfixRoomTaken`; prereleases in the room don't count). A minor or major bump, or a base in a newer line, isn't
refused on a prerelease: it previews the new line as an ordinary build.

## Trusted publishing

The server exchanges a CI job's OIDC token for an access token when a trust policy matches the job
([ADR 0014](Documentation/adr/0014-trusted-publishing-as-built.md)). Configure the issuers it trusts:

```powershell
versioneer --Versioneer:PublicUrl=https://versioneer.example.com --Versioneer:Oidc:Issuers:0:Name=github --Versioneer:Oidc:Issuers:0:Issuer=https://token.actions.githubusercontent.com --Versioneer:Oidc:Issuers:0:Kind=github …
```

`Kind` is `github`, `gitlab`, `entra` or `generic` (with `ClaimMap:repository=<claim>` and the like, e.g. for
Jenkins, Buildkite or CircleCI). Tokens must be issued for the server's public URL; `/v1/oidc/issuers` shows the
audience. Then apply a policy file with the admin key, for an account that exists (`vnr account create`):

```yaml
account: sundews
package: nuget/Sundew*
policies:
  - name: release
    issuer: github
    match:
      repository: sundews/Sundew.Packaging     # or sundews/*
      workflow: .github/workflows/dotnet.yml   # optional, like ref and environment; one value or a list
      ref: ["refs/heads/main", "refs/heads/release/*", "refs/heads/hotfix/*"]   # every ref that builds stable versions
    allow: [stable]
```

```powershell
vnr trust apply -f trust.yml --server http://127.0.0.1:5080 --key-id admin --private-key admin.pem
```

`allow` takes `stable`, `prerelease` and `bump`. Only `stable` does something: it lets the job take the package's lease.
`prerelease` and `bump` are still accepted and stored, but they only guarded the server's own numbering, so they
authorize nothing any more (ADR 0025): prereleases need no server, and git push rights decide the rest. A policy without
`stable` still claims the name and gives its jobs a token, which can only read their own account's claims and policies.

`apply` replaces the package's policies with the file's, claims the package, and pins the GitHub owner's and
repository's IDs (looked up on GitHub's API, with `GITHUB_TOKEN` for private repositories), so a recreated repository
isn't trusted. `vnr trust list` shows the policies and pins. `vnr` finds the job's token in GitHub Actions
(`id-token: write`), Buildkite and CircleCI, or in `VERSIONEER_ID_TOKEN` (GitLab's `id_tokens`, Azure DevOps through
`az account get-access-token`). A CI system without OIDC can't take a lease, so it gets no stable version.
