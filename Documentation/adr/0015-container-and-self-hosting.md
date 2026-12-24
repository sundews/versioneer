# 0015. The container image and self-hosting, as built in Phase 6

Status: Accepted, 2026-11-30; the runtime image is `chiseled-extra` since ADR 0026. Plan §12, §12.1. Extends ADR 0006, ADR 0007 and ADR 0008.

## Context

Phase 6 packages the server for others to run: a container image, `docker compose` for one machine, templates for
Azure and Fly.io, and a published, signed image. The decisions below came up while building it.

## Decision

- **The image is built on the architecture it runs on.** Native AOT doesn't cross-compile, so the Dockerfile builds
  for the platform it is built on (`TARGETARCH`), and CI builds `linux/amd64` and `linux/arm64` on their own runners,
  pushes each by digest, and joins them into one multi-arch image. Emulated builds would work but are slow.
- **The image builds on `sdk:11.0-resolute-aot`**, which has the native toolchain, and **runs on
  `runtime-deps:11.0-resolute-chiseled`** (.NET 11's images are Ubuntu 26.04): no shell, no package manager, the non-root user `app`
  (UID 1654), port 8080. The AOT binary needs nothing else. Without ICU or time zone data, which the server doesn't use
  yet (calendar schemes with a time zone per package, plan "Later", would need `-chiseled-extra`).
- **The health check is the server binary itself**: `versioneer --health-check [path or URL]` asks `/health/ready`
  on the local port and exits 0 or 1, because the image has no curl. Platforms with their own probes (Container Apps,
  Fly.io) call `/health/live` and `/health/ready` directly.
- **Secrets can be files.** Every file in `/run/secrets` (or `VERSIONEER_SECRETS_DIRECTORY`) is a setting named like
  an environment variable (`ConnectionStrings__Versioneer`). They override environment variables, and the command line
  overrides them. This covers Docker and Kubernetes secrets without a new dependency; the keys could already be paths.
- **Proxies can be trusted by network** (`Versioneer:ForwardedHeaders:KnownNetworks`), because a platform's ingress
  has no fixed address. The Azure template trusts its apps subnet.
- **The image is published only for a release tag or a manual run**, not for every push to `main`: publishing is
  outward-facing and stays a deliberate step. Every push still builds both images and smoke-tests them: the AOT smoke
  test runs with the server in the container, and the compose stack is started and waited on until both health checks
  pass. Images get an SBOM and build provenance (`mode=max`) and a keyless cosign signature with the workflow's OIDC
  identity. Tags: `latest` for a release, `sha-<commit>`, and the branch for a manual run.
- **Compose** runs PostgreSQL 17 and Versioneer with every secret as a file, and binds Versioneer to
  `127.0.0.1:8080` for a reverse proxy in front. Secret files must be readable by the container users, since compose
  mounts files as they are; the docs keep the folder `700`.
- **Azure** (Bicep): Container Apps in a virtual network, PostgreSQL Flexible with private access only, through its
  built-in PgBouncer on 6432 except on the Burstable tier, which has none. Parameters move it from a staging setup
  (B1ms, one replica) to the public instance's (D2ds_v5, a zone-redundant standby, zone-redundant apps, two replicas).
- **Fly.io** runs two machines from the published image, with Neon's pooled endpoint; Neon's scale to zero should be
  off.

## Consequences

- Building the image needs a machine of each architecture, or QEMU and patience.
- The templates are built and linted in CI (`az bicep build`, `docker compose config`), not deployed: a deployment
  needs an Azure subscription or a Fly.io account. The first real deployment comes with the public instance (Phase 8)
  or a staging instance for the Sundew.Packaging migration (Phase 4's last item).
- Until the first release, `ghcr.io/sundews/versioneer:latest` doesn't exist; build the image or use a `sha-…` tag
  from a manual run.
