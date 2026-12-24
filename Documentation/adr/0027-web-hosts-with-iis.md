# 0027. Windows web hosts with IIS, and a database that stays small

Status: Accepted, 2026-12-20 (Kim: yes to IIS support for a trial at a Windows web host, and to deleting old lease
records). Tested in IIS Express, in 32 and 64 bits; runs at https://versioneer.net.

Extends ADR 0015 and 0026. Changes ADR 0022 and 0025, where ended leases stay.

## Context

Shared Windows hosts sell .NET and SQL Server together, cheaply and for years at a fixed price. They run a site in IIS,
give no access to the machine, may not have .NET 11 yet, often use 32-bit application pools, and limit the database to as
little as 50 MB.

## Decision

1. **The server runs inside IIS's own process.** It isn't compiled with Native AOT there, because IIS loads the .NET
   runtime itself. The published folder has its own copy of .NET (`Source/Build/Publish-Iis.ps1`, `win-x86` by default)
   and a `web.config` that takes WebDAV out, which would answer `PUT` and `DELETE` itself.
2. **Settings are files in `App_Data/secrets`**, the third place for them after `VERSIONEER_SECRETS_DIRECTORY` and
   `/run/secrets` (which isn't looked for on Windows, where it would be a folder at the drive's root that other customers
   of the host might create). IIS serves nothing from `App_Data`, and an upload of a new version doesn't touch it. Environment
   variables in `web.config` would be overwritten by each upload.
3. **The server starts before its database** there (`Versioneer:Database:StartFirst`): requests wait up to 8 seconds for
   the database, and then get 503 until it is ready. IIS doesn't start a server again that gave up, so a database outage
   would have stopped the site until somebody recycled it.
4. **Taking a lease deletes the package's leases that ended more than 90 days ago**, except the one with the highest
   fencing number, from which the next number follows.

## Consequences

- The smoke test runs in IIS Express too (`Test-AotSmoke.ps1 -Iis <folder>`), also in CI.
- An ended lease can be looked up for 90 days; after that it is unknown (404).

## Choices not yet confirmed by Kim

- 90 days, and no setting for it.
- The audit log is still never deleted: it grows with accounts, claims, policies and new packages, not with releases.
