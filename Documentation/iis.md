# Versioneer on a Windows web host (IIS)

A shared Windows host with SQL Server is enough for Versioneer: you upload a folder, and IIS runs it. Nothing has to be
installed on the host, not even .NET: the folder has its own copy.

**The host must have** SQL Server 2019 or later (PostgreSQL 16 or later works too), IIS with the ASP.NET Core Module
(every host with .NET Core has it), HTTPS with a valid certificate, and outgoing HTTPS, since the server fetches GitHub's
signing keys. It must let `PUT` and `DELETE` requests through. Stopping an idle application is fine: the server keeps no
state, and starts again with the next request.

**What it uses**, measured in IIS Express: about 80 MB of memory, 120 MB of disk, 2 seconds to start. The database is
3 MB when empty and grows by 0.6 MB per 1,000 stable releases; what is older than 90 days is deleted.

- [1. Publish](#1-publish)
- [2. Add the settings](#2-add-the-settings)
- [3. Upload](#3-upload)
- [4. Check](#4-check)
- [5. Account, trust policy and GitHub](#5-account-trust-policy-and-github)
- [Updating](#updating)
- [Deploying from GitHub](#deploying-from-github)
- [Troubleshooting](#troubleshooting)
- [Trying a host first](#trying-a-host-first)

The commands are PowerShell 7, from the checkout's root, with the .NET 11 SDK.

## 1. Publish

```powershell
./Source/Build/Publish-Iis.ps1
```

This makes `artifacts/publish/iis` for a 32-bit application pool, which many shared hosts use. For a 64-bit one, add
`-Runtime win-x64`; the wrong one shows as error 500.32.

## 2. Add the settings

Every file in `App_Data/secrets` below the site is a setting: its name is the key, with `__` for `:`, and its contents
are the value. IIS never serves `App_Data`. Keep the originals in a folder of your own:

```powershell
dotnet publish Source/Versioneer.Cli -c Release -r win-x64 -p:PublishAot=false -o artifacts/publish/vnr
Set-Alias vnr (Resolve-Path artifacts/publish/vnr/vnr.exe)
$keys = New-Item -ItemType Directory -Force "$HOME/versioneer-keys"
vnr key generate --out "$keys/signing"
vnr key generate --out "$keys/admin"

$url = 'https://versioneer.example.com'
$settings = New-Item -ItemType Directory -Force "$keys/settings"
Copy-Item "$keys/signing.pem" "$settings/Versioneer__Auth__SigningKey"
Copy-Item "$keys/admin.pub" "$settings/Versioneer__Admin__PublicKey"
Set-Content "$settings/Versioneer__PublicUrl" $url
Set-Content "$settings/Versioneer__Database__Provider" 'sqlserver'
Set-Content "$settings/Versioneer__Oidc__Issuers__0__Name" 'github'
Set-Content "$settings/Versioneer__Oidc__Issuers__0__Issuer" 'https://token.actions.githubusercontent.com'
Set-Content "$settings/Versioneer__Oidc__Issuers__0__Kind" 'github'
Set-Content "$settings/ConnectionStrings__Versioneer" 'Server=<server>;Database=<database>;User ID=<user>;Password=<password>;Encrypt=True;Max Pool Size=10'
Copy-Item -Recurse "$settings" artifacts/publish/iis/App_Data/secrets
```

Create the database in the host's panel, and take the server, database and user from there. The server creates its tables
when it starts, so the user must be allowed to. If the host's SQL Server has no valid certificate, add
`TrustServerCertificate=True`: the connection is still encrypted, but nobody checks who answers.

`admin.pem` stays with you; it signs your admin commands. Back up the folder.

## 3. Upload

Upload the contents of `artifacts/publish/iis` into the site's root folder (often `httpdocs` or `wwwroot`), with FTPS or
SFTP, since it has your keys in it. Switch on HTTPS for the site, and the redirect from HTTP to HTTPS.

A free certificate from Let's Encrypt renews itself with a file in `.well-known/acme-challenge`. The site's `web.config`
leaves that path to IIS, so keep that part if you change the file.

If the host's panel can load the user profile for the application pool (in Plesk: **Load user profile**), switch it on:
Windows may need it to read the signing key.

## 4. Check

```powershell
Invoke-RestMethod "$url/v1/info"                                    # the server runs
(Invoke-WebRequest "$url/health/ready").StatusCode                  # 200: the database answers
(Invoke-WebRequest "$url/v1/accounts/x/trust-policies" -Method Put -Body '{}' -ContentType application/json -SkipHttpErrorCheck).Content
(Invoke-WebRequest "$url/v1/packages/nuget/X/leases/00000000-0000-0000-0000-000000000000" -Method Delete -SkipHttpErrorCheck).Content
(Invoke-WebRequest "$url/App_Data/secrets/Versioneer__Auth__SigningKey" -SkipHttpErrorCheck).StatusCode   # 404, never 200
```

The `PUT` and the `DELETE` must answer with Versioneer's own words, JSON with `"code":"Unauthorized"`: the server refused
them for lack of a token. A page in HTML or an empty answer comes from the host, which doesn't let them through, even if
its status is 401 too.

## 5. Account, trust policy and GitHub

```powershell
$env:VERSIONEER_SERVER = $url
$admin = @('--key-id', 'admin', '--private-key', "$keys/admin.pem", '--timeout', '60')
vnr account create sundews @admin
vnr trust apply -f ../Sundew.Reactive/.github/versioneer-trust.yml @admin
```

Then add the Actions variable `VERSIONEER_SERVER` with the address in GitHub, as in
[the guide for Azure](azure-free.md#5-tell-github).

## Updating

Publish again. The running server locks its files, so upload a file `app_offline.htm` (empty will do) into the site's
root first, which stops it, then the new files without `App_Data`, and delete `app_offline.htm`. If you changed
`web.config` for the host, leave it out too. The database is migrated when the server starts; migrations only go forward.

After a change of only a setting, `app_offline.htm` up and down again makes the server read it.

## Deploying from GitHub

After the first upload by hand, a script does the update, over FTP with TLS:

```powershell
$env:DEPLOY_FTP_USERNAME = '<user>'; $env:DEPLOY_FTP_PASSWORD = '<password>'
./Source/Build/Deploy-Ftp.ps1 -Folder artifacts/publish/iis -Server <ftp server> -Url $url
```

It finds the site in `httpdocs` or the login's own folder (or `-SiteFolder`), uploads only what changed since the last
time, and leaves `App_Data` alone, except for its own list of files, `App_Data/deployed.json`. Add `-Full` after you
changed files by hand, and `-Version` to check that the site runs it. It replaces `web.config` too: make changes for the host in `Deployment/iis/web.config`.

When the host refuses a few files, because something still uses them, the script skips those that are the same there
already, and renames the others to `*.old` to make room; the next deployment deletes these. If a file is refused after
that too, the error names it with the server's reason, and the site stays stopped until a deployment succeeds.

This repository's workflow deploys https://versioneer.net that way ([ADR 0028](adr/0028-releasing-and-deploying.md)). It
needs the Actions secrets `DEPLOY_FTP_USERNAME` and `DEPLOY_FTP_PASSWORD`, and, only if the site is in another folder,
the variable `DEPLOY_FTP_FOLDER`.

## Troubleshooting

| Error | Why |
|---|---|
| 500.32 | The site is for 32 bits and the application pool for 64, or the other way round (step 1) |
| 500.30 | The server didn't start: a setting is missing or wrong. Set `stdoutLogEnabled` to `true` in `web.config`, load a page, and read the log in `App_Data`; then set it back. The site needs the right to write there for that (in Plesk: File Manager, **Change Permissions**) |
| 503 with `DatabaseUnavailable` | The server runs and tries the database every 5 seconds. It is down, or the connection string is wrong; the log above says why |
| 500.19, or a plain 500 page | The host locks a part of `web.config` (from outside, IIS hides the `.19`). Remove the `<modules>` block, then `<remove name="WebDAV" />` too, and check `PUT` and `DELETE` again. If neither helps, ask the host whether it locks `<handlers>` |
| 405, or a 401 that isn't Versioneer's, on `PUT` or `DELETE` | WebDAV is on for the site: switch it off in the host's panel or ask the host |

## Trying a host first

Before buying for years, use the host's trial for steps 1 to 5, and one release of a package that nobody depends on.
Ask the host what it can't show: the size limit of the database and whether its log counts, and how it handles a
database that is full.
