# 0008. Provider-neutral server; the public instance runs on Azure

Status: Accepted, 2026-11-26. Plan §12.

## Context

Self-hosters should be able to run Versioneer anywhere, but the public instance has one write region (ADR 0007) and
so runs on one provider. The candidates were Azure (Container Apps + PostgreSQL Flexible) and Fly.io + Neon.

Database list prices, November 2026 (USD per month, always on):

| Setup | Per month | Uptime SLA |
|---|---|---|
| Azure D2ds_v5 (2 vCores, 8 GiB), no standby | about $159 | 99.9% |
| Azure D2ds_v5 with a zone-redundant standby | about $318, or $194 with a 1-year reservation | 99.99% |
| Neon Scale, 1 CU (4 GB) | about $163 | credits below 99.95% |
| Neon Scale, 2 CU (8 GB) | about $325 | credits below 99.95% |

## Decision

- The server stays provider-neutral: one image, any PostgreSQL 16+, secrets from a file or environment variable.
  Azure Key Vault is optional. Deployment templates are kept for Azure and for Fly.io + Neon.
- The public instance runs on **Azure** in West Europe: Container Apps with at least 2 replicas across zones, and
  PostgreSQL Flexible General Purpose D2ds_v5 with a zone-redundant standby and the built-in PgBouncer.

## Consequences

- The database is in the same network and zones as the containers, so the allocation transaction holds the line lock
  for as short a time as possible. With Fly.io + Neon every query would cross providers.
- A hot standby in another zone, with a 99.99% SLA. Neon has multi-AZ storage but no standby compute.
- The standby doubles the database cost. A 1-year reservation brings it down by about 40% once the size is confirmed.
- Staging can run on a Burstable B1ms without a standby, about $19/month and free for 12 months on a new account.
