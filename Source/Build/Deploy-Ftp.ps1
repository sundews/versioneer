<#
.SYNOPSIS
    Deploys the server to a Windows web host over encrypted FTP (Documentation/iis.md, "Deploying from GitHub").

.DESCRIPTION
    Uploads the folder Publish-Iis.ps1 made into the site's folder. App_Data, with the site's settings and keys, is left
    alone, except for App_Data/deployed.json: the hashes of the deployed files, so the next deployment only uploads what
    changed and removes what is gone. While files change, app_offline.htm stops the server; clients get 503 and retry.

    The site must be there already: the script looks for its web.config before it changes anything.

    The login comes from the environment variables DEPLOY_FTP_USERNAME and DEPLOY_FTP_PASSWORD.

.EXAMPLE
    ./Source/Build/Deploy-Ftp.ps1 -Folder artifacts/publish/iis -Server ftp.example.com -Url https://versioneer.example.com -Version 0.1.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Folder,

    # The FTP server, with a port if it isn't 21. It must have a valid certificate.
    [Parameter(Mandatory)] [string] $Server,

    # The site's folder as the FTP login sees it. Empty tries httpdocs (Plesk), and then the login's own folder.
    [string] $SiteFolder,

    # The site's address and the deployed version, to check that it runs afterwards.
    [string] $Url,
    [string] $Version,

    # The commit that is deployed: does nothing when the site already runs a commit that came after it.
    [string] $SkipIfNewerThan,

    # Uploads every file, also those the last deployment had.
    [switch] $Full,

    # How long to go on without progress while the stopped server holds its files, and to wait for the new one to run.
    [int] $TimeoutSeconds = 240,

    # A certificate authority to trust, for tests.
    [string] $CaCertificate
)

$ErrorActionPreference = 'Stop'
# Windows' own curl: another one on the PATH may use OpenSSL, which is strict about how IIS ends FTP data connections.
$curl = $IsWindows ? "$env:SystemRoot\System32\curl.exe" : (Get-Command curl -CommandType Application)[0].Source
$manifestPath = 'App_Data/deployed.json'
foreach ($name in 'DEPLOY_FTP_USERNAME', 'DEPLOY_FTP_PASSWORD') {
    if (-not [Environment]::GetEnvironmentVariable($name)) { throw "$name isn't set: add it to the repository's Actions secrets." }
}

