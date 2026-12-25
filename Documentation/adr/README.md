# Architecture decision records

| # | Decision | Status |
|---|---|---|
| [0001](0001-gap-tolerant-counter.md) | Hand out stable versions from a counter that may have gaps | Superseded by 0024 and 0025 |
| [0002](0002-current-line-and-bump.md) | Store the current line on the server; bump is a one-off request | Accepted; extended by 0021; the current line superseded by 0024 and 0025 |
| [0003](0003-expected-feeds.md) | Watch expected feeds instead of a publish callback | Superseded by 0025 |
| [0004](0004-trusted-publishing.md) | Trusted publishing (OIDC) first, deploy keys as fallback, no static API keys | Accepted; deploy keys removed by 0025 |
| [0005](0005-protected-names.md) | Protected names need a verified domain or GitHub organization | Accepted |
| [0006](0006-dotnet-native-aot.md) | .NET 11 with Native AOT for the server and `vnr` | Accepted |
| [0007](0007-stateless-instances.md) | Stateless instances, all shared state in PostgreSQL | Accepted; the shared state of allocation and jobs removed by 0025 |
| [0008](0008-public-instance-on-azure.md) | Provider-neutral server; the public instance runs on Azure | Accepted |
| [0009](0009-allocation-details.md) | Allocation details settled in Phase 1: package lock, re-run key, modes without a line | Superseded by 0025; the package row stays the lock, for the lease |
| [0010](0010-versioning-schemes.md) | Each package has a versioning scheme; requests don't send a mode | Accepted; where the scheme is stored superseded by 0024 and 0025 |
| [0011](0011-feed-sources.md) | Import and watch versions from each package manager through feed sources | Superseded by 0025 |
| [0012](0012-api-and-deploy-keys.md) | API, deploy keys and the bootstrap admin, as built in Phase 2 | Accepted; extended by 0013; deploy keys, default scheme, private packages and import removed by 0025 |
| [0013](0013-vnr-client.md) | `vnr`, the universal client, as built in Phase 3 | Accepted; extended by 0014, 0021 and 0022; `vnr next`, `vnr record`, `vnr latest`, `vnr status` and `vnr import` removed by 0024, `vnr deploy-key` by 0025 |
| [0014](0014-trusted-publishing-as-built.md) | Trusted publishing (OIDC), trust policies and ID pinning, as built in Phase 4 | Accepted; `prerelease` and `bump` authorize nothing since 0025 |
| [0015](0015-container-and-self-hosting.md) | The container image and self-hosting, as built in Phase 6 | Accepted; the runtime image changed by 0026 |
| [0016](0016-feed-sources-as-built.md) | Feed sources and the fetch guard, as built in Phase 5 | Superseded by 0025 |
| [0017](0017-expected-feeds-and-watcher.md) | Expected feeds, the job queue and feed checks, as built in Phase 5 | Superseded by 0025 |
| [0018](0018-feed-credentials.md) | Feed credentials, as built in Phase 5 | Superseded by 0025 |
| [0019](0019-vnr-stage-file.md) | `vnr next` takes the stage from spt's stage file | Accepted; `vnr next` removed by 0024, `vnr prepare` and `vnr conclude` read the file |
| [0020](0020-vnr-next-force-version.md) | `vnr next --force-version` records the forced version | Accepted; `vnr next` removed by 0024, `vnr conclude --force-version` reserves it |
| [0021](0021-commit-of-each-version.md) | Versioneer records the commit of each version; the release base comes from Versioneer | Accepted; release base superseded by 0022; `vnr next`, `vnr record` and `vnr import` removed by 0024; the stored commits and the list of releases by 0025 |
| [0022](0022-package-leases.md) | A package lease serializes finding the release base and allocating | Accepted; extended by 0023; base on the lease and allocation under it superseded by 0024 and removed by 0025 |
| [0023](0023-patch-steps-and-hotfixes.md) | Patch steps leave room for hotfixes of older releases | Accepted; amended 2026-12-19 (hotfix branches per stage, prerelease previews); the step comes from `versioneer.yml` since 0024, the package setting removed by 0025 |
| [0024](0024-tags-as-the-version-store.md) | Release tags and pending markers in git are the version store | Accepted (step 1, the `vnr` client; `vnr next`, `vnr record`, `vnr latest`, `vnr status` and `vnr import` removed); what it left on the server removed by 0025 |
| [0025](0025-server-keeps-only-the-lease.md) | The server keeps only the lease | Accepted (step 3, the server shrink) |
| [0026](0026-azure-sql-beside-postgresql.md) | Azure SQL Database and SQL Server beside PostgreSQL | Accepted; not run on Azure yet |
| [0027](0027-web-hosts-with-iis.md) | Windows web hosts with IIS, and a database that stays small | Accepted; runs at https://versioneer.net |
| [0028](0028-releasing-and-deploying.md) | Releasing and deploying Versioneer from GitHub | Accepted; what a release publishes extended by 0029 |
| [0029](0029-vnr-on-nuget-org.md) | `vnr` on nuget.org | Accepted |

Each record has a context, a decision and its consequences. A decision is changed by a new record that supersedes the
old one, not by editing it.
