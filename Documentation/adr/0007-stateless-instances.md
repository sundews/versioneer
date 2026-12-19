# 0007. Stateless instances, all shared state in PostgreSQL

Status: Accepted, 2026-11-26. Plan §12.1.

## Context

The public instance needs high availability: CI stable builds fail when Versioneer can't be reached. Self-hosters may
run on several VMs.

## Decision

Server instances keep no state of their own. Allocation correctness comes from row locks and unique indexes in
PostgreSQL, never from in-process locks. Everything that must be shared lives in the database or in shared
configuration: the per-line rate limit, prerelease timestamps (database clock), `jti` replay protection, the job
queue, the Data Protection key ring, and the token signing key. Migrations run under a transaction-level advisory lock.

## Consequences

- Any number of instances behind a load balancer, without sticky sessions.
- One Postgres primary takes all writes, which is far above CI build rates; one write region.
- A connection pooler (PgBouncer) is needed with many instances, so no session-level Postgres state may be used.
- Concurrency tests run two server instances against one database.
