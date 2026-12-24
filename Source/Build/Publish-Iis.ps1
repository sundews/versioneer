<#
.SYNOPSIS
    Publishes the server for a Windows web host with IIS (Documentation/iis.md).

.DESCRIPTION
    The folder holds everything: the server, its own copy of .NET, so the host needn't have this version, and web.config.
    It isn't compiled with Native AOT: IIS loads the server into its own process, which needs the .NET runtime.

.EXAMPLE
    ./Source/Build/Publish-Iis.ps1
    ./Source/Build/Publish-Iis.ps1 -Runtime win-x64
#>
[CmdletBinding()]
param(
    # As the site's application pool: shared hosts often run 32-bit ones. A wrong choice shows as error 500.32.
    [ValidateSet('win-x86', 'win-x64')]
    [string] $Runtime = 'win-x86',

    [string] $Output = 'artifacts/publish/iis'
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$folder = Join-Path $root $Output
if (Test-Path $folder) { Remove-Item -Recurse -Force $folder }
dotnet publish (Join-Path $root 'Source/Versioneer.Server') -c Release -r $Runtime --self-contained -p:PublishAot=false -p:PublishReadyToRun=true -p:DebugType=none -p:GenerateDocumentationFile=false -o $folder
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
Copy-Item (Join-Path $root 'Deployment/iis/web.config') $folder -Force
Remove-Item (Join-Path $folder 'appsettings.Development.json') -ErrorAction SilentlyContinue
Write-Host "Published for $Runtime to $folder ($([int]((Get-ChildItem $folder -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)) MB)."
