# 0016. Feed sources and the fetch guard, as built in Phase 5

Status: Superseded by ADR 0025, 2026-12-20 (accepted 2026-11-30). Plan §4, §4.1, §9, §11, §12. Extended ADR 0003 and
ADR 0011.

Note (2026-12-20): `vnr import` is removed by ADR 0024 (decision 13), with its feed reads and `--fetch-on-server`:
`vnr` reads no feed any more, and uses `FeedSources` only to resolve `vnr feeds add|remove --from`. The server's
`versions:import`, its fetch guard and the watcher stay until the server shrinks.
Note (2026-12-20): superseded by ADR 0025, the server shrink: `Versioneer.Feeds`, `versions:import`, the fetch guard and
the settings `Versioneer:Feeds:*` are removed.

## Context

ADR 0011 decided that versions are imported and watched through one feed source per package manager, shared by the
server and `vnr`. Phase 5 starts with that library, `Versioneer.Feeds`: the `nuget-v3`, `npm` and `cargo-sparse`
sources, the guard the server fetches through, `vnr import` from feeds, and server-side fetching in
`versions:import`. Expected feeds, the background watcher and its checks, the daily sync, import on package creation
and feed credentials build on it and come next. Building it settled what each registry's responses mean and how
fetching is kept safe.

## Decision

- **One library, `Versioneer.Feeds`,** referenced by the server and by `vnr`. It depends on nothing of Versioneer's
  (only NuGet.Versioning), reads JSON with `JsonDocument` (no reflection, Native AOT safe), and doesn't log: results
  carry their warnings. A source gets a `FeedClient`, which does every HTTP request, so the guard can't be bypassed.
- **A source reads every version the registry won't accept again**, with its state (`listed`, `unlisted`, `yanked`,
  `unpublished`) and, when the registry says, its publish time. A package the registry doesn't know is a result with
  no versions (`Found` false), not an error.
  - **`nuget-v3`**: the URL is the service index (`https://api.nuget.org/v3/index.json`). The version list comes
    from the flat container (`PackageBaseAddress/3.0.0`, `{base}{lowercase id}/index.json`), which lists unlisted
    versions too. States and publish times come from the registration (`RegistrationsBaseUrl/3.6.0`, else `3.4.0`,
    else the plain `RegistrationsBaseUrl`), pages fetched when they aren't inlined: `listed: false`, or a
    `published` time in 1900, is `unlisted`. If the registration can't be read, the versions are `listed` without
    publish times, with a warning. Versions are matched by NuGet.Versioning, so `1.2.3` and `1.2.3.0` are one.
  - **`npm`**: the full packument (`GET {registry}/{name}`, `Accept: application/json`; `@scope/name` is sent as
    `@scope%2fname`). Versions under `versions` are `listed`, deprecated ones too. Versions only in `time` (not the
    `created`, `modified` or `unpublished` keys) are `unpublished`: npm never allows them again. A package that was
    unpublished entirely has `time.unpublished.versions`, all `unpublished`. `time[version]` is the publish time.
  - **`cargo-sparse`**: the URL is the index (`https://index.crates.io`, with or without `sparse+`). The file for a
    name is `1/{n}`, `2/{n}`, `3/{first char}/{n}` or `{first two}/{next two}/{n}`, lower case. Each line is a JSON
    object; `yanked: true` is `yanked`, else `listed`; `pubtime`, when present, is the publish time. Cargo treats `-`
    and `_` as the same, so a 404 is retried with them swapped.
- **Source names** default to the package's name, in the feed's spelling (NuGet ids lower case for requests, npm and
  cargo names as they are), and can be given (`semver/my-tool` from npm `@acme/my-tool`). Which sources an ecosystem
  takes is fixed: `nuget-v3` for `nuget`; `npm` and `cargo-sparse` for `semver` (and for `npm` and `cargo` when those
  ecosystems arrive). `git` and `file` stay `vnr`-only and fit any ecosystem.
- **The fetch guard** (`FeedClient` with a `FeedFetchPolicy`), for the server:
  - Hosts must be on the allow-list (`Versioneer:Feeds:AllowedHosts`; default `api.nuget.org`,
    `registry.npmjs.org`, `index.crates.io`; `*.example.com` matches subdomains). Self-hosted instances set their own.
  - https only; http only for loopback addresses, which also need private addresses allowed.
  - The address a host resolves to is checked when connecting, not before, so DNS rebinding can't slip past:
    loopback, private, link-local, carrier-grade NAT, unique-local, multicast and unspecified addresses are refused
    unless `Versioneer:Feeds:AllowPrivateAddresses` is on (self-hosted instances with internal registries).
  - Redirects are followed by hand, at most 5, each one checked like the first request.
  - A timeout (`Versioneer:Feeds:TimeoutSeconds`, 30) and a size limit per response
    (`Versioneer:Feeds:MaxResponseMegabytes`, 32: large npm packuments are tens of megabytes).
  - `vnr` uses the same client with a permissive policy (any host, private addresses, redirects), because it runs
    where the developer's or CI's registries are.
- **`versions:import` without `versions`** has the server fetch the source through the guard. A source the server
  may not fetch is `FeedNotAllowed` (400), an unreachable or broken one `FeedUnavailable` (502), a package the
  registry doesn't know `FeedPackageNotFound` (404). Admin only, like every import until sign-in (Phase 7).
- **A re-import updates what it knows**: an observation's state and publish time are overwritten when they change
  (a version yanked later), and `first_seen_at` is kept. New versions count as `imported`; known ones, changed or
  not, as `alreadyKnown`. The source type must fit the package's ecosystem, and a feed source needs an absolute
  http(s) URL. A package created by an import gets its claim's default scheme, like the other ways packages are
  created.
- **`vnr import --from <type>[:<url>]`** reads `nuget-v3`, `npm` and `cargo-sparse` as well as `git` and `file`;
  without a URL, the public registry (nuget.org, npmjs, crates.io). `--name` gives the source name;
  `--fetch-on-server` asks the server to fetch instead of reading locally. Feeds that need credentials aren't read
  yet; that comes with feed credentials.

- **Settled while building it:**
  - A read can't always tell states: when a NuGet registration fails, the result says so (`StatesKnown` false) and
    the versions go up without state or publish time, which the server takes as "keep what you have".
  - A feed has one identity: the URL is stored as its absolute form and the name only when it isn't the package's
    default (NuGet ids ignoring case, Cargo names with `-` and `_` the same), whether `vnr` sends it or the server
    fills it in. Feed URLs with credentials are refused, since the URL is stored and logged.
  - Cargo: a 404 is retried with every `-`/`_` spelling, at most 16, like Cargo itself; 451 counts as not found.
  - `vnr`'s permissive policy also fetches plain http from any host (internal registries); the server only from
    loopback with private addresses allowed. The server uses no proxy while private addresses are refused, because a
    proxy would resolve the host past the address check.
  - Names `.` and `..` are answered as not found without a request; bodies that don't decompress or decode are
    invalid responses.
  - The import result has `warnings` (the feed's, for a server fetch). A server fetch of more than 5000 versions is
    imported in chunks, highest version first, so a missing line is set from the highest stable version.
  - `vnr import --fetch-on-server` waits up to 120 s by default (`--timeout` changes it): the server reads several
    documents per feed.

## Consequences

- Statuses (`seen`, `gap`, `unknown`), expected feeds, the watcher and the daily sync can use the sources as they
  are; this increment writes no `feed_status`.
- A version a registry deleted without trace can't be imported; reusing it fails at push, which gaps already
  tolerate (plan §4.1).
- The public instance can only reach the three public registries; self-hosted instances widen the list.
