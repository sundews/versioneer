# 0026. Azure SQL Database and SQL Server beside PostgreSQL

Status: Accepted, 2026-12-20 (Kim: "I prefer to have all in one and not Neon plus azure", and yes to adding Azure SQL).
Built the same day. Not run on Azure itself yet. The choices listed at the end were made while building it.

Changes plan §12 ("PostgreSQL 17", "one database engine to test") and the runtime image of ADR 0015. ADR 0008 (the public instance on Azure's PostgreSQL)
and the self-hosting setups stay as they are.

## Context

The first trial needs a server GitHub can reach, without a monthly bill, from one provider. Azure's free offers are a
container app that sleeps and Azure SQL databases that pause; its PostgreSQL costs about $19 a month after the first
year. Other providers offer a free PostgreSQL, but not in one place with the server.

## Decision

1. **Two providers, one code.** `Versioneer:Database:Provider` is `postgres` (the default) or `sqlserver` (SQL Server 2019
   or later, Azure SQL Database). The stores (`AccountStore`, `AuditLog`, `DatabaseLeaseStore`) are written once over
   ADO.NET's own types. `VersioneerDatabase` has what differs: 12 statements and the clock (`SqlStatements`), the
   database lock, how lists and times are passed, and which errors pass by themselves.
2. **A migration per provider, with the same name** (`Migrations/Postgres`, `Migrations/SqlServer`); a test compares the
   names.
3. **SQL Server compares as PostgreSQL does.** Every text column has a binary collation, so names and token IDs differ by
   case and accent whatever the database's default is. (Only spaces at the end don't count, and no name or path has
   them; for a token ID it refuses more, not less.)
4. **Every text column is `nvarchar`.** The parameters are. With a `varchar` column SQL Server converts the column, scans
   the index and locks every row it reads: builds of different packages deadlocked in the tests. A test keeps it so.
5. **"Insert unless it exists" locks the key's range** (`updlock, holdlock`) on SQL Server, where PostgreSQL has `on
   conflict`. The package is looked up first, so only a package's first lease inserts.
6. **The native server stays native.** Microsoft.Data.SqlClient doesn't claim full Native AOT support, but it works, and
   the smoke test runs the native server on SQL Server too. It refuses to run without culture data, so the server isn't
   culture-invariant any more: the image is `chiseled-extra` (with ICU), and `Program` makes the invariant culture the
   default. The server grew from 24 to 35 MB (win-x64).
7. **`vnr prepare` waits up to 4 minutes for a sleeping server**, in CI, before it takes the lease: it asks `/health/ready`,
   which also wakes the database. Azure SQL needs about a minute; the retries of a
   request last 7 seconds when the server refuses at once, and 47 at most. Waiting in line and `vnr conclude`'s renewal
   retry longer (35 to 105 seconds), so a restart of the server doesn't fail the builds that hold or wait for a lease.

## Consequences

- A change of the schema or of one of the 12 statements is made and tested twice. The store tests run on both, on SQL
  Server also with Azure SQL's default of readers that don't wait for writers (`read_committed_snapshot`). CI runs the
  server's tests and the smoke test on both, the latter against the Linux image too.
- A name pattern has at most 256 characters, a repository or owner 300 and its ID 400; a token ID above 200 is stored as
  its hash. On both.
- `Deployment/azure/free.bicep` is the free setup ([guide](../azure-free.md)).

## Choices not yet confirmed by Kim

- PostgreSQL stays, and stays the default. The Unraid, compose, Fly.io and big Azure setups use it.
- The free database stops at its monthly limit instead of billing.
- The app signs in with the database's administrator and a password. A managed identity would need no password, but the
  driver's Azure package, which uses reflection.
- The database accepts Azure's own addresses, any customer's: closing it needs a virtual network, which costs.
- Four minutes of patience, also when the server is really gone.