function ConvertTo-CurlValue([string] $Value) { '"' + $Value.Replace('\', '\\').Replace('"', '\"') + '"' }

# Runs curl with options in its config format on stdin, so the password is never on a command line.
function Invoke-Curl([string[]] $Options) {
    $config = @(
        'silent', 'show-error', 'globoff', 'ssl-reqd', 'connect-timeout = 30'
        "user = $(ConvertTo-CurlValue "${env:DEPLOY_FTP_USERNAME}:${env:DEPLOY_FTP_PASSWORD}")"
        if ($CaCertificate) { "cacert = $(ConvertTo-CurlValue $CaCertificate)" }
    ) + $Options
    $PSNativeCommandUseErrorActionPreference = $false
    $output = ($config -join "`n") | & $curl --disable --config - 2>&1
    [pscustomobject]@{
        ExitCode = $LASTEXITCODE
        Output = @($output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
        Errors = @($output | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" } | Select-Object -Unique)
    }
}

function Join-RemotePath([string] $Root, [string] $Path) { ("$Root/$Path").Trim('/') }
function Get-RemoteUrl([string] $Path) { "ftp://$Server/" + (($Path.Split('/') | ForEach-Object { [uri]::EscapeDataString($_) }) -join '/') }

# Downloads a file; $null when it isn't there.
function Get-RemoteFile([string] $Path) {
    $file = New-TemporaryFile
    try {
        foreach ($attempt in 1..4) {
            $result = Invoke-Curl "url = $(ConvertTo-CurlValue (Get-RemoteUrl $Path))", "output = $(ConvertTo-CurlValue $file.FullName)"
            if ($result.ExitCode -eq 0) { return "$(Get-Content -LiteralPath $file -Raw)" }
            # 9: no such folder, 78: no such file (19 from some servers)
            if ($result.ExitCode -in 9, 19, 78) { return $null }
            if ($result.ExitCode -eq 67) { throw "$Server refuses the login: check DEPLOY_FTP_USERNAME and DEPLOY_FTP_PASSWORD." }
            if ($result.ExitCode -eq 60) { break } # the certificate
            Start-Sleep -Seconds 3
        }
        throw "$Path can't be read from ${Server}: $($result.Errors -join ' ')"
    }
    finally { Remove-Item -LiteralPath $file }
}

# Uploads files, @{ Local; Remote }, and returns those that failed. $script:touched is set unless every failure was one
# before the transfer (7 no connection, 9 no folder, 25 refused, 67 login): a broken transfer may have damaged a file.
function Send-Files([object[]] $Files) {
    $options = @('parallel', 'parallel-max = 4', 'ftp-create-dirs', 'write-out = "%{urlnum} %{exitcode}\n"')
    foreach ($file in $Files) {
        $options += "upload-file = $(ConvertTo-CurlValue $file.Local)"
        $options += "url = $(ConvertTo-CurlValue (Get-RemoteUrl (Join-RemotePath $script:site $file.Remote)))"
    }
    $result = Invoke-Curl $options
    $sent = [Collections.Generic.HashSet[int]]::new()
    $refused = 0
    foreach ($line in $result.Output) {
        if ($line -match '^(\d+) 0$') { [void] $sent.Add([int] $Matches[1]) }
        elseif ($line -match '^\d+ (7|9|25|67)$') { $refused++ }
    }
    if ($refused -lt $Files.Count) { $script:touched = $true }
    $script:lastErrors = $result.Errors
    for ($i = 0; $i -lt $Files.Count; $i++) { if (-not $sent.Contains($i)) { $Files[$i] } }
}

function Send-Text([string] $Path, [string] $Text) {
    $file = New-TemporaryFile
    try {
        Set-Content -LiteralPath $file $Text -NoNewline
        foreach ($attempt in 1..3) {
            if (-not @(Send-Files @{ Local = $file.FullName; Remote = $Path })) { return }
            Start-Sleep -Seconds 2
        }
        throw "$Path can't be written: $($script:lastErrors -join ' ')"
    }
    finally { Remove-Item -LiteralPath $file }
}

# Deletes files that may be gone already (the * lets curl go on).
function Remove-RemoteFiles([string[]] $Paths) {
    $options = @('head', "output = $($IsWindows ? 'NUL' : '/dev/null')", 'retry = 3', 'retry-all-errors') + ($Paths | ForEach-Object { "quote = $(ConvertTo-CurlValue "*DELE $(Join-RemotePath $script:site $_)")" })
    $result = Invoke-Curl ($options + "url = $(ConvertTo-CurlValue "ftp://$Server/")")
    if ($result.ExitCode -ne 0) { throw "Files can't be deleted on ${Server}: $($result.Errors -join ' ')" }
}

# Whether the server has this file already, with the same contents.
function Test-RemoteFile($File) {
    $copy = New-TemporaryFile
    try {
        $result = Invoke-Curl "url = $(ConvertTo-CurlValue (Get-RemoteUrl (Join-RemotePath $script:site $File.Remote)))", "output = $(ConvertTo-CurlValue $copy.FullName)"
        return $result.ExitCode -eq 0 -and (Get-FileHash -LiteralPath $copy).Hash -eq (Get-FileHash -LiteralPath $File.Local).Hash
    }
    finally { Remove-Item -LiteralPath $copy }
}

# Sends a file of whole 64 KB blocks in two parts, and returns whether the server has it then. curl's encrypted upload of
# exactly one such block ends in a way that IIS answers with a bare 550.
function Send-FileInParts($File) {
    $bytes = [IO.File]::ReadAllBytes($File.Local)
    if ($bytes.Length -eq 0 -or $bytes.Length % 65536 -ne 0) { return $false }
    $script:touched = $true
    $part = New-TemporaryFile
    try {
        $url = "url = $(ConvertTo-CurlValue (Get-RemoteUrl (Join-RemotePath $script:site $File.Remote)))"
        $upload = "upload-file = $(ConvertTo-CurlValue $part.FullName)"
        [IO.File]::WriteAllBytes($part.FullName, $bytes[0..39999])
        if ((Invoke-Curl 'ftp-create-dirs', $upload, $url).ExitCode -ne 0) { return $false }
        [IO.File]::WriteAllBytes($part.FullName, $bytes[40000..($bytes.Length - 1)])
        if ((Invoke-Curl 'append', $upload, $url).ExitCode -ne 0) { return $false }
    }
    finally { Remove-Item -LiteralPath $part }
    return Test-RemoteFile $File
}

# Renames a file to *.old, which Windows allows while a program runs it, and returns whether that worked.
function Move-RemoteFileAside([string] $Path) {
    $remote = Join-RemotePath $script:site $Path
    $commands = "*DELE $remote.old", "RNFR $remote", "RNTO $remote.old" | ForEach-Object { "quote = $(ConvertTo-CurlValue $_)" }
    $result = Invoke-Curl (@('head', "output = $($IsWindows ? 'NUL' : '/dev/null')") + $commands + "url = $(ConvertTo-CurlValue "ftp://$Server/")")
    return $result.ExitCode -eq 0
}

# The server's own words for refusing a file. Of curl's whole conversation, which has the password, only its errors are kept.
function Get-Refusal($File) {
    $result = Invoke-Curl 'verbose', "upload-file = $(ConvertTo-CurlValue $File.Local)", "url = $(ConvertTo-CurlValue (Get-RemoteUrl (Join-RemotePath $script:site $File.Remote)))"
    $reply = @($result.Errors | ForEach-Object { $_ -split '\r?\n' } | Where-Object { $_ -match '^< [45]\d\d' } | ForEach-Object { $_.Substring(2).Trim() }) -join ' '
    return "$($File.Remote): $($result.ExitCode -eq 0 ? 'accepted now' : $reply ? $reply : "curl error $($result.ExitCode)")"
}

function Start-Site {
    foreach ($attempt in 1..10) {
        try {
            Remove-RemoteFiles 'app_offline.htm'
            if ($null -eq (Get-RemoteFile (Join-RemotePath $script:site 'app_offline.htm'))) { return }
            $reason = 'it is still there'
        }
        catch { $reason = $_.Exception.Message }
        Start-Sleep -Seconds 5
    }
    throw "app_offline.htm can't be deleted on ${Server} ($reason): delete it by hand, it keeps the server stopped."
}

$root = (Resolve-Path -LiteralPath $Folder).ProviderPath
if (-not (Test-Path (Join-Path $root 'web.config'))) { throw "$Folder has no web.config: make it with Publish-Iis.ps1." }
$local = @{}
foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File) {
    $path = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
    if ($path -notlike 'App_Data/*') { $local[$path] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
}

if ($SkipIfNewerThan -and $Url) {
    # A site that is down or too old to tell doesn't count: it may be what this deployment repairs.
    try { $runningCommit = "$((Invoke-RestMethod "$Url/v1/info" -TimeoutSec 60).version)".Split('+')[1] } catch { $runningCommit = $null }
    if ($runningCommit -match '^[0-9a-f]{40,64}$' -and $runningCommit -ne $SkipIfNewerThan) {
        $PSNativeCommandUseErrorActionPreference = $false
        git merge-base --is-ancestor $SkipIfNewerThan $runningCommit 2>$null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "::warning::Not deployed: $Url already runs $runningCommit, which came after this commit."
            exit 0
        }
    }
}

# Look before changing anything: the login works, and this is the site's folder.
$script:site = $null
foreach ($candidate in $SiteFolder ? @($SiteFolder) : @('httpdocs', '')) {
    # The list of files is there also when an earlier upload of web.config broke off.
    if ("$(Get-RemoteFile (Join-RemotePath $candidate 'web.config'))" -match 'versioneer' -or $null -ne (Get-RemoteFile (Join-RemotePath $candidate $manifestPath))) { $script:site = $candidate; break }
}
if ($null -eq $script:site) { throw "Versioneer's web.config isn't in $($SiteFolder ? "'$SiteFolder'" : 'httpdocs or the login''s own folder') on ${Server}: upload the site once by hand (Documentation/iis.md), or name its folder with -SiteFolder." }

$deployed = @{}
$manifest = Get-RemoteFile (Join-RemotePath $script:site $manifestPath)
if ($manifest -and -not $Full) {
    try { $deployed = ConvertFrom-Json $manifest -AsHashtable }
    catch { Write-Host 'The list of deployed files is damaged: every file is uploaded.' }
}
$changed = @($local.Keys | Where-Object { $deployed[$_] -ne $local[$_] } | Sort-Object)
$removed = @($deployed.Keys | Where-Object { -not $local.ContainsKey($_) -and $_ -notlike 'App_Data/*' -and $_ -notmatch '(^|/)\.\.(/|$)|[\r\n]' } | Sort-Object)
Write-Host "$($changed.Count) of $($local.Count) files changed, $($removed.Count) removed."

if ($changed.Count -or $removed.Count) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    # Until this deployment is complete, nobody knows what the site has: the next one then uploads everything. The list
    # only keeps the files to remove, without a hash.
    $stale = @{}
    foreach ($path in $removed) { $stale[$path] = '' }
    Send-Text $manifestPath ($stale | ConvertTo-Json -Compress)
    Send-Text 'app_offline.htm' '<!DOCTYPE html><title>Versioneer</title><p>Versioneer is being updated. Try again in a minute.'
    $script:touched = $false
    $aside = @{}
    $looked = [Collections.Generic.HashSet[string]]::new()
    $progress = [Diagnostics.Stopwatch]::StartNew()
    $pending = @($changed | ForEach-Object { @{ Local = Join-Path $root $_; Remote = $_ } })
    while ($pending) {
        # The stopping server still holds its files for a moment.
        $failed = @(Send-Files $pending)
        if ($failed.Count -lt $pending.Count) { $progress.Restart() }
        elseif ($progress.Elapsed.TotalSeconds -gt $TimeoutSeconds) {
            if (-not $script:touched) {
                Start-Site
                throw "No file could be uploaded, the site is as before: $($script:lastErrors -join ' ')"
            }
            $reasons = $failed | Select-Object -First 5 | ForEach-Object { Get-Refusal $_ }
            throw "$($failed.Count) files couldn't be uploaded; the site stays stopped until a deployment succeeds, so re-run it. $($reasons -join '; ')"
        }
        elseif ($progress.Elapsed.TotalSeconds -gt $TimeoutSeconds / 8 -and $failed.Count -le 20) {
            # A few files are stuck. More than that means that the server didn't stop: wait for it.
            $failed = @(foreach ($file in $failed) {
                if (-not $looked.Add($file.Remote)) { $file; continue }
                if (Test-RemoteFile $file) { Write-Host "$($file.Remote) is refused, but the server has the same file."; continue }
                if (Send-FileInParts $file) { Write-Host "$($file.Remote) is refused in one piece: sent in two."; continue }
                # Without web.config, IIS wouldn't know that the site is stopped.
                if ($file.Remote -ne 'web.config' -and (Move-RemoteFileAside $file.Remote)) {
                    $script:touched = $true
                    $aside["$($file.Remote).old"] = $stale["$($file.Remote).old"] = ''
                    Send-Text $manifestPath ($stale | ConvertTo-Json -Compress)
                    Write-Host "$($file.Remote) is refused: the old file is renamed, the next deployment deletes it."
                    if (Send-FileInParts $file) { continue }
                }
                else { Write-Host "$($file.Remote) is refused and can't be renamed." }
                $file
            })
        }
        $pending = $failed
        if ($pending) { Start-Sleep -Seconds 3 }
    }
    $removed = @($removed | Where-Object { -not $aside.ContainsKey($_) })
    if ($removed) { Remove-RemoteFiles $removed }
    Start-Site
    # The next deployment removes what is on the list but not in its folder.
    Send-Text $manifestPath ($local + $aside | ConvertTo-Json -Compress)
    Write-Host "Uploaded in $([int] $watch.Elapsed.TotalSeconds) s."
}

if ($Url) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $running = $null
        try {
            $running = (Invoke-RestMethod "$Url/v1/info" -TimeoutSec 30).version
            if (-not $Version -or "$running".Split('+')[0] -eq $Version) {
                $null = Invoke-WebRequest "$Url/health/ready" -TimeoutSec 30
                Write-Host "$Url runs $running."
                return
            }
            $state = "it runs $running"
        }
        catch { $state = $_.Exception.Message }
        Start-Sleep -Seconds 3
    } while ($watch.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw "$Url doesn't run $Version after $TimeoutSeconds s: $state"
}
