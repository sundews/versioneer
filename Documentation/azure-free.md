# Versioneer on Azure for free

This puts a Versioneer server on the internet, so GitHub Actions can reach it, without a monthly bill: a small Azure
Container App and an Azure SQL database of the free offer, which both sleep while nobody uses them. It suits a trial or
a handful of repositories. For the setup that is always on, see [Azure](self-hosting.md#azure).

**What it can and can't do.** Only stable builds use the server, for the time between `vnr prepare` and
`vnr conclude`; prereleases and `vnr complete` need only git. The versions are git tags, so nothing is lost with the
database but the account, the trust policies and the audit log. The first stable build after a pause waits until the
server and the database have started, which takes a minute or two: `vnr prepare` waits up to 4 minutes for them in CI.

Azure may delete an environment in which nothing has run for 90 days. If the server is gone, repeat step 3: the database
is still there. The address may be another one then, so repeat step 5 too.

You need:
- An Azure subscription, with a credit card. Most kinds have the free database offer.
- Admin access to the GitHub repository `sundews/versioneer` and its packages, to publish the image once.
- A PC with the .NET 11 SDK, the Azure CLI (`winget install Microsoft.AzureCLI`) and a checkout of this repository. The
  commands are PowerShell 7, from the checkout's root, all in one terminal: they set variables the next steps use.

- [1. Publish the image](#1-publish-the-image)
- [2. Create the keys](#2-create-the-keys)
- [3. Deploy](#3-deploy)
- [4. Create the account and the trust policy](#4-create-the-account-and-the-trust-policy)
- [5. Tell GitHub](#5-tell-github)
- [What it costs](#what-it-costs)
- [Updating, changing and removing](#updating-changing-and-removing)
- [Troubleshooting](#troubleshooting)

## 1. Publish the image

1. Commit and push the branch to deploy. The image is built from GitHub, and it must contain
   `Deployment/azure/free.bicep`: older versions of the server don't know Azure SQL.
2. On GitHub, open the repository's **Actions** tab, pick the **CI** workflow, and press **Run workflow** on the branch
   to deploy, with **Push the server image to GHCR** ticked. The image is published when every job has passed.
3. A new package is private. Make it public: <https://github.com/orgs/sundews/packages> → **versioneer** → **Package
   settings** → **Change visibility** → **Public**. The template has no registry login.

The image's tag is `sha-` and the commit's first seven digits. In the checkout of that commit, with nothing uncommitted
(`git status`):

```powershell
$env:VERSIONEER_IMAGE = "ghcr.io/sundews/versioneer:sha-$(git rev-parse --short=7 HEAD)"
```

## 2. Create the keys

`vnr` isn't on NuGet yet; build it from the checkout. Keep the keys in a folder outside every repository:

```powershell
dotnet publish Source/Versioneer.Cli -c Release -r win-x64 -p:PublishAot=false -o artifacts/publish/vnr
Set-Alias vnr (Resolve-Path artifacts/publish/vnr/vnr.exe)
$keys = New-Item -ItemType Directory -Force "$HOME/versioneer-keys"
vnr key generate --out "$keys/signing"
vnr key generate --out "$keys/admin"
$env:VERSIONEER_SIGNING_KEY = Get-Content "$keys/signing.pem" -Raw
$env:VERSIONEER_ADMIN_PUBLIC_KEY = Get-Content "$keys/admin.pub" -Raw
[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)).ToLowerInvariant() + 'A!' | Set-Content "$keys/sql-password.txt" -NoNewline
$env:VERSIONEER_SQL_PASSWORD = Get-Content "$keys/sql-password.txt" -Raw
```

In a new terminal, set the alias, `$keys` and the variables again, but don't generate the keys and the password again.

The server signs its access tokens with `signing.pem`. `admin.pem` stays with you: it signs your admin commands, and
the server only gets its public half. The password is the database's; only the server uses it. Back up the folder.

## 3. Deploy

```powershell
az login
az provider register --namespace Microsoft.App --wait
az provider register --namespace Microsoft.Sql --wait
az group create --name versioneer --location germanywestcentral
az deployment group create --resource-group versioneer --parameters Deployment/azure/free.bicepparam --query properties.outputs.url.value --output tsv
```

The last command prints the server's address. To see first what it would create, use `az deployment group what-if` with
the same `--resource-group` and `--parameters`. Check that the server answers; the first time takes longest:

```powershell
$env:VERSIONEER_SERVER = '<the address>'
Invoke-RestMethod "$env:VERSIONEER_SERVER/v1/info" -TimeoutSec 200
```

## 4. Create the account and the trust policy

An admin command waits 5 seconds for the server. `--timeout 180` gives a sleeping one time to start, usually enough:

```powershell
$admin = @('--key-id', 'admin', '--private-key', "$keys/admin.pem", '--timeout', '180')
vnr account create sundews @admin
vnr trust apply -f ../Sundew.Reactive/.github/versioneer-trust.yml @admin
vnr trust list --account sundews @admin
```

The policy claims the package's name for the account and says which repository, workflow and refs may release it
([README](../README.md#trusted-publishing)). GitHub is already set up as an issuer in the template.

## 5. Tell GitHub

In the package's repository (or the organization, for all of them), add an Actions **secret** named `VERSIONEER_SERVER`,
with the address: **Settings** → **Secrets and variables** → **Actions** → **Secrets**. The workflow passes it to `vnr` as
an environment variable: `VERSIONEER_SERVER: ${{ secrets.VERSIONEER_SERVER }}`. As a secret, the address of a private
server doesn't show in the logs. A public address can also be in `versioneer.yml` (`server: <url>`).

## What it costs

| | Free each month | Used |
|---|---|---|
| Azure Container Apps | 180,000 vCPU-seconds, 360,000 GiB-seconds and 2 million requests per subscription | The template's 0.25 vCPU and 0.5 GiB: 200 hours awake |
| Azure SQL Database, free offer | 100,000 vCore seconds, 32 GB of data and 32 GB of backups per database | At its smallest, about 0.68 vCore (its 2 GB of memory count as that much): 40 hours awake |

Allowances as of December 2026; look at Azure's pages for
[Container Apps](https://azure.microsoft.com/pricing/details/container-apps/) and the
[free database offer](https://learn.microsoft.com/azure/azure-sql/database/free-offer) for the present ones. A release
keeps the server awake until about 5 minutes after its last request, and the database for 15 to 25 minutes more: some 80
releases a month at different times fit in.

What can change that:
- **Someone else's requests.** The address is public, and every request wakes the server. Awake for a whole month, it
  would use more than Azure's free allowance, and Azure charges the rest. Set a budget with an alert in Azure's **Cost
  Management**.
- **The database is never billed, but stops** when the month's vCore seconds are used, until the next month. No stable
  version can be released until then. Someone else's requests use them up too: Azure's portal has an alert for it, on the
  database's metric **Free amount remaining**. The setting that bills instead (`BillOverUsage`) can't be taken back.
- **`minReplicas`** of 1 keeps the server running, outside Azure's free allowance.
- Other Container Apps in the same subscription use the same allowance.

## Updating, changing and removing

- **A new version, another key or another password**: set the four variables again, and repeat the deployment of step 3.
  The server starts again with them.
  The database is migrated when the new version starts; migrations only go forward.
- **Always on**: move to [`main.bicep`](self-hosting.md#azure), or deploy this one with `--parameters minReplicas=1`
  added.
- **Remove**: `az group delete --name versioneer` deletes the server and the database. Packages with `vnr` in
  their pipeline can't release stable versions without a server.

## Troubleshooting

Logs are streamed, not stored, and only while the server is awake:

```powershell
az containerapp logs show --resource-group versioneer --name versioneer --follow
```

- **The deployment fails on the image**: the package is still private, or the tag doesn't exist (step 1).
- **`The database can't be reached yet`**: it is waking up, which takes about a minute.
- **The server starts again and again**, and the log says that the database reached its monthly free amount: it works
  again next month.
- **The deployment fails on `Microsoft.Sql`**: the region has no room for new databases, or another one than your other
  free databases. Delete the resource group, and take another region.
- **`couldn't be reached: the request timed out`**: the server was asleep. Wait a moment and repeat the command, or
  give `--timeout 180`.
- **`No trust policy matches`** in a build: the policy names another repository, workflow file or ref. `vnr trust list`
  shows it. A build promoted by its commit message has the ref of its branch.
