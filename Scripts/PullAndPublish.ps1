<#
.SYNOPSIS
    Pulls the latest sources from GitHub, publishes DumpSQL, commits pending changes,
    creates a version tag and pushes the commit and tags.

    The version is raised for every build (minor by default, -Bump Major for a major release);
    started by double click, the script asks which one.

.EXAMPLE
    .\PullAndPublish.ps1
    .\PullAndPublish.ps1 -Bump Major
    .\PullAndPublish.ps1 -Tag v1.2.0 -SelfContained
#>
param(
    # Tag to create; default: v<Version from Directory.Build.props>, with a build suffix if it already exists.
    [string]$Tag,
    [string]$Branch = 'main',
    [switch]$SelfContained,
    [switch]$SkipTests,
    [switch]$NoPush,
    [ValidateSet('', 'Minor', 'Major', 'None')]
    [string]$Bump = '',
    [switch]$NoPause
)

. (Join-Path $PSScriptRoot 'Common.ps1')
$exitCode = 0
try {
    Set-Location $RepoRoot
    Assert-Command 'git' 'Install Git for Windows from https://git-scm.com/download/win'

    Write-Step "Pulling $Branch from origin"
    $current = (& git rev-parse --abbrev-ref HEAD).Trim()
    if ($current -ne $Branch) {
        Invoke-Native 'git' @('checkout', $Branch)
    }
    Invoke-Native 'git' @('pull', '--ff-only', 'origin', $Branch)

    if (-not $Bump) { $Bump = if ($NoPause) { 'Minor' } else { Read-VersionBump (Get-ProjectVersion) } }

    Write-Step 'Publishing'
    $publishArgs = @{ NoPause = $true; Bump = $Bump }
    if ($SelfContained) { $publishArgs.SelfContained = $true }
    if ($SkipTests) { $publishArgs.SkipTests = $true }
    & (Join-Path $PSScriptRoot 'Publish.ps1') @publishArgs
    if ($LASTEXITCODE -ne 0) { throw 'Publishing failed; nothing was committed or tagged.' }

    $version = Get-ProjectVersion
    if (-not $Tag) {
        $Tag = "v$version"
        & git rev-parse -q --verify "refs/tags/$Tag" *> $null
        if ($LASTEXITCODE -eq 0) { $Tag = "v$version-build.$(Get-Date -Format 'yyyyMMdd.HHmm')" }
    }

    Write-Step 'Committing pending changes'
    Invoke-Native 'git' @('add', '-A')
    & git diff --cached --quiet
    if ($LASTEXITCODE -ne 0) {
        Invoke-Native 'git' @('commit', '-m', "Release $Tag")
    } else {
        Write-Host 'Nothing to commit.'
    }

    Write-Step "Tagging $Tag"
    Invoke-Native 'git' @('tag', '-a', $Tag, '-m', "DumpSQL $Tag")

    if (-not $NoPush) {
        Write-Step 'Pushing commits and tags'
        Invoke-Native 'git' @('push', 'origin', $Branch)
        Invoke-Native 'git' @('push', 'origin', $Tag)
    }
    Write-Ok ''
    Write-Ok "Done: $Tag"
}
catch {
    Write-Err "ERROR: $($_.Exception.Message)"
    $exitCode = 1
}
Wait-AnyKey -NoPause:$NoPause
exit $exitCode
