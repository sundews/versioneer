# 0004. Trusted publishing first, deploy keys as fallback, no static API keys

Status: Accepted, 2026-11-26. Plan §7.

Note (2026-12-20): partly superseded by ADR 0025. Deploy keys, the fallback, are removed: they couldn't take a package's
lease (ADR 0022), and prereleases need no key. CI without OIDC tokens gets no stable version. The signed assertion (RFC
7523) stays for the bootstrap admin key (ADR 0012).

## Context

Long-lived API keys stored as CI secrets leak and are rarely rotated. nuget.org, npm, PyPI and crates.io have moved
to trusted publishing, where the CI system's OIDC token proves which repository and workflow is running.

## Decision

- CI authenticates with its OIDC token, exchanged for a short-lived Versioneer token (RFC 8693). Trust policies pin
  issuer, repository and owner IDs, and creating a policy claims the name.
- Where no OIDC token is available, deploy keys: an ECDSA P-256 key pair whose private key signs a short ES256
  assertion (RFC 7523). The server stores only the public key. Not Ed25519: .NET 11 and Microsoft.IdentityModel don't
  support it, and Azure Key Vault can't hold it.
- No static API keys and no GitHub App.

## Consequences

- No secrets to store for GitHub, GitLab, Azure DevOps, Buildkite or CircleCI.
- Claim mappings are needed per CI provider (`github`, `gitlab`, `entra`, `generic`).
- Replay protection (`jti`) must be shared across server instances (ADR 0007).
