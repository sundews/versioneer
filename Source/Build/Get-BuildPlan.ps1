<#
.SYNOPSIS
    Decides what a CI build does (Documentation/adr/0028-releasing-and-deploying.md).

.DESCRIPTION
    On main, the last commit's message decides: actions after an arrow, joined with +, up to the end of the line.
        => release                    a stable version, the next patch
        => release minor              a stable version with that bump: patch, minor or major
        => publish                    a prerelease, deployed to the server
        => release minor + publish    a stable version, deployed to the server
    Anything else beside these actions is an error rather than a release nobody meant. The tags release, publish and
    release+publish do the same for the commit they are pushed on; its message doesn't count then. Everything else on main is a prerelease (stage ci), and other branches and pull requests build the
    stage none. So does nothing but a push count: a manual run on main is a prerelease, whatever the last message says.

    Writes stage, release, publish and bump as name=value lines, for $GITHUB_OUTPUT.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Ref,
    [AllowEmptyString()] [string] $CommitMessage = '',
    [string] $EventName = 'push'
)

$ErrorActionPreference = 'Stop'
$actions = @()
$bump = ''
if ($EventName -cne 'push') { }
elseif ($Ref -cmatch '^refs/tags/(release|publish|release\+publish)$') {
    $actions = $Matches[1].Split('+')
}
elseif ($Ref -ceq 'refs/heads/main') {
    foreach ($directive in [regex]::Matches($CommitMessage, '=>([^\r\n]*)')) {
        $parts = @($directive.Groups[1].Value.Split('+').Trim())
        # Other text with an arrow, such as code, has no action.
        if (-not ($parts -match '^(release|publish)\b')) { continue }
        foreach ($part in $parts) {
            if ($part -notmatch '^(?:(release)(?:\s+(patch|minor|major))?|(publish))$') {
                throw "'$($directive.Value.Trim())' in the commit message isn't clear: '$part' is neither release, optionally with patch, minor or major, nor publish."
            }
            $actions += "$($Matches[1])$($Matches[3])"
            if ($Matches[2]) {
                if ($bump -and $bump -ne $Matches[2]) { throw "The commit message asks for two bumps, $bump and $($Matches[2])." }
                $bump = $Matches[2].ToLowerInvariant()
            }
        }
    }
}

$release = $actions -contains 'release'
$publish = $actions -contains 'publish'
$stage = if ($release) { 'prod' } elseif ($publish -or $Ref -ceq 'refs/heads/main') { 'ci' } else { 'none' }
"stage=$stage"
"release=$("$release".ToLowerInvariant())"
"publish=$("$publish".ToLowerInvariant())"
"bump=$bump"
