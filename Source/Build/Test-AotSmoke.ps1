<#
.SYNOPSIS
    Smoke-tests the Native AOT binaries: the published server and vnr, end to end.

.DESCRIPTION
    Unit tests run on the JIT, which doesn't show AOT-only failures such as trimmed members or missing
    source-generated JSON types (implementation plan §12). This script runs the published binaries instead:
    it creates a scratch database, starts the server, and uses vnr to create its keys and to number a prerelease from
    git without credentials; it claims a name through the server's API, then applies a trust policy and releases with
    an OIDC token (signed here, by an issuer whose keys the server reads from a file): vnr prepare takes the lease, vnr
    conclude numbers from the release tags and markers of a scratch git repository with a local bare remote, and vnr
    complete turns the marker into the release tag (ADR 0024). At the end it reads the released lease and the audit log
    back through the API. The database is dropped afterwards. Needs PowerShell 7 and git, and psql for PostgreSQL.

    The database server comes from -ConnectionString, VERSIONEER_TEST_POSTGRES, or .local/test-postgres.connstring,
    like the tests; with -Provider sqlserver from VERSIONEER_TEST_SQLSERVER or .local/test-sqlserver.connstring. The
    user must be allowed to create databases.

    With -Iis, the server is the folder Publish-Iis.ps1 made, run by IIS Express (Windows): inside IIS's own process, on
    the JIT, with its settings from App_Data/secrets.

    With -Image, the server runs from that container image instead (Linux, with Docker; the container shares the
    host's network), and the image's health check is run too.

.EXAMPLE
    dotnet publish ./Source/Versioneer.Server -r win-x64 -c Release -o artifacts/publish/server
    dotnet publish ./Source/Versioneer.Cli -r win-x64 -c Release -o artifacts/publish/vnr
    ./Source/Build/Test-AotSmoke.ps1

.EXAMPLE
    docker build -t versioneer:dev .
    ./Source/Build/Test-AotSmoke.ps1 -Image versioneer:dev
#>
[CmdletBinding()]
param(
    # The published server, without extension.
    [string] $Server = 'artifacts/publish/server/versioneer',

    # The published vnr, without extension.
    [string] $Vnr = 'artifacts/publish/vnr/vnr',

    # A container image to run the server from, instead of the published binary.
    [string] $Image,

    # A folder of Publish-Iis.ps1 to run in IIS Express, instead of the published binary.
    [string] $Iis,

    # The database the server runs on.
    [ValidateSet('postgres', 'sqlserver')]
    [string] $Provider = 'postgres',

    # An admin connection string to the database server.
    [string] $ConnectionString,

    # psql, if it isn't on the PATH or in $env:PGBIN.
    [string] $Psql,

    [int] $Port = 5099
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$extension = if ($IsWindows) { '.exe' } else { '' }
$serverExe = if ($Image -or $Iis) { $null } else { (Resolve-Path (Join-Path $root "$Server$extension")).Path }
$vnrExe = (Resolve-Path (Join-Path $root "$Vnr$extension")).Path

$variable = "VERSIONEER_TEST_$($Provider.ToUpperInvariant())"
$file = Join-Path $root ".local/test-$Provider.connstring"
if (-not $ConnectionString) { $ConnectionString = [Environment]::GetEnvironmentVariable($variable) }
if (-not $ConnectionString -and (Test-Path $file)) { $ConnectionString = (Get-Content $file -Raw).Trim() }
if (-not $ConnectionString) { throw "No database server: pass -ConnectionString or set $variable." }
if (-not $Psql -and $Provider -eq 'postgres') {
    $Psql = if ($env:PGBIN) { Join-Path $env:PGBIN "psql$extension" } else { (Get-Command psql -ErrorAction Stop).Source }
}

if ($Provider -eq 'postgres') {
    # psql reads the server and credentials from PG* variables, so the password never appears on a command line.
    $settings = @{}
    foreach ($part in $ConnectionString.Split(';', [StringSplitOptions]::RemoveEmptyEntries)) {
        $name, $value = $part.Split('=', 2)
        $settings[$name.Trim().ToLowerInvariant()] = $value.Trim()
    }
    $env:PGHOST = $settings['host']
    $env:PGPORT = $settings['port'] ?? '5432'
    $env:PGUSER = $settings['username'] ?? $settings['user id'] ?? $settings['user']
    $env:PGPASSWORD = $settings['password']
}

# Runs SQL as the admin, outside the scratch database.
function Invoke-Sql([string] $Sql) {
    if ($Provider -eq 'postgres') {
        & $Psql -d postgres -v ON_ERROR_STOP=1 -q -c $Sql | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "psql failed: $Sql" }
        return
    }
    $connection = [System.Data.SqlClient.SqlConnection]::new($ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $Sql
        $command.ExecuteNonQuery() | Out-Null
    }
    finally { $connection.Dispose() }
}

$database = 'versioneer_smoke_' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$work = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) $database)
$url = "http://127.0.0.1:$Port"
$process = $null
$container = $null

