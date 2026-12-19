# 0005. Protected names need a verified domain or GitHub organization

Status: Accepted, 2026-11-26. Plan §6.3. List: `Source/Versioneer.Server/protected-names.yaml`.

## Context

Names are claimed first-come, including prefixes like `Sundew*`. Without protection anyone could claim `Microsoft*`.
An email address at a domain only proves that someone works there, not that they speak for the organization.

## Decision

Well-known names are listed in `Source/Versioneer.Server/protected-names.yaml`, with patterns per ecosystem. Claiming a protected name
needs one of the following:

- **Domain:** an organization that has verified one of the entry's domains with a DNS TXT record (re-checked
  regularly), and an owner of that organization with a verified email at the domain from their sign-in provider.
- **GitHub organization**, for open-source projects without their own domain: the entry lists the GitHub org
  (`githubOrgs`), and the person creating the claim is an owner of that org, checked with `read:org`. The org is pinned
  by its numeric ID and re-checked regularly.

Someone who proves registry ownership of an existing package matching a pattern may claim that exact name, never a
prefix. Self-hosted instances can extend, replace or disable the list.

## Consequences

- The list was reviewed on 2026-11-26. Additions and disputes need a process before the public launch.
- GitHub org ownership only counts for entries that name the org, so the list's maintainers decide which org stands
  for a name.
