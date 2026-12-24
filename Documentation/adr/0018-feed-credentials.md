# 0018. Feed credentials, as built in Phase 5

Status: Superseded by ADR 0025, 2026-12-20 (accepted 2026-12-12). Plan §4, §4.1, §7.4. Extended ADR 0016 and ADR 0017.

Note (2026-12-20): `vnr import` is removed by ADR 0024 (decision 13), and with it `vnr`'s own feed credential
(`VERSIONEER_FEED_TOKEN`, or `VERSIONEER_FEED_USERNAME` with `VERSIONEER_FEED_PASSWORD`). The server's stored
credentials and `vnr feed-credentials` stay; whether they go when the server shrinks is open (plan §16).
Note (2026-12-20): superseded by ADR 0025, the server shrink: the stored credentials, their endpoints, the setting
`Versioneer:Feeds:CredentialKey` and `vnr feed-credentials` are removed.

## Context

Self-hosted instances watch internal feeds (Azure Artifacts, GitHub Packages, a private npm or Cargo registry) that
answer only with credentials, so their versions stay `unknown`. `vnr import` has the same problem on a developer's or
CI's machine. Plan §4 allows read-only credentials for internal feeds on self-hosted instances only, stored
encrypted; the public instance never stores any.

## Decision

- **A credential belongs to a URL prefix**: scheme, host, port and a path at or below the prefix's path, at a `/`.
  For a URL, the credential with the longest covering prefix is used. `FeedClient` asks for the header on every
  request and every redirect, so a redirect to another origin carries no credential.
- **Three ways of sending one**, which together cover the registries: `basic` (user name and password or token: NuGet
  feeds such as Azure Artifacts and GitHub Packages), `bearer` (`Authorization: Bearer <token>`: npm registries) and
  `token` (`Authorization: <token>`, the token as it is: Cargo registries).
- **The server stores credentials only when it has a key**: `Versioneer:Feeds:CredentialKey` (32 random bytes,
  base64, or a path to a file holding them; a secret file works, ADR 0015). Without one, the credential endpoints
  answer that credentials aren't enabled, as on the public instance. Secrets are encrypted with AES-256-GCM (a new
  random nonce for each secret, the credential's prefix as associated data, so a secret can't be moved to another
  prefix); the row keeps the key's ID (the first 8 bytes of its SHA-256, hex) so that
  `Versioneer:Feeds:PreviousCredentialKeys:n` can still decrypt during a key change. A secret that can't be decrypted
  is skipped with a warning; the feed then answers 401 and its versions stay `unknown`.
- **The admin manages them** (until sign-in, Phase 7): `GET /v1/feed-credentials` lists them without secrets,
  `PUT /v1/feed-credentials` adds or replaces the one for a prefix, `DELETE /v1/feed-credentials/{id}` removes one.
  Secrets are never returned, logged or audited; the audit log records the prefix, scheme and user name. A
  credential's prefix must still pass the fetch guard (the allow-list), which keeps deciding what may be fetched at
  all. The server keeps the decrypted credentials in memory for a minute.
- **`vnr`** manages them with `vnr feed-credentials list|set|remove`, reading the secret from an environment variable
  (`VERSIONEER_FEED_SECRET`) or a file, never from the command line. For its own imports, `vnr` reads the feed's
  credential from the environment: `VERSIONEER_FEED_TOKEN` (sent as `basic` with the user name `vnr` for NuGet feeds,
  `bearer` for npm, `token` for Cargo), or `VERSIONEER_FEED_USERNAME` with `VERSIONEER_FEED_PASSWORD` (`basic`), for
  the imported feed's origin only. Reading NuGet.config, `.npmrc` or Cargo's credential files can come later.

- **Settled while building it:** one rule decides what a secret may be, in the server and in `vnr`
  (`FeedCredential.IsSendable`): at most 8192 characters, no control characters, and printable ASCII for `bearer` and
  `token` (a token also without spaces), so a secret that would fail on every fetch is refused when it is set, and no
  error message ever repeats it. `vnr import` refuses to send `VERSIONEER_FEED_*` to a public registry nobody named
  (an import without a feed URL), since the variables aren't tied to a host. A prefix is stored with a trailing `/`.

## Consequences

- Private feeds get statuses on self-hosted instances; the public instance can't store a credential at all.
- Losing the key loses the credentials (they must be set again); backups of the database alone reveal nothing.
- A credential gives the server read access to everything under its prefix, so prefixes should be as narrow as the
  registry allows.