function Invoke-Vnr {
    $output = & $vnrExe @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw "vnr $($args -join ' ') failed ($LASTEXITCODE): $output" }
    ($output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) -join "`n"
}

# A CI job's OIDC token, signed with RS256 like GitHub Actions' (plan §7.1).
$oidcKey = [System.Security.Cryptography.RSA]::Create(2048)
function ConvertTo-Base64Url([byte[]] $Bytes) { [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
function New-IdToken([hashtable] $Claims) {
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $payload = @{ iss = 'https://ci.smoke.test'; aud = $url; iat = $now; nbf = $now; exp = $now + 300; jti = [guid]::NewGuid().ToString('N') } + $Claims
    $unsigned = (ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"RS256","kid":"smoke","typ":"JWT"}'))) + '.' +
        (ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Compress))))
    $signature = $oidcKey.SignData([Text.Encoding]::ASCII.GetBytes($unsigned), [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    "$unsigned.$(ConvertTo-Base64Url $signature)"
}

# A vnr call that must fail; returns what it wrote.
function Invoke-VnrFailing {
    $output = & $vnrExe @args 2>&1
    if ($LASTEXITCODE -eq 0) { throw "vnr $($args -join ' ') succeeded, but should have failed: $output" }
    ($output | ForEach-Object { "$_" }) -join "`n"
}

function Invoke-Git {
    $output = & git -c user.name=smoke -c user.email=smoke@example.com -c commit.gpgsign=false -c tag.gpgsign=false @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed ($LASTEXITCODE): $output" }
    ($output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) -join "`n"
}

# A fresh OIDC token of the smoke repository's main branch for each vnr call: the server exchanges a fixed token once.
function Set-IdToken([string] $RunId) {
    $env:GITHUB_RUN_ID = $RunId
    $env:VERSIONEER_ID_TOKEN = New-IdToken @{
        sub = 'repo:smoke/Smoke.Tool:ref:refs/heads/main'; repository = 'smoke/Smoke.Tool'; repository_id = '42'; repository_owner = 'smoke'
        repository_owner_id = '7'; ref = 'refs/heads/main'; workflow_ref = 'smoke/Smoke.Tool/.github/workflows/ci.yml@refs/heads/main'; run_id = $RunId
    }
}

function Assert-Equal($Actual, $Expected, $What) {
    if ($Actual -ne $Expected) { throw "$What`: expected '$Expected', got '$Actual'." }
    Write-Host "ok  $What = $Actual"
}

try {
    Invoke-Sql "create database $database"
    Push-Location $work

    Invoke-Vnr key generate --out signing | Out-Null
    Invoke-Vnr key generate --out admin | Out-Null
    $rsa = $oidcKey.ExportParameters($false)
    Set-Content oidc-jwks.json "{`"keys`":[{`"kty`":`"RSA`",`"kid`":`"smoke`",`"use`":`"sig`",`"alg`":`"RS256`",`"n`":`"$(ConvertTo-Base64Url $rsa.Modulus)`",`"e`":`"$(ConvertTo-Base64Url $rsa.Exponent)`"}]}"
    # In the environment, so the password never appears on a command line.
    $env:ConnectionStrings__Versioneer = if ($Provider -eq 'sqlserver') { "$ConnectionString;Initial Catalog=$database" } else { "Host=$($env:PGHOST);Port=$($env:PGPORT);Username=$($env:PGUSER);Password=$($env:PGPASSWORD);Database=$database" }
    # In a container, the work folder is mounted at /work.
    $files = if ($Image) { '/work' } else { $work.FullName }
    $serverArguments = @(
        "--urls=$url", "--Versioneer:Database:Provider=$Provider",
        "--Versioneer:Auth:SigningKey=$files/signing.pem", "--Versioneer:Admin:PublicKey=$files/admin.pub",
        '--Versioneer:Oidc:Issuers:0:Name=ci', '--Versioneer:Oidc:Issuers:0:Issuer=https://ci.smoke.test', '--Versioneer:Oidc:Issuers:0:Kind=github',
        "--Versioneer:Oidc:Issuers:0:JwksFile=$files/oidc-jwks.json")
    if ($Image) {
        # The container runs as the current user, who owns the keys (vnr makes private keys readable by their owner only).
        $container = $database
        docker run -d --name $container --network host -e ConnectionStrings__Versioneer --user "$(id -u):$(id -g)" -v "$($work.FullName):/work:ro" $Image @serverArguments | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "docker run $Image failed." }
    }
    elseif ($Iis) {
        # A copy of the site, so its secrets and logs stay in the work folder.
        $site = Join-Path $work 'site'
        Copy-Item -Recurse (Resolve-Path (Join-Path $root $Iis)) $site
        $secrets = New-Item -ItemType Directory (Join-Path $site 'App_Data/secrets')
        foreach ($argument in $serverArguments | Where-Object { $_ -notlike '--urls=*' }) {
            $name, $value = $argument.Substring(2).Split('=', 2)
            Set-Content (Join-Path $secrets $name.Replace(':', '__')) $value
        }
        Set-Content (Join-Path $secrets 'ConnectionStrings__Versioneer') $env:ConnectionStrings__Versioneer
        Set-Content (Join-Path $secrets 'Versioneer__PublicUrl') $url
        Remove-Item Env:ConnectionStrings__Versioneer

        # The bitness of the site decides which IIS Express runs it.
        $header = [IO.File]::ReadAllBytes((Join-Path $site 'versioneer.exe'))
        $is32Bit = [BitConverter]::ToUInt16($header, [BitConverter]::ToInt32($header, 0x3C) + 4) -eq 0x14c
        $iisFolder = Join-Path ($is32Bit ? ${env:ProgramFiles(x86)} : $env:ProgramFiles) 'IIS Express'
        $config = (Get-Content (Join-Path $iisFolder 'config/templates/PersonalWebServer/applicationhost.config') -Raw)
        $config = [xml] $config.Replace('%IIS_SITES_HOME%\WebSite1', $site).Replace(':8080:localhost', "127.0.0.1:${Port}:")
        # The ASP.NET Core Module, which only some installations have in the template already.
        function Set-ConfigElement([string] $Parent, [string] $Element, [hashtable] $Attributes) {
            $parentNode = $config.SelectSingleNode($Parent)
            $node = $parentNode.SelectSingleNode("$Element[@name='$($Attributes.name)']") ?? $parentNode.AppendChild($config.CreateElement($Element))
            foreach ($name in $Attributes.Keys) { $node.SetAttribute($name, $Attributes[$name]) }
        }
        Set-ConfigElement "//sectionGroup[@name='system.webServer']" section @{ name = 'aspNetCore'; overrideModeDefault = 'Allow' }
        Set-ConfigElement '//globalModules' add @{ name = 'AspNetCoreModuleV2'; image = '%IIS_BIN%\Asp.Net Core Module\V2\aspnetcorev2.dll' }
        Set-ConfigElement '//modules' add @{ name = 'AspNetCoreModuleV2'; lockItem = 'true' }
        $config.Save((Join-Path $work 'applicationhost.config'))
        $process = Start-Process (Join-Path $iisFolder 'iisexpress.exe') -PassThru -NoNewWindow -RedirectStandardOutput server.log -RedirectStandardError server.err -ArgumentList "/config:$work\applicationhost.config", '/site:WebSite1', '/trace:error', '/systray:false'
    }
    else {
        $process = Start-Process $serverExe -PassThru -NoNewWindow -RedirectStandardOutput server.log -RedirectStandardError server.err -ArgumentList $serverArguments
    }

    $ready = $false
    foreach ($attempt in 1..60) {
        try { Invoke-RestMethod "$url/health/ready" -TimeoutSec 2 | Out-Null; $ready = $true; break } catch { Start-Sleep -Milliseconds 500 }
        if ($process -and $process.HasExited) { break }
    }
    if (-not $ready) {
        $log = if ($Image) { docker logs $container 2>&1 | Out-String } else { Get-Content server.log, server.err -Raw -ErrorAction SilentlyContinue }
        throw "The server didn't start: $log"
    }
    Write-Host "ok  server ready at $url"
    if ($Image) {
        docker exec $container /app/versioneer --health-check "$url/health/ready"
        Assert-Equal $LASTEXITCODE 0 'the image health check'
    }

    if ($Iis) {
        # The host's Let's Encrypt client puts a file here to renew the certificate; the server must not answer instead.
        $challenge = New-Item -ItemType Directory (Join-Path $site '.well-known/acme-challenge')
        Set-Content (Join-Path $challenge 'probe.txt') 'from the file'
        $answer = Invoke-WebRequest "$url/.well-known/acme-challenge/probe.txt" -SkipHttpErrorCheck
        Assert-Equal "$($answer.StatusCode) $("$($answer.Content)".Trim())" '200 from the file' 'the certificate challenge'
        Assert-Equal (Invoke-WebRequest "$url/App_Data/secrets/Versioneer__Auth__SigningKey" -SkipHttpErrorCheck).StatusCode 404 'the secret files'
    }

    $admin = @('--server', $url, '--key-id', 'admin', '--private-key', (Join-Path $work 'admin.pem'))
    $headers = @{ Authorization = "Bearer $(Invoke-Vnr token @admin)" }
    Invoke-RestMethod "$url/v1/accounts" -Method Post -Headers $headers -ContentType application/json -Body '{"name":"smoke","kind":"organization"}' | Out-Null

    # The endpoints vnr doesn't call: their JSON types are source-generated, so they are read once here.
    Assert-Equal (Invoke-RestMethod "$url/v1/info").name 'Versioneer' 'the server information'
    Assert-Equal (Invoke-RestMethod "$url/v1/oidc/issuers")[0].name 'ci' 'the OIDC issuers'
    $claim = Invoke-RestMethod "$url/v1/accounts/smoke/claims" -Method Post -Headers $headers -ContentType application/json -Body '{"pattern":"semver/smoke-*"}'
    Assert-Equal $claim.pattern 'semver/smoke-*' 'a claim'
    Assert-Equal (Invoke-RestMethod "$url/v1/accounts/smoke/claims" -Headers $headers)[0].pattern 'semver/smoke-*' 'the claims'
    Assert-Equal ((Invoke-Vnr account list @admin) -match '(?m)^smoke\b') $true 'account list'

    # The version store is git (ADR 0024): a repository whose origin is a local bare remote, away from the machine's
    # git configuration.
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:GIT_CONFIG_GLOBAL = Join-Path $work 'empty.gitconfig'
    Set-Content $env:GIT_CONFIG_GLOBAL ''
    $env:GIT_TERMINAL_PROMPT = '0'
    Invoke-Git init -q --bare -b main remote.git | Out-Null
    Invoke-Git init -q -b main repo | Out-Null
    Set-Location repo
    Invoke-Git remote add origin (Join-Path $work 'remote.git') | Out-Null
    Set-Content versioneer.yml @"
server: $url
package: nuget/Smoke.Tool
scheme: three-part
stages:
  production: { match: "refs/heads/main" }
  development: { match: "refs/heads/feature/(?<Postfix>.+)", prerelease: "u{DateTime}-{Stage}-{Postfix}" }
write: [Directory.Build.props]
"@
    Set-Content Directory.Build.props "<Project>`n  <PropertyGroup>`n    <Version>0.0.0</Version>`n  </PropertyGroup>`n</Project>"
    Invoke-Git add versioneer.yml | Out-Null
    Invoke-Git commit -q -m first | Out-Null
    $env:GITHUB_ACTIONS = 'true'

    # Prereleases are numbered from git, without the server or credentials.
    $env:GITHUB_RUN_ID = 'smoke-1'
    $env:GITHUB_REF = 'refs/heads/feature/aot'
    Invoke-Vnr conclude --lease none --base 1.4 -o '>|version={Version}{NL}' --output-file outputs.txt | Out-Null
    Assert-Equal ((Get-Content outputs.txt -Raw).Trim() -match '^version=1\.4\.0-u\d{8}-\d{6}-development-aot$') $true 'prerelease (output file)'
    Assert-Equal ((Select-String -Path Directory.Build.props -Pattern '<Version>(.*)</Version>').Matches[0].Groups[1].Value -match '^1\.4\.0-u') $true 'Directory.Build.props'
    Assert-Equal ((Invoke-Vnr conclude --lease none --base 1.4 --ref refs/heads/feature/other) -match '^1\.4\.0-u\d{8}-\d{6}-development-other$') $true 'prerelease of another ref'

    # The lease of a stable build needs a workload identity; prepare takes a key from the environment only.
    $env:GITHUB_REF = 'refs/heads/main'
    $env:VERSIONEER_KEY_ID = 'admin'
    $env:VERSIONEER_PRIVATE_KEY = Join-Path $work 'admin.pem'
    Assert-Equal ((Invoke-VnrFailing prepare) -match 'LeaseRequiresWorkload') $true 'the admin key takes no lease'
    Remove-Item Env:VERSIONEER_KEY_ID, Env:VERSIONEER_PRIVATE_KEY

    Set-Content trust.yml @"
account: smoke
package: nuget/Smoke*
policies:
  - name: ci
    issuer: ci
    match: { repository: smoke/Smoke.Tool, ref: refs/heads/main, workflow: .github/workflows/ci.yml }
    allow: [stable, prerelease, bump]
"@
    Assert-Equal ((Invoke-Vnr trust apply -f trust.yml --no-resolve @admin) -match 'allow stable,prerelease,bump') $true 'trust apply'

    # A workload identity: vnr prepare takes the lease, vnr conclude numbers and reserves the marker, vnr complete tags.
    $env:RUNNER_TEMP = $work.FullName
    Set-IdToken 'smoke-2'
    $lease = Invoke-Vnr prepare -o '{Lease}'
    Assert-Equal ($lease -match '^[0-9a-f]{8}-') $true 'prepare takes the lease with an OIDC token'
    Set-IdToken 'smoke-2'
    Assert-Equal (Invoke-Vnr conclude --lease $lease --base 1.4) '1.4.0' 'conclude under the lease'
    $released = Invoke-RestMethod "$url/v1/packages/nuget/Smoke.Tool/leases/$lease" -Headers $headers
    Assert-Equal "$($released.state) $($released.endReason)" 'ended released' 'the lease after conclude'
    Assert-Equal (Invoke-RestMethod "$url/v1/audit?target=nuget/Smoke.Tool" -Headers $headers)[0].action 'package.created' 'the audit log'
    Assert-Equal ((Invoke-Git -C (Join-Path $work 'remote.git') for-each-ref --format='%(refname)' refs/versioneer/pending/) -match 'refs/versioneer/pending/v\.1\.4\.0') $true 'the pending marker'
    Invoke-Vnr complete --version 1.4.0 --publish-outcome success | Out-Null
    Assert-Equal ((Invoke-Git -C (Join-Path $work 'remote.git') tag --list) -match '^v\.1\.4\.0$') $true 'complete tags the release'
    Invoke-Git commit -q --allow-empty -m 'second' | Out-Null
    Set-IdToken 'smoke-3'
    $lease = Invoke-Vnr prepare -o '{Lease}'
    Set-IdToken 'smoke-3'
    Assert-Equal (Invoke-Vnr conclude --lease $lease --bump major) '2.0.0' 'conclude with a major bump from the release tag'
    Assert-Equal ((Invoke-Vnr trust list --account smoke @admin) -match 'pinned smoke=7 smoke/smoke.tool=42') $true 'trust list (pinned on first use)'
    Remove-Item Env:VERSIONEER_ID_TOKEN
    Write-Host "AOT smoke test passed ($Provider$($Iis ? ", in IIS Express, $($is32Bit ? 32 : 64) bits" : $null))."
}
catch {
    # In GitHub Actions, an annotation shows the failure (and the server's log) without opening the job's log.
    if ($env:GITHUB_ACTIONS -eq 'true') {
        $log = if ($container) { docker logs --tail 40 $container 2>&1 | Out-String } elseif (Test-Path server.log) { Get-Content server.log, server.err -Tail 40 -ErrorAction SilentlyContinue | Out-String } else { '' }
        $text = "$($_.Exception.Message)`n--- server log ---`n$log"
        Write-Host "::error title=AOT smoke test::$($text.Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A'))"
    }
    throw
}
finally {
    Pop-Location -ErrorAction SilentlyContinue
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force; $process.WaitForExit() }
    if ($container) { docker rm -f $container 2>&1 | Out-Null }
    # vnr prepare starts lease keepers (vnr lease keep, detached); they would keep renewing for 2 minutes after the
    # server stops, and hold their logs in the work folder.
    Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $vnrExe } | Stop-Process -Force -ErrorAction SilentlyContinue
    foreach ($name in 'VERSIONEER_KEY_ID', 'VERSIONEER_PRIVATE_KEY', 'VERSIONEER_ID_TOKEN', 'GITHUB_ACTIONS', 'GITHUB_REF', 'GITHUB_RUN_ID', 'RUNNER_TEMP', 'GIT_CONFIG_NOSYSTEM', 'GIT_CONFIG_GLOBAL', 'GIT_TERMINAL_PROMPT') {
        Remove-Item "Env:$name" -ErrorAction SilentlyContinue
    }
    try {
        if ($Provider -eq 'postgres') { Invoke-Sql "drop database if exists $database with (force)" }
        else { Invoke-Sql "if db_id('$database') is not null begin alter database $database set single_user with rollback immediate; drop database $database end" }
    }
    catch { Write-Warning "The database $database wasn't dropped: $_" }
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
    Remove-Item Env:PGPASSWORD, Env:ConnectionStrings__Versioneer -ErrorAction SilentlyContinue
}
