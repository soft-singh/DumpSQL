<#
.SYNOPSIS
    Removes build output, IDE caches and obsolete code/project files.

.DESCRIPTION
    1. Deletes bin/obj folders, Publish output, .vs, TestResults.
    2. Deletes every path listed in Scripts\ObsoleteFiles.txt (git rm when tracked).
    3. Removes empty folders below Sources.

.EXAMPLE
    .\RemoveObsoleteFiles.ps1            # asks before deleting
    .\RemoveObsoleteFiles.ps1 -Force     # no question
    .\RemoveObsoleteFiles.ps1 -WhatIf    # only list what would be removed
#>
param(
    [switch]$Force,
    [switch]$WhatIf,
    [switch]$KeepPublish,
    [switch]$NoPause
)

. (Join-Path $PSScriptRoot 'Common.ps1')
$exitCode = 0
try {
    Set-Location $RepoRoot
    $targets = New-Object System.Collections.Generic.List[string]

    # build output and caches
    Get-ChildItem (Join-Path $RepoRoot 'Sources') -Directory -Recurse -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -in @('bin', 'obj', 'TestResults') } |
        ForEach-Object { $targets.Add($_.FullName) }
    foreach ($d in @('.vs', 'TestResults')) {
        $p = Join-Path $RepoRoot $d
        if (Test-Path $p) { $targets.Add($p) }
    }
    if (-not $KeepPublish) {
        # published binaries; portable.txt and the Data folder (portable mode settings) are kept
        $p = Join-Path $RepoRoot 'Publish'
        if (Test-Path $p) {
            Get-ChildItem -LiteralPath $p -Force | Where-Object { $_.Name -notin @('portable.txt', 'Data') } |
                ForEach-Object { $targets.Add($_.FullName) }
        }
    }

    # obsolete files listed by the developers
    $listFile = Join-Path $PSScriptRoot 'ObsoleteFiles.txt'
    $obsolete = @()
    if (Test-Path $listFile) {
        $obsolete = Get-Content $listFile |
            ForEach-Object { $_.Trim() } |
            Where-Object { $_ -and -not $_.StartsWith('#') } |
            ForEach-Object { Join-Path $RepoRoot $_ } |
            Where-Object { Test-Path $_ }
    }

    # never remove a folder that contains another (avoid double work)
    $unique = $targets | Sort-Object -Unique | Where-Object {
        $t = $_
        -not ($targets | Where-Object { $_ -ne $t -and $t.StartsWith($_ + [IO.Path]::DirectorySeparatorChar) })
    }

    if (($unique.Count + $obsolete.Count) -eq 0) {
        Write-Ok 'Nothing to remove.'
    } else {
        Write-Step 'The following will be removed:'
        $unique | ForEach-Object { Write-Host "  [build] $($_.Substring($RepoRoot.Length + 1))" }
        $obsolete | ForEach-Object { Write-Host "  [obsolete] $($_.Substring($RepoRoot.Length + 1))" -ForegroundColor Yellow }

        if (-not $WhatIf) {
            if (-not $Force) {
                $answer = Read-Host 'Continue? (y/N)'
                if ($answer -notin @('y', 'Y', 'yes')) { throw 'Cancelled.' }
            }
            foreach ($t in $unique) {
                Remove-Item $t -Recurse -Force -ErrorAction Continue
            }
            $hasGit = [bool](Get-Command git -ErrorAction SilentlyContinue)
            foreach ($o in $obsolete) {
                $tracked = $false
                if ($hasGit) {
                    & git ls-files --error-unmatch -- "$o" *> $null
                    $tracked = ($LASTEXITCODE -eq 0)
                }
                if ($tracked) {
                    Invoke-Native 'git' @('rm', '-r', '-q', '--', $o)
                } else {
                    Remove-Item $o -Recurse -Force
                }
            }

            # empty folders
            Get-ChildItem (Join-Path $RepoRoot 'Sources') -Directory -Recurse -Force |
                Sort-Object { $_.FullName.Length } -Descending |
                Where-Object { -not (Get-ChildItem $_.FullName -Force) } |
                ForEach-Object { Remove-Item $_.FullName -Force; Write-Host "  removed empty folder $($_.FullName.Substring($RepoRoot.Length + 1))" }

            Write-Ok 'Done.'
            if ($obsolete.Count -gt 0) { Write-Warn 'Obsolete tracked files were removed with git rm; commit the change.' }
        }
    }
}
catch {
    Write-Err "ERROR: $($_.Exception.Message)"
    $exitCode = 1
}
Wait-AnyKey -NoPause:$NoPause
exit $exitCode
