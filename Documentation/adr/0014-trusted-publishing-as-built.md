# 0014. Trusted publishing, as built in Phase 4

Status: Accepted, 2026-11-29. Plan §7.1, §8, §10, §13, §14. Extends ADR 0004, ADR 0012 and ADR 0013.
Note (2026-12-20): `vnr next` is removed by ADR 0024 (decision 13); `vnr prepare` and `vnr conclude` match the stage
from the ref as it did, and a CI job's trust policy now grants the lease `vnr prepare` takes.
Note (2026-12-20): partly superseded by ADR 0025. Of a policy's `allow`, only `stable` authorizes something: taking the
lease. `prerelease` and `bump` are still accepted and stored, but authorize nothing. Deploy keys are removed, so a CI
job has only its OIDC token. `vnr` no longer falls back to anonymous reads when its token is refused.

## Context

Phase 4 lets CI jobs authenticate with the OIDC token their CI system issues, instead of a deploy key's private key
kept as a secret. Building it settled how issuers are configured, how each provider's claims become one identity, what
a trust policy matches, how repository IDs are pinned before people can sign in (Phase 7), and how `vnr` finds a token.
It also settled that spt doesn't need a `--versioneer` option.

## Decision

- **The token endpoint takes the token-exchange grant** (RFC 8693): `grant_type=urn:ietf:params:oauth:grant-type:token-exchange`,
  the job's token as `subject_token` with `subject_token_type=urn:ietf:params:oauth:token-type:jwt` (or `id_token`).
  The answer is the usual 15-minute access token, with `issued_token_type`. Errors are OAuth's `invalid_grant`
  (400) with a description that names the job: "No trust policy matches github repository sundews/X, ref …".
- **Issuers are configured, not discovered**: `Versioneer:Oidc:Issuers:n` with `Name` (what policies refer to),
  `Issuer` (the tokens' `iss`), `Kind` (`github`, `gitlab`, `entra` or `generic`), and optionally `Audience`,
  `JwksUri`, `JwksFile` and `ClaimMap`. With no issuers, the grant is refused and deploy keys still work. Issuer URLs
  must be https (http only on a loopback address), and each may be configured once. The audience defaults to
  `Versioneer:Oidc:Audience`, then the public URL, then the request's base URL; `GET /v1/oidc/issuers` lists the
  issuers and the audience to request.
- **Keys are cached per instance** (plan §12.1): read from the discovery document's `jwks_uri` (no redirects, at most
  1 MiB), `JwksUri`, or a file. They are read again after an hour, or at once when a token names an unknown key (at
  most every 30 seconds, so made-up key IDs can't make the server hammer the issuer). Keys up to a day old are used
  while the issuer can't be reached; with no keys at all the endpoint answers 503 `temporarily_unavailable` with
  `Retry-After`.
- **Each kind maps its claims onto one identity**: issuer, subject, repository, repository ID, owner, owner ID, ref,
  workflow, environment and run ID. GitHub: `repository`, `repository_id`, `repository_owner(_id)`, `ref`, the
  workflow file from `workflow_ref`, `environment`, `run_id`. GitLab: `project_path`, `project_id`, `namespace_path`,
  `namespace_id`, `refs/heads/…` or `refs/tags/…` from `ref` and `ref_type`, the pipeline file from
  `ci_config_ref_uri`, `environment`, `pipeline_id`. Entra: the application (`azp` or `appid`) stands in for the
  repository and the tenant (`tid`) for the owner. `generic` takes every field from `ClaimMap`, which can also
  override single fields of the other kinds. Buildkite and CircleCI use `generic` for now.
- **A trust policy** belongs to an account and covers one claim pattern, which it claims (plan §6.1). It names an
  issuer and matches a repository (required; a `*` only after a fixed owner, so `sundews/*` but never `*`), and
  optionally lists of workflows, refs and environments. `*` matches any characters. Repositories and environments
  are compared ignoring case, as GitHub and GitLab treat them; refs and workflows exactly. It allows any of `stable`,
  `prerelease` and `bump`. The grants of all matching policies are combined, and a policy only grants while its
  account still has a claim covering its pattern.
- **`bump` is a permission of its own.** Bumping a line now needs a token whose scope has `pattern:bump`. Deploy keys
  that allow stable versions also get `bump`, as before; trust policies say so separately, so feature branches can
  get prereleases without moving the line.
- **IDs are pinned per account and issuer.** `vnr trust apply` looks up the owner's and repository's IDs on GitHub
  (`api.github.com`, or `GITHUB_API_URL`; `GITHUB_TOKEN` for private repositories) and sends them; a file may give
  `repositoryId` and `ownerId` itself, and doing so replaces a pin. Otherwise the IDs are pinned the first time a
  token for the path is exchanged, which the plan already intended for `owner/*` repositories. A token whose IDs
  differ from the pins is refused, with a message that says the repository may have been recreated. Pins are written
  under a unique key, so two instances pinning at once agree on one ID. Pinning and every policy change are audited.
- **A subject token is accepted once**, like a client assertion: its `jti` (Entra's `uti`, or else its hash) is kept
  until it expires. GitLab's `id_tokens` are fixed for the job, so a job gets one exchange per token; `vnr` keeps the
  access token for the whole command.
- **The run identity comes from the token**: `oidc:<issuer>:<repository ID or path>/<run ID>`, so a re-run (a new
  attempt of the same GitHub run) gets the same version (plan §3.4), and nothing self-reported is trusted.
- **`vnr` finds the job's token itself**, after a deploy key and `VERSIONEER_TOKEN`: `VERSIONEER_ID_TOKEN` (GitLab's
  `id_tokens`, or any CI that can put a token in a variable), GitHub Actions' request endpoint
  (`ACTIONS_ID_TOKEN_REQUEST_URL`, with `permissions: id-token: write`), `buildkite-agent oidc request-token`, and
  `circleci run oidc get` (in jobs that have `CIRCLE_OIDC_TOKEN_V2`). It requests the server's URL as the audience,
  or `VERSIONEER_AUDIENCE`. For reads, a refused token falls back to anonymous access with a warning, so public
  versions can still be read from a job no policy matches. In GitHub Actions without a token or key, a 401 says to add
  `id-token: write`. Azure DevOps gets its Entra token with `az account get-access-token` into `VERSIONEER_ID_TOKEN`.
- **`vnr trust apply -f <file>`** sets a pattern's policies declaratively: listed policies are created or updated by
  name, the pattern's other policies are deleted. `vnr trust list` shows them with their pins; `vnr trust remove`
  deletes one. They need the admin key until sign-in (Phase 7).
- **spt gets no `--versioneer` option.** `vnr next` replaces `spt stage-build`'s version lookup: it matches the same
  stages, takes the bump from the run, and writes spt's output formats, so the version goes to `dotnet build` as
  `GlobalVersion` (or into `Directory.Build.props`) and `spt push` stays as it is. SPP's own integration for local
  builds (Phase 5) is unaffected.

## Consequences

- A CI job needs no secret for Versioneer: `permissions: id-token: write` and a trust policy are enough.
- Pinning on first use trusts the first token for a path. `vnr trust apply` closes that gap for GitHub; for other
  issuers, give the IDs in the file when they matter.
- A deleted and recreated repository is refused until its policy is applied again with the new ID.
- Trust policies are matched against every policy of the issuer in memory. That is fine at today's scale; an index on
  the repository's owner can come later.
- Moving the Sundew.Packaging workflow onto Versioneer, the last item of Phase 4, waits for a running instance (Phase
  6 or 8).
