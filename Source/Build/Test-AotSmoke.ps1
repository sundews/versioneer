<#
.SYNOPSIS
    Smoke-tests the Native AOT binaries: the published server and vnr, end to end.

.DESCRIPTION
    Unit tests run on the JIT, which doesn't show AOT-only failures such as trimmed members or missing
    source-generated JSON types (implementation plan §12). This script runs the published binaries instead:
    it creates a scratch database, starts the server, and uses vnr to create keys, add a deploy key, and get,
    record and look up versions, then applies a trust policy and gets a version with an OIDC token (signed here, by an
    issuer whose keys the server reads from a file), and imports from an npm feed, read by vnr and by the server (a
    small registry on a loopback port, served by this script). The database is dropped afterwards. Needs PowerShell 7
    and psql.

    The PostgreSQL server comes from -ConnectionString, VERSIONEER_TEST_POSTGRES, or .local/test-postgres.connstring,
    like the tests. The user must be allowed to create databases.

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

    # An admin connection string to PostgreSQL.
    [string] $ConnectionString,

    # psql, if it isn't on the PATH or in $env:PGBIN.
    [string] $Psql,

    [int] $Port = 5099
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$extension = if ($IsWindows) { '.exe' } else { '' }
$serverExe = if ($Image) { $null } else { (Resolve-Path (Join-Path $root "$Server$extension")).Path }
$vnrExe = (Resolve-Path (Join-Path $root "$Vnr$extension")).Path

if (-not $ConnectionString) { $ConnectionString = $env:VERSIONEER_TEST_POSTGRES }
if (-not $ConnectionString -and (Test-Path (Join-Path $root '.local/test-postgres.connstring'))) {
    $ConnectionString = (Get-Content (Join-Path $root '.local/test-postgres.connstring') -Raw).Trim()
}
if (-not $ConnectionString) { throw 'No PostgreSQL: pass -ConnectionString or set VERSIONEER_TEST_POSTGRES.' }
if (-not $Psql) {
    $Psql = if ($env:PGBIN) { Join-Path $env:PGBIN "psql$extension" } else { (Get-Command psql -ErrorAction Stop).Source }
}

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

$database = 'versioneer_smoke_' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$work = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) $database)
$url = "http://127.0.0.1:$Port"
$process = $null
$container = $null
$registry = $null
$registryPort = $Port - 1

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

function Assert-Equal($Actual, $Expected, $What) {
    if ($Actual -ne $Expected) { throw "$What`: expected '$Expected', got '$Actual'." }
    Write-Host "ok  $What = $Actual"
}

