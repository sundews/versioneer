<#
.SYNOPSIS
    Pushes the packages of the vnr dotnet tool to nuget.org (Documentation/adr/0029-vnr-on-nuget-org.md).

.DESCRIPTION
    The tool is one package per RID and Versioneer.Tool, which points to them. 'dotnet tool install' fails on a RID whose
    package isn't there, so all of them must be in the folder, and Versioneer.Tool is pushed only when the feed has the
    others. Then this waits for Versioneer.Tool too: nuget.org checks a package after it accepted it.

    Can run again after a failure: packages the feed has are skipped.

.PARAMETER Folder
    The folder with the .nupkg files of the build.

.PARAMETER Version
    The version they must have.

.PARAMETER TimeoutMinutes
    How long to wait for the feed, for the packages of the RIDs and again for Versioneer.Tool.

.PARAMETER DryRun
    Only checks that the packages are there.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Folder,
    [Parameter(Mandatory)] [string] $Version,
    [string] $Source = 'https://api.nuget.org/v3/index.json',
    [string] $Content = 'https://api.nuget.org/v3-flatcontainer',
    [int] $TimeoutMinutes = 40,
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
$tool = 'Versioneer.Tool'

# The key is read from the environment, so it isn't in the command line of this script.
if (-not $DryRun -and -not $env:NUGET_API_KEY) { throw 'NUGET_API_KEY is empty: the NuGet login gave no key.' }

[xml] $project = Get-Content "$PSScriptRoot/../Versioneer.Cli/Versioneer.Cli.csproj" -Raw
$rids = $project.SelectSingleNode('//ToolPackageRuntimeIdentifiers').InnerText.Split(';')
$ridPackages = @($rids | ForEach-Object { "$tool.$_" })

$expected = @(@($ridPackages) + $tool | ForEach-Object { "$_.$Version.nupkg" } | Sort-Object)
$found = @(Get-ChildItem $Folder -Filter *.nupkg | ForEach-Object Name | Sort-Object)
$difference = Compare-Object $expected $found
if ($difference) {
    throw "The packages aren't the expected ones: $(($difference | ForEach-Object { ($_.SideIndicator -eq '<=' ? 'missing ' : 'unexpected ') + $_.InputObject }) -join ', ')."
}

function Push-Package([string] $Id) {
    dotnet nuget push (Join-Path $Folder "$Id.$Version.nupkg") --source $Source --api-key $env:NUGET_API_KEY --skip-duplicate
    if ($LASTEXITCODE -ne 0) { throw "Pushing $Id $Version failed: $LASTEXITCODE" }
}

function Wait-Package([string[]] $Ids) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $missing = $Ids
    while ($true) {
        $missing = @($missing | Where-Object {
            $id = $_.ToLowerInvariant()
            # The list of versions, which NuGet installs by: it can follow the package itself by minutes. A network error
            # and a package without a list count as missing: they are asked again.
            $versions = try { (Invoke-RestMethod "$Content/$id/index.json" -TimeoutSec 30).versions } catch { @() }
            $versions -notcontains $Version
        })
        if (-not $missing) { break }
        if ($clock.Elapsed.TotalMinutes -ge $TimeoutMinutes) {
            throw "The feed doesn't have $($missing -join ', ') $Version after $TimeoutMinutes minutes. Run this again to go on."
        }
        Start-Sleep -Seconds 15
    }
    Write-Host "The feed has $($Ids -join ', ') $Version after $([int] $clock.Elapsed.TotalSeconds) s."
}

if ($DryRun) {
    Write-Host "Would push $($expected -join ', ')."
    return
}

$ridPackages | ForEach-Object { Push-Package $_ }
Wait-Package $ridPackages
Push-Package $tool
Wait-Package $tool
