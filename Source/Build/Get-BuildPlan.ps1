<#
.SYNOPSIS
    Decides what a CI build does (Documentation/adr/0028-releasing-and-deploying.md).

.DESCRIPTION
    On main, the last commit's message decides: words after an arrow, joined with +.
        => release              a stable version
        => publish              a prerelease, deployed to the server
        => release + publish    a stable version, deployed to the server
    The tags release, publish and release+publish do the same for the commit they are pushed on; its message doesn't
    count then. Everything else on main is a prerelease (stage ci), and other branches and pull requests build the
    stage none. So does nothing but a push count: a manual run on main is a prerelease, whatever the last message says.

    Writes stage, release and publish as name=value lines, for $GITHUB_OUTPUT.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Ref,
    [AllowEmptyString()] [string] $CommitMessage = '',
    [string] $EventName = 'push'
)

$ErrorActionPreference = 'Stop'
$words = @()
if ($EventName -cne 'push') { }
elseif ($Ref -cmatch '^refs/tags/(release|publish|release\+publish)$') {
    $words = $Matches[1].Split('+')
}
elseif ($Ref -ceq 'refs/heads/main') {
    $words = [regex]::Matches($CommitMessage, '=>[ \t]*(\w+(?:[ \t]*\+[ \t]*\w+)*)') | ForEach-Object { $_.Groups[1].Value -split '\s*\+\s*' }
}

$release = $words -contains 'release'
$publish = $words -contains 'publish'
$stage = if ($release) { 'prod' } elseif ($publish -or $Ref -ceq 'refs/heads/main') { 'ci' } else { 'none' }
"stage=$stage"
"release=$("$release".ToLowerInvariant())"
"publish=$("$publish".ToLowerInvariant())"
