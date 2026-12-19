# Self-hosting Versioneer

Versioneer is one container image and a PostgreSQL 16+ database. The server keeps no state of its own (plan §12.1), so
one instance on one machine and several instances behind a load balancer run the same image with the same settings.

- [The image](#the-image)
- [Configuration](#configuration)
- [docker compose on one machine](#docker-compose-on-one-machine)
- [TLS and a reverse proxy](#tls-and-a-reverse-proxy)
- [Trusted publishing](#trusted-publishing)
- [Upgrades](#upgrades)
- [Backups](#backups)
- [Rotating the signing key](#rotating-the-signing-key)
- [Several machines](#several-machines)
- [Azure](#azure)
- [Fly.io and Neon](#flyio-and-neon)
- [Unraid](unraid.md), as a demo

## The image

`ghcr.io/sundews/versioneer`, for `linux/amd64` and `linux/arm64`:

| Tag | What |
|---|---|
| `latest` | The latest release |
| `sha-<commit>` | A build of that commit |
| `main` | The latest manual build of `main` |

The server is published with Native AOT and runs on .NET's chiseled `runtime-deps` image: no shell, no package
manager, the non-root user `app` (UID 1654). It listens on port 8080 (`ASPNETCORE_HTTP_PORTS`). Its health check runs
`versioneer --health-check`, which asks `/health/ready`, because the image has no curl. The server applies its
database migrations when it starts.

Each image has an SBOM and build provenance, and is signed with cosign by the release workflow:

```shell
cosign verify ghcr.io/sundews/versioneer:latest \
  --certificate-identity-regexp '^https://github.com/sundews/versioneer/\.github/workflows/dotnet\.yml@' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

To build it yourself, from the repository root (on the architecture it will run on: Native AOT doesn't cross-compile):

```shell
docker build -t versioneer:local .
```

## Configuration

Settings are read from `appsettings.json`, environment variables, secret files and the command line, in that order;
later sources win. In an environment variable, `__` stands for `:` (`Versioneer__PublicUrl`).

**Secret files.** Every file in `/run/secrets` (or `VERSIONEER_SECRETS_DIRECTORY`) is a setting: the file name is the
key, with `__` for `:`, and the contents are the value, without a trailing newline. That is where Docker and Kubernetes
mount secrets, so keys and passwords don't have to be environment variables. Hidden files are skipped.

| Setting | Default | What |
|---|---|---|
| `ConnectionStrings:Versioneer` | — | The PostgreSQL connection string. Required. |
| `Versioneer:PublicUrl` | the request's URL | The URL clients use, e.g. `https://versioneer.example.com`. The issuer of access tokens and the audience of deploy-key assertions and OIDC tokens. Set it behind a proxy. |
| `Versioneer:Auth:SigningKey` | — | The ECDSA P-256 private key that signs access tokens: PEM, or a path to it. Every instance needs the same key. Required outside Development. |
| `Versioneer:Auth:NextSigningKey` | — | The next signing key, published in the JWKS ahead of a rotation. |
| `Versioneer:Admin:PublicKey` | — | The bootstrap admin's public key (PEM or a path), ADR 0012. Without it, nobody can manage accounts. |
| `Versioneer:Oidc:Audience` | the public URL | The audience OIDC tokens must have. |
| `Versioneer:Oidc:Issuers:n:…` | none | The OIDC issuers whose tokens the server exchanges: `Name`, `Issuer`, `Kind` (`github`, `gitlab`, `entra`, `generic`), and optionally `Audience`, `JwksUri`, `JwksFile` and `ClaimMap:<field>` (ADR 0014). |
| `Versioneer:Feeds:AllowedHosts:n` | `api.nuget.org`, `registry.npmjs.org`, `index.crates.io` | The hosts the server may fetch feeds from when it reads a registry itself (`versions:import` without versions, ADR 0016). `*.example.com` matches subdomains. Setting any replaces the defaults, so list the public registries too if you still want them. |
| `Versioneer:Feeds:AllowPrivateAddresses` | `false` | Let feed hosts resolve to loopback, private, link-local and other non-public addresses, for internal registries. Checked when connecting, so DNS rebinding can't get around it. Plain http is only fetched from loopback addresses, and only with this on. |
| `Versioneer:Feeds:TimeoutSeconds` | `30` | The timeout of each feed request, body included (1 to 600). |
| `Versioneer:Feeds:MaxResponseMegabytes` | `32` | The largest feed response read (1 to 1024). Large npm packuments are tens of megabytes. |
| `Versioneer:Feeds:Worker:Enabled` | `true` | Run the background worker on this instance: the checks after each stable allocation and the daily sync of every package's expected feeds (ADR 0017). Every instance can run it; the job queue in the database keeps them apart. |
| `Versioneer:Feeds:Worker:PollSeconds` | `10` | How long the worker waits between rounds when it found less than a full batch of due jobs (1 to 3600). |
| `Versioneer:Feeds:DefaultExpectedFeeds` | `true` | Give a new `nuget` package nuget.org as its expected feed, when its host is on `AllowedHosts`; its versions are imported before its first version is handed out. Other ecosystems have no default. |
| `Versioneer:Feeds:CredentialKey` | — | 32 random bytes in base64 (`openssl rand -base64 32`), or a path to a file holding them, that encrypt the [feed credentials](#feed-credentials) (ADR 0018). Without it the server stores none. Every instance needs the same key; it is checked at start-up. |
| `Versioneer:Feeds:PreviousCredentialKeys:n` | none | Keys that only decrypt, during a change of `CredentialKey`. |
| `Versioneer:Feeds:DefaultNuGetFeedUrl` | `https://api.nuget.org/v3/index.json` | The NuGet service index used as that default feed, e.g. an internal mirror of nuget.org. Its host must be on `AllowedHosts` too. |
| `Versioneer:Database:MigrateOnStartup` | `true` | Apply migrations at start-up, under a lock, so several instances can start at once. |
| `Versioneer:Database:StartupTimeoutSeconds` | `60` | How long to wait at start-up for a database that can't be reached yet, e.g. one that is still starting. |
| `Versioneer:ForwardedHeaders:KnownProxies:n` | none | Addresses of proxies whose `X-Forwarded-For` and `X-Forwarded-Proto` are believed. |
| `Versioneer:ForwardedHeaders:KnownNetworks:n` | none | The same for networks (CIDR), e.g. a platform's ingress. Deploy keys limited to networks rely on the address this gives. |
| `Versioneer:ProtectedNames:Enabled` | `true` | Check claims against the protected-names list (plan §6.3). |
| `Versioneer:ProtectedNames:Files:n` | the built-in list | Your own protected-names files instead. |
| `Versioneer:RateLimits:PerIdentityPerMinute` | `1200` | Requests per minute per token, per instance. |
| `Versioneer:RateLimits:PerAddressPerMinute` | `300` | Requests per minute per address without a token, per instance. |
| `Versioneer:Api:AllowAnonymous` | `false` | Development only: requests without a token get full access. |
| `Logging:Console:FormatterName` | `simple` | `json` for one JSON object per log line. |

The keys are created with `vnr deploy-key generate --out <name>` (`<name>.pem` private, `<name>.pub` public), or
with openssl:

```shell
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out signing.pem
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out admin.pem
openssl pkey -in admin.pem -pubout -out admin.pub
```

Keep `admin.pem` off the server; only `admin.pub` goes there. Signing admin requests is described in the
[README](../README.md#run-the-server).

## docker compose on one machine

[`Deployment/compose/docker-compose.yml`](../Deployment/compose/docker-compose.yml) runs Versioneer and PostgreSQL 17,
with the secrets as files. In that folder:

```shell
mkdir secrets
openssl rand -base64 24 | tr -d '\n' > secrets/postgres-password
printf 'Host=postgres;Database=versioneer;Username=versioneer;Password=%s' "$(cat secrets/postgres-password)" > secrets/connection-string
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out secrets/signing.pem
cp /path/to/admin.pub secrets/admin.pub
chmod 700 secrets && chmod 444 secrets/*
echo 'VERSIONEER_PUBLIC_URL=https://versioneer.example.com' > .env
docker compose up -d --wait
```

The secret files are mounted into the containers as they are, so they must be readable by the containers' users
(Versioneer runs as UID 1654); `chmod 700` on the folder keeps other users of the machine out. `secrets/` and `.env`
are git-ignored. Versioneer listens on `127.0.0.1:8080`; put the reverse proxy in front of it.

`VERSIONEER_IMAGE` in `.env` picks another image, e.g. one you built (`versioneer:local`) or a fixed `sha-…` tag,
which is better than `latest` for controlled upgrades.

## TLS and a reverse proxy

Versioneer speaks plain HTTP and expects TLS to end at a proxy (plan §7.4: TLS only). With Caddy, which gets the
certificate itself:

```
versioneer.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

Then set:
- `Versioneer:PublicUrl` to `https://versioneer.example.com`, so tokens name the right issuer and audience.
- `Versioneer:ForwardedHeaders:KnownProxies` or `KnownNetworks`, if the clients' addresses matter (rate limits per
  address, deploy keys limited to networks). With compose, the proxy's connections reach the container from Docker's
  bridge network (by default within `172.16.0.0/12`). Trust that network only if nothing else on it can reach port
  8080.

## Trusted publishing

To let CI jobs authenticate with their OIDC token (plan §7.1, ADR 0014), add the issuers:

```yaml
# docker-compose.override.yml
services:
  versioneer:
    environment:
      Versioneer__Oidc__Issuers__0__Name: github
      Versioneer__Oidc__Issuers__0__Issuer: https://token.actions.githubusercontent.com
      Versioneer__Oidc__Issuers__0__Kind: github
      Versioneer__Oidc__Issuers__1__Name: gitlab
      Versioneer__Oidc__Issuers__1__Issuer: https://gitlab.com
      Versioneer__Oidc__Issuers__1__Kind: gitlab
```

The server fetches the issuers' keys over https. For an issuer it can't reach, give the keys in a file
(`JwksFile`). Then apply trust policies with `vnr trust apply` (see the [README](../README.md#trusted-publishing)).

## Feed credentials

Internal feeds (Azure Artifacts, GitHub Packages, a private npm or Cargo registry) answer only with credentials, so
without them their versions stay `unknown`. A self-hosted server can keep read-only credentials for them (plan §4,
ADR 0018); the public instance keeps none.

1. Set `Versioneer:Feeds:CredentialKey` on every instance, e.g. as a secret file:
   `openssl rand -base64 32 | tr -d '\n' > secrets/feed-credential-key`, mounted as
   `Versioneer__Feeds__CredentialKey`. Secrets are encrypted with it (AES-256-GCM, bound to their prefix), so a
   backup of the database alone reveals nothing, and losing the key loses the credentials: they must be set again.
2. Put the feed's host on `Versioneer:Feeds:AllowedHosts` (and allow private addresses if it resolves to one).
3. As the admin, set a credential for a URL prefix with `vnr feed-credentials set`, or
   `PUT /v1/feed-credentials` with `prefix`, `scheme` and `secret` (and `username` for `basic`). `basic` sends a user
   name and password or token (NuGet feeds), `bearer` sends `Authorization: Bearer <token>` (npm registries), and
   `token` sends the token as it is (Cargo registries). `GET /v1/feed-credentials` lists them, without secrets;
   `DELETE /v1/feed-credentials/{id}` removes one.

A credential is sent to every URL at or below its prefix (same scheme, host and port), the longest prefix winning, and
never to another origin after a redirect. Keep prefixes as narrow as the registry allows, and use read-only tokens.
Secrets are never returned, logged or audited; the audit log records the prefix, scheme and user name. Each instance
keeps the decrypted credentials in memory for a minute, so a change made on one instance reaches the others within a
minute.

To change the key, set the new one as `CredentialKey` and the old one as `PreviousCredentialKeys:0` on every
instance, set each credential again (it is then encrypted with the new key), and remove the old key. A credential
that no configured key decrypts is skipped with a warning in the log; its feed then answers 401.

## Upgrades

1. Back up the database (below). Migrations only go forward: to go back to an older version, restore the backup.
2. Pull the new image and restart: `docker compose pull && docker compose up -d --wait`.

The first instance to start applies the migrations, under a lock, so instances can be restarted one at a time. To
apply migrations yourself, set `Versioneer:Database:MigrateOnStartup=false` on the instances and start one instance
with it `true` first.

## Backups

The database holds everything: packages, versions, accounts, claims, deploy keys, trust policies and the audit log.
Also keep the signing key, the admin key and the feed credential key somewhere safe; without the signing key, tokens issued before a restore
are no longer valid, which only means clients get new ones.

```shell
docker compose exec -T postgres pg_dump -U versioneer -Fc versioneer > versioneer-$(date +%F).dump
docker compose exec -T postgres pg_restore -U versioneer -d versioneer --clean --if-exists < versioneer-2026-11-30.dump
```

Versions are handed out from a counter that may have gaps (ADR 0001): after restoring an older backup, run
`vnr import` from the package feeds or git tags, so versions published since the backup aren't handed out again.

## Rotating the signing key

1. Create a new key and set it as `Versioneer:Auth:NextSigningKey` on every instance. The JWKS now publishes both.
2. After at least 15 minutes (the lifetime of an access token), make it `SigningKey` and remove `NextSigningKey`.

## Several machines

Run the same image on each machine, behind a load balancer without sticky sessions, with one PostgreSQL server and
the same signing key, admin key and OIDC settings everywhere (plan §12.1). Use a connection pooler (PgBouncer in
transaction mode works; Versioneer only uses transaction-level advisory locks) when instances × pool size would
exceed PostgreSQL's connection limit. Rate limits are per instance.

## Azure

[`Deployment/azure/main.bicep`](../Deployment/azure/main.bicep) creates Azure Container Apps in a virtual network and
Azure Database for PostgreSQL Flexible Server, reached privately, through its built-in PgBouncer (except on the
Burstable tier). The defaults are a small staging setup; the comment at the top lists the public instance's settings
(plan §12.1, ADR 0008).

```shell
az group create -n versioneer -l westeurope
az deployment group create -g versioneer -f Deployment/azure/main.bicep \
  -p signingKey="$(cat signing.pem)" adminPublicKey="$(cat admin.pub)" postgresAdminPassword="$(openssl rand -base64 24)"
```

The output `url` is the server's address. Set `publicUrl` when you add a custom domain. The template passes the keys
and the connection string as Container Apps secrets; Azure Key Vault references can replace them.

## Fly.io and Neon

[`Deployment/fly/fly.toml`](../Deployment/fly/fly.toml) runs two machines from the published image. Create a Neon
project with a `versioneer` database, turn off its scale to zero, and use the pooled endpoint (`-pooler` in the host
name). The commands are at the top of the file. With the database in another provider's network, every query of an
allocation crosses providers, so Azure is the choice for the public instance (ADR 0008); Fly.io and Neon suit a small
self-hosted instance.