try {
    & $Psql -d postgres -v ON_ERROR_STOP=1 -q -c "create database $database" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Creating the scratch database failed.' }
    Push-Location $work

    Invoke-Vnr deploy-key generate --out signing | Out-Null
    Invoke-Vnr deploy-key generate --out admin | Out-Null
    $rsa = $oidcKey.ExportParameters($false)
    Set-Content oidc-jwks.json "{`"keys`":[{`"kty`":`"RSA`",`"kid`":`"smoke`",`"use`":`"sig`",`"alg`":`"RS256`",`"n`":`"$(ConvertTo-Base64Url $rsa.Modulus)`",`"e`":`"$(ConvertTo-Base64Url $rsa.Exponent)`"}]}"
    $serverConnection = "Host=$($env:PGHOST);Port=$($env:PGPORT);Username=$($env:PGUSER);Password=$($env:PGPASSWORD);Database=$database"
    # In a container, the work folder is mounted at /work.
    $files = if ($Image) { '/work' } else { $work.FullName }
    $serverArguments = @(
        "--urls=$url", "--ConnectionStrings:Versioneer=$serverConnection",
        "--Versioneer:Auth:SigningKey=$files/signing.pem", "--Versioneer:Admin:PublicKey=$files/admin.pub",
        '--Versioneer:Oidc:Issuers:0:Name=ci', '--Versioneer:Oidc:Issuers:0:Issuer=https://ci.smoke.test', '--Versioneer:Oidc:Issuers:0:Kind=github',
        "--Versioneer:Oidc:Issuers:0:JwksFile=$files/oidc-jwks.json",
        '--Versioneer:Feeds:AllowedHosts:0=127.0.0.1', '--Versioneer:Feeds:AllowPrivateAddresses=true',
        "--Versioneer:Feeds:CredentialKey=$([Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))")
    if ($Image) {
        # The container runs as the current user, who owns the keys (vnr makes private keys readable by their owner only).
        $container = $database
        docker run -d --name $container --network host --user "$(id -u):$(id -g)" -v "$($work.FullName):/work:ro" $Image @serverArguments | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "docker run $Image failed." }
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

    $admin = @('--server', $url, '--key-id', 'admin', '--private-key', 'admin.pem')
    $token = Invoke-Vnr token @admin
    Invoke-RestMethod "$url/v1/accounts" -Method Post -Headers @{ Authorization = "Bearer $token" } -ContentType application/json -Body '{"name":"smoke","kind":"organization"}' | Out-Null
    Invoke-Vnr deploy-key generate --out ci | Out-Null
    $keyId = Invoke-Vnr deploy-key add --account smoke --name ci --public-key ci.pub --expires 30d @admin 'nuget/Smoke*'
    Assert-Equal ($keyId -match '^dk_') $true 'deploy key ID'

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
    $env:VERSIONEER_KEY_ID = $keyId
    $env:VERSIONEER_PRIVATE_KEY = Join-Path $work 'ci.pem'
    $env:GITHUB_ACTIONS = 'true'
    $env:GITHUB_REF = 'refs/heads/main'

    $env:GITHUB_RUN_ID = 'smoke-1'
    Invoke-Vnr next --base 1.4 -o '>|version={Version}{NL}' --output-file outputs.txt | Out-Null
    Assert-Equal (Get-Content outputs.txt -Raw).Trim() 'version=1.4.0' 'next (output file)'
    Assert-Equal (Invoke-Vnr next) '1.4.0' 'next, re-run of the same CI run'
    $env:GITHUB_RUN_ID = 'smoke-2'
    Assert-Equal (Invoke-Vnr next --bump minor) '1.5.0' 'next with a minor bump'
    Assert-Equal ((Select-String -Path Directory.Build.props -Pattern '<Version>(.*)</Version>').Matches[0].Groups[1].Value) '1.5.0' 'Directory.Build.props'
    $env:GITHUB_RUN_ID = 'smoke-3'
    $env:GITHUB_REF = 'refs/heads/feature/aot'
    Assert-Equal ((Invoke-Vnr next) -match '^1\.5\.1-u\d{8}-\d{6}-development-aot$') $true 'prerelease'
    $env:GITHUB_RUN_ID = 'smoke-4'
    Assert-Equal (Invoke-Vnr record 1.5.7) '1.5.7' 'record'
    Assert-Equal (Invoke-Vnr latest) '1.5.7' 'latest'
    Assert-Equal ((Invoke-Vnr status 1.4.0) -match '^nuget/Smoke.Tool 1.4.0: allocated') $true 'status'
    Set-Content versions.txt "0.9.0`n1.0.0"
    Remove-Item Env:VERSIONEER_KEY_ID, Env:VERSIONEER_PRIVATE_KEY
    Assert-Equal ((Invoke-Vnr import --from file:versions.txt @admin) -match 'imported 2') $true 'import'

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
    $env:GITHUB_REF = 'refs/heads/main'
    $env:GITHUB_RUN_ID = 'smoke-5'
    $env:VERSIONEER_ID_TOKEN = New-IdToken @{
        sub = 'repo:smoke/Smoke.Tool:ref:refs/heads/main'; repository = 'smoke/Smoke.Tool'; repository_id = '42'; repository_owner = 'smoke'
        repository_owner_id = '7'; ref = 'refs/heads/main'; workflow_ref = 'smoke/Smoke.Tool/.github/workflows/ci.yml@refs/heads/main'; run_id = 'smoke-5'
    }
    Assert-Equal (Invoke-Vnr next --bump major) '2.0.0' 'next with an OIDC token'
    Assert-Equal ((Invoke-Vnr trust list --account smoke @admin) -match 'pinned smoke=7 smoke/smoke.tool=42') $true 'trust list (pinned on first use)'

    # An npm registry with one package: 1.0.0 and 1.1.0 published, 1.0.1 unpublished (only in 'time').
    $packument = '{"name":"smoke-tool","dist-tags":{"latest":"1.1.0"},"versions":{"1.0.0":{"name":"smoke-tool","version":"1.0.0"},"1.1.0":{"name":"smoke-tool","version":"1.1.0"}},' +
        '"time":{"created":"2026-01-01T00:00:00.000Z","modified":"2026-02-01T00:00:00.000Z","1.0.0":"2026-01-01T00:00:00.000Z","1.0.1":"2026-01-02T00:00:00.000Z","1.1.0":"2026-02-01T00:00:00.000Z"}}'
    $registry = Start-ThreadJob -ArgumentList $registryPort, $packument -ScriptBlock {
        param($port, $body)
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $port)
        $listener.Start()
        try {
            while ($true) {
                # Polled, not a blocking accept, so Stop-Job can end the job between connections.
                if (-not $listener.Pending()) { Start-Sleep -Milliseconds 50; continue }
                $client = $listener.AcceptTcpClient()
                try {
                    $stream = $client.GetStream()
                    $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::ASCII, $false, 1024, $true)
                    $request = $reader.ReadLine()
                    $authorization = $null
                    while ($true) {
                        $line = $reader.ReadLine()
                        if ([string]::IsNullOrEmpty($line)) { break }
                        if ($line -like 'Authorization:*') { $authorization = $line.Substring('Authorization:'.Length).Trim() }
                    }
                    # /smoke-tool is public; /private-tool needs the bearer token, like a private registry.
                    $path = ($request -split ' ')[1]
                    $found = $path -eq '/smoke-tool' -or ($path -eq '/private-tool' -and $authorization -eq 'Bearer smoke-feed-token')
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($(if ($found) { $body } else { '{}' }))
                    $status = if ($found) { '200 OK' } elseif ($path -eq '/private-tool') { '401 Unauthorized' } else { '404 Not Found' }
                    $head = [System.Text.Encoding]::ASCII.GetBytes("HTTP/1.1 $status`r`nContent-Type: application/json`r`nContent-Length: $($bytes.Length)`r`nConnection: close`r`n`r`n")
                    $stream.Write($head, 0, $head.Length)
                    $stream.Write($bytes, 0, $bytes.Length)
                    $stream.Flush()
                }
                catch { }
                finally { $client.Close() }
            }
        }
        finally { $listener.Stop() }
    }
    # The job starts listening a moment later; wait for the port (and fail with the job's error if it stopped).
    $listening = $false
    foreach ($attempt in 1..100) {
        if ($registry.State -in 'Failed', 'Completed', 'Stopped') { throw "The npm registry job stopped: $(Receive-Job $registry 2>&1 | Out-String)" }
        $probe = [System.Net.Sockets.TcpClient]::new()
        try { $probe.Connect([System.Net.IPAddress]::Loopback, $registryPort); $listening = $true; break } catch { Start-Sleep -Milliseconds 100 } finally { $probe.Dispose() }
    }
    if (-not $listening) { throw "The npm registry didn't start listening on port $registryPort." }
    $feed = "npm:http://127.0.0.1:$registryPort/"
    Assert-Equal ((Invoke-Vnr import -p semver/smoke-tool --from $feed @admin) -match 'imported 3, already known 0') $true 'import from an npm feed, read by vnr'
    Assert-Equal ((Invoke-Vnr import -p semver/smoke-fetched --from $feed --name smoke-tool --fetch-on-server @admin) -match 'imported 3, already known 0') $true 'import from an npm feed, fetched by the server'
    Assert-Equal ((Invoke-Vnr import -p semver/smoke-tool --from $feed --dry-run) -match '1\.0\.1 \(unpublished\)') $true 'dry run with states'
    Invoke-Vnr feeds add -p semver/smoke-tool --from $feed @admin | Out-Null
    Assert-Equal ((Invoke-Vnr feeds list -p semver/smoke-tool @admin) -match "npm:http://127\.0\.0\.1:$registryPort/  all stages") $true 'feeds list'
    Assert-Equal ((Invoke-Vnr feeds sync -p semver/smoke-tool @admin) -match 'found, 3 version\(s\), 0 new') $true 'feeds sync'

    # A private feed: vnr reads it with VERSIONEER_FEED_TOKEN, the server with a stored, encrypted credential.
    $env:VERSIONEER_FEED_TOKEN = 'smoke-feed-token'
    Assert-Equal ((Invoke-Vnr import -p semver/smoke-private --from $feed --name private-tool @admin) -match 'imported 3, already known 0') $true 'import from a private feed with VERSIONEER_FEED_TOKEN'
    Remove-Item Env:VERSIONEER_FEED_TOKEN
    $env:VERSIONEER_FEED_SECRET = 'smoke-feed-token'
    Invoke-Vnr feed-credentials set --prefix "http://127.0.0.1:$registryPort/" --scheme bearer @admin | Out-Null
    Remove-Item Env:VERSIONEER_FEED_SECRET
    Assert-Equal ((Invoke-Vnr feed-credentials list @admin) -match "http://127\.0\.0\.1:$registryPort/\s+bearer") $true 'feed-credentials list'
    Assert-Equal ((Invoke-Vnr import -p semver/smoke-private-fetched --from $feed --name private-tool --fetch-on-server @admin) -match 'imported 3, already known 0') $true 'import from a private feed, fetched by the server with its credential'
    Write-Host 'AOT smoke test passed.'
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
    foreach ($name in 'VERSIONEER_KEY_ID', 'VERSIONEER_PRIVATE_KEY', 'VERSIONEER_ID_TOKEN', 'VERSIONEER_FEED_TOKEN', 'VERSIONEER_FEED_SECRET', 'GITHUB_ACTIONS', 'GITHUB_REF', 'GITHUB_RUN_ID') {
        Remove-Item "Env:$name" -ErrorAction SilentlyContinue
    }
    & $Psql -d postgres -q -c "drop database if exists $database with (force)" 2>&1 | Out-Null
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
    if ($registry) { Remove-Job $registry -Force -ErrorAction SilentlyContinue }
}
