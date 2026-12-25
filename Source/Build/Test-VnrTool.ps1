<#
.SYNOPSIS
    Installs the packed vnr dotnet tool as a user would, from a folder, and runs it.

.DESCRIPTION
    Checks that NuGet picks the package for this machine, and with -Containers (Linux) also the ones for Alpine and for
    an old glibc.

.PARAMETER Folder
    The folder with the .nupkg files of all RIDs and Versioneer.Tool.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Folder,
    [Parameter(Mandatory)] [string] $Version,
    [switch] $Containers
)

$ErrorActionPreference = 'Stop'
$Folder = (Resolve-Path $Folder).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "vnr-tool-$([guid]::NewGuid().ToString('n'))"
New-Item -ItemType Directory $work | Out-Null

function Assert-Vnr([string] $Name, [string] $Output, [int] $ExitCode) {
    if ($ExitCode -ne 0) { throw "${Name}: failed with ${ExitCode}: $Output" }
    if (-not $Output.Contains($Version)) { throw "${Name}: 'vnr --version' says '$Output' instead of $Version." }
    Write-Host "ok  ${Name}: $($Output.Trim())"
}

function Write-NuGetConfig([string] $Path, [string] $Packages) {
    Set-Content $Path "<configuration><packageSources><clear /><add key=`"packed`" value=`"$Packages`" /></packageSources></configuration>"
}

$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$rid = "$($IsWindows ? 'win' : $IsMacOS ? 'osx' : 'linux')-$architecture"

Push-Location $work # away from the repository's global.json and NuGet.config
try {
    Write-NuGetConfig "$work/NuGet.config" $Folder
    dotnet tool install Versioneer.Tool --version $Version --tool-path "$work/tool" --configfile "$work/NuGet.config" --no-cache
    if ($LASTEXITCODE -ne 0) { throw "Installing the tool failed: $LASTEXITCODE" }
    $installed = @(Get-ChildItem "$work/tool/.store" -Recurse -Filter '*.nupkg' | ForEach-Object Name)
    if (-not ($installed -like "versioneer.tool.$rid.*")) { throw "Expected the package for $rid, but got $($installed -join ', ')." }
    $vnr = "$work/tool/vnr$($IsWindows ? '.cmd' : '')" # the SDK makes a .cmd for a native program
    Assert-Vnr "$rid tool" ((& $vnr --version 2>&1) -join ' ') $LASTEXITCODE
    & $vnr key generate --out "$work/smoke"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path "$work/smoke.pem")) { throw 'vnr key generate failed.' }

    if ($Containers) {
        # Alpine: NuGet must pick linux-musl, and the program must start and find OpenSSL.
        Write-NuGetConfig "$work/container.config" '/packages'
        $script = "dotnet tool install Versioneer.Tool --version $Version --tool-path /tool --configfile /NuGet.config >&2 &&" +
            " test -d /tool/.store/versioneer.tool/$($Version.ToLowerInvariant())/versioneer.tool.linux-musl-$architecture &&" +
            ' /tool/vnr key generate --out /tmp/smoke >&2 && test -f /tmp/smoke.pem && /tool/vnr --version'
        $output = docker run --rm -v "${Folder}:/packages:ro" -v "$work/container.config:/NuGet.config:ro" mcr.microsoft.com/dotnet/sdk:11.0-alpine sh -c $script
        Assert-Vnr "linux-musl-$architecture tool on Alpine" ($output -join ' ') $LASTEXITCODE

        # The glibc one on the oldest distribution that has a new enough OpenSSL. No .NET there, so only the program.
        Expand-Archive "$Folder/Versioneer.Tool.$rid.$Version.nupkg" "$work/package"
        $program = "$work/package/tools/any/$rid/vnr"
        chmod +x $program
        $output = docker run --rm -v "${program}:/vnr:ro" almalinux:8 sh -c '/vnr key generate --out /tmp/smoke >&2 && test -f /tmp/smoke.pem && /vnr --version'
        Assert-Vnr "$rid on glibc 2.28" ($output -join ' ') $LASTEXITCODE
    }
}
finally {
    Pop-Location
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
