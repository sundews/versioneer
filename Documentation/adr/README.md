# Architecture decision records

| # | Decision | Status |
|---|---|---|
| [0001](0001-gap-tolerant-counter.md) | Hand out stable versions from a counter that may have gaps | Accepted |
| [0002](0002-current-line-and-bump.md) | Store the current line on the server; bump is a one-off request | Accepted; extended by 0021 |
| [0003](0003-expected-feeds.md) | Watch expected feeds instead of a publish callback | Accepted |
| [0004](0004-trusted-publishing.md) | Trusted publishing (OIDC) first, deploy keys as fallback, no static API keys | Accepted |
| [0005](0005-protected-names.md) | Protected names need a verified domain or GitHub organization | Accepted |
| [0006](0006-dotnet-native-aot.md) | .NET 11 with Native AOT for the server and `vnr` | Accepted |
| [0007](0007-stateless-instances.md) | Stateless instances, all shared state in PostgreSQL | Accepted |
| [0008](0008-public-instance-on-azure.md) | Provider-neutral server; the public instance runs on Azure | Accepted |
| [0009](0009-allocation-details.md) | Allocation details settled in Phase 1: package lock, re-run key, modes without a line | Accepted; modes superseded by 0010 |
| [0010](0010-versioning-schemes.md) | Each package has a versioning scheme; requests don't send a mode | Accepted |
| [0011](0011-feed-sources.md) | Import and watch versions from each package manager through feed sources | Accepted; extended by 0016 |
| [0012](0012-api-and-deploy-keys.md) | API, deploy keys and the bootstrap admin, as built in Phase 2 | Accepted; extended by 0013 |
| [0013](0013-vnr-client.md) | `vnr`, the universal client, as built in Phase 3 | Accepted; extended by 0014, 0021 and 0022 |
| [0014](0014-trusted-publishing-as-built.md) | Trusted publishing (OIDC), trust policies and ID pinning, as built in Phase 4 | Accepted |
| [0015](0015-container-and-self-hosting.md) | The container image and self-hosting, as built in Phase 6 | Accepted |
| [0016](0016-feed-sources-as-built.md) | Feed sources and the fetch guard, as built in Phase 5 | Accepted |
| [0019](0019-vnr-stage-file.md) | `vnr next` takes the stage from spt's stage file | Accepted |
| [0020](0020-vnr-next-force-version.md) | `vnr next --force-version` records the forced version | Accepted |
| [0021](0021-commit-of-each-version.md) | Versioneer records the commit of each version; the release base comes from Versioneer | Accepted; release base superseded by 0022 |
| [0022](0022-package-leases.md) | A package lease serializes finding the release base and allocating | Accepted; extended by 0023 |
| [0023](0023-patch-steps-and-hotfixes.md) | Patch steps leave room for hotfixes of older releases | Accepted; amended 2026-12-19 (hotfix branches per stage, prerelease previews) |

Each record has a context, a decision and its consequences. A decision is changed by a new record that supersedes the
old one, not by editing it.
