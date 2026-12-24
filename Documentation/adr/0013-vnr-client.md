# 0013. `vnr`, the universal client, as built in Phase 3

Status: Accepted, 2026-11-29. Plan §4.1, §7.2, §10, §11, §12. Extends ADR 0006 and ADR 0012.

Note (2026-11-29): extended by ADR 0014. `vnr` also authenticates with the CI job's OIDC token, has `vnr trust`, and
spt gets no `--versioneer` option, so the last consequence below is void. Extended by ADR 0016 too: `vnr import`
reads the `nuget-v3`, `npm` and `cargo-sparse` feeds.

Note (2026-12-14): extended by ADR 0019. `vnr next --stage-file` takes the stage spt matched from its stage file
instead of matching the ref.
Note (2026-12-14): extended by ADR 0020. `vnr next --force-version` records a forced version on a stable stage like
`vnr record`, and fails if it is taken.
Note (2026-12-15): extended by ADR 0021. `vnr` sends the commit with `next`, `record` and `import` (git tags carry
the commit they point to), `vnr base` finds the release base from the commits Versioneer recorded, and `vnr next
--analysis-base` bumps from it.
Note (2026-12-15): extended by ADR 0022, which replaces `vnr base` and `--analysis-base`: `vnr prepare` takes the
package's lease and finds the release base, `vnr conclude` allocates with it, and `vnr lease keep` renews it.
Note (2026-12-20): `vnr next` and `vnr record` are removed by ADR 0024 (decision 13): `vnr prepare` and
`vnr conclude` number every build, and match the stage from the ref, or take `--stage`, as `vnr next` did.
`vnr latest` and `vnr status` are removed too (ADR 0024, decision 13): they read the server's stored versions, which
`vnr conclude` no longer writes; exit code 2 is left to `vnr import`.
Note (2026-12-20): `vnr import` is removed too (ADR 0024, decision 13): it copied release tags or a feed's versions
into the server's stored versions, which nothing reads any more. Exit code 2 goes with it: `vnr` exits with 0, or 1 on
an error. The import sources of the decision below are gone from `Versioneer.Client`.
Note (2026-12-20): partly superseded by ADR 0025. `vnr deploy-key` is removed; `vnr key generate` creates the key pairs
of the server and its admin. `--key-id` and `--private-key` are for the admin's commands and `vnr token`; `vnr prepare`,
`vnr conclude` and `vnr lease keep` don't have them. Assertions carry no `run_id`. A missing scheme is `three-part` (ADR
0024): there is no `SchemeRequired` to retry.

## Context

Phase 3 turned `vnr` from a stub into the client CI uses: it reads `versioneer.yml`, matches the stage, takes a bump
from the run, asks the server for the next version and writes it into manifests and CI outputs. Building it settled the
command-line parser the plan left open, and raised questions about credentials, retries, manifests and packaging.

## Decision

- **Sundew.CommandLine is the parser.** It publishes under Native AOT with no warnings and works at run time (checked
  with a spike before use, and by the AOT smoke test since). Building `vnr` found three bugs in 10.0.19: a verb given
  on its own wasn't recognised, a value before an option (or one value too many) crashed the parser, and list options
  printed their default twice in help. They are fixed in 10.0.20 (first used as the prerelease
  `10.0.20-u20261129-110541-ci`), so values and options may be given in any order
  (`vnr record 1.2.9 -p nuget/Acme.Tool`), and `vnr` has no workarounds for them.
- **The logic lives in `Versioneer.Client`, the parsing in `Versioneer.Cli`.** The client library holds the
  configuration reader, stage matching, bump detection, the API client, deploy-key signing, manifest writers, import
  sources and the commands. Its types are internal, visible to `vnr` and the tests. The server tests run `vnr`'s entry
  point, argument parsing included, against a real server and database.
- **The API types are mirrored, not shared.** The server's request and response records use Infrastructure types;
  sharing them would pull the server's dependencies into `vnr`. The end-to-end tests catch any drift.
- **Secrets come from environment variables only.** `VERSIONEER_TOKEN`, or `VERSIONEER_KEY_ID` with
  `VERSIONEER_PRIVATE_KEY` (PEM text or a file). The command line takes only a key file (`--private-key`), for local
  use with the admin key, so keys don't end up in CI logs or shell history. `vnr token` prints an access token and
  replaces `New-VersioneerToken.ps1`.
- **The run comes from the CI system's variables**: GitHub Actions, GitLab, Azure Pipelines, Buildkite, CircleCI and
  Jenkins give the ref, the run ID (signed into the assertion as `run_id`, plan §3.4) and, where available, the commit
  message. Outside CI the ref comes from git.
- **Stages match like spt**: regexes against the ref, in order, unanchored; the first match wins; a stage without a
  regex is a fallback. `Prefix` and `Postfix` groups fill in the prerelease prefix and postfix. Unlike SPP, `vnr`
  replaces characters other than letters, digits and `-` with `-`, so `feature/login/form` gives `login-form` instead
  of a version the server rejects.
- **The default scheme applies only to new packages.** Without a scheme, `vnr` sends none; if the server answers
  `SchemeRequired`, it retries with `three-part` and says so. A configured scheme is checked locally first, so a bump
  the scheme doesn't have (any bump on a calendar scheme) is refused before a request.
- **Retries only where they are safe** (plan §11): in CI, up to four attempts with backoff (honouring `Retry-After`)
  for reads, imports, prereleases and stable requests that carry a run ID, which the server answers with the same
  version again. Timeouts are 10 s in CI and 5 s elsewhere (`--timeout`). The plan's 2 s is for SPP's local builds;
  `vnr` also runs admin commands against remote servers.
- **Manifests are edited as text.** Only the version changes; formatting, comments, line endings and a byte order mark
  are kept. MSBuild files get `<Version>` (added to the first unconditional `PropertyGroup` when missing), `Cargo.toml`
  gets `package.version` and `workspace.package.version`, `package.json` gets its top-level `version`. A crate that
  inherits its version is refused with a pointer to the workspace root. The full version (with metadata) is written.
- **Output** follows spt: `-o`/`--output-formats` with `>file|format` and `>|format` plus `--output-file`, and the
  same names where spt has them. Without formats, `vnr next` prints the full version on stdout; everything else goes
  to stderr. Exit codes: 0, 1 for errors, 2 when `latest` or `status` finds nothing.
- **Import** reads git tags (`git ls-remote --tags`, with a tag format such as `v{Version}`) or a version list (lines
  or JSON), sends at most 5000 versions per request, and drops credentials from git URLs before sending them. Feed
  sources (`nuget-v3`, `npm`, …) arrive with `Versioneer.Feeds` in Phase 5.
- **Packaging**: a dotnet tool with Native AOT packages per RID (`win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`),
  each built on its own OS, plus the framework-dependent `any` fallback and the pointer package
  (`dotnet pack -p:CreateRidSpecificToolPackages=false`; a plain `dotnet pack` also tries to build the host's AOT
  package without a matching restore). CI builds and uploads them as artifacts; nothing is pushed yet. The package ID
  is `Versioneer.Tool` (decided 2026-11-29); the command stays `vnr`.

## Consequences

- A fixed `base` in `versioneer.yml` stays below the line after a bump, which the server treats as a maintenance build
  (plan §3.3). Projects that bump should leave `base` out, or read it from a manifest `vnr` writes.
- CI also smoke-tests the AOT binaries (`Source/Build/Test-AotSmoke.ps1`), which catches trimming and source-generation
  problems the JIT-based tests can't.
- spt's `--versioneer` and `--bump-*` options are changes in Sundew.Packaging and are done there.
