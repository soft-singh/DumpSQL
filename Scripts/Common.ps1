# Shared helpers for the DumpSQL scripts (dot-sourced).

$ErrorActionPreference = 'Stop'
$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

function Write-Step([string]$Text) {
    Write-Host ''
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Write-Ok([string]$Text) { Write-Host $Text -ForegroundColor Green }
function Write-Warn([string]$Text) { Write-Host $Text -ForegroundColor Yellow }
function Write-Err([string]$Text) { Write-Host $Text -ForegroundColor Red }

function Wait-AnyKey([switch]$NoPause) {
    if ($NoPause) { return }
    Write-Host ''
    Write-Host 'Press any key to exit...' -ForegroundColor Gray
    try {
        [void][System.Console]::ReadKey($true)
    } catch {
        [void](Read-Host)
    }
}

function Assert-Command([string]$Name, [string]$Hint) {
    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "'$Name' was not found. $Hint"
    }
}

function Get-ProjectVersion {
    [xml]$props = Get-Content (Join-Path $script:RepoRoot 'Directory.Build.props')
    $v = $props.Project.PropertyGroup.Version | Select-Object -First 1
    if (-not $v) { $v = '1.0.0' }
    return $v.Trim()
}

function Set-ProjectVersion([string]$Version) {
    $file = Join-Path $script:RepoRoot 'Directory.Build.props'
    $text = [System.IO.File]::ReadAllText($file)
    $new = [regex]::Replace($text, '<Version>[^<]*</Version>', "<Version>$Version</Version>", 1)
    [System.IO.File]::WriteAllText($file, $new, (New-Object System.Text.UTF8Encoding($false)))
}

# Returns the next version: Major 1.4.0 -> 2.0.0, Minor 1.4.0 -> 1.5.0, None -> unchanged.
function Get-BumpedVersion([string]$Version, [string]$Bump) {
    $parts = @($Version.Split('.') | ForEach-Object { [int]$_ })
    while ($parts.Count -lt 3) { $parts += 0 }
    switch ($Bump) {
        'Major' { return "$($parts[0] + 1).0.0" }
        'Minor' { return "$($parts[0]).$($parts[1] + 1).0" }
        default { return "$($parts[0]).$($parts[1]).$($parts[2])" }
    }
}

# Asks which part of the version to raise (Enter = minor). Used when a script is started by double click.
function Read-VersionBump([string]$Version) {
    $minor = Get-BumpedVersion $Version 'Minor'
    $major = Get-BumpedVersion $Version 'Major'
    Write-Host ''
    Write-Host "Current version: $Version" -ForegroundColor Cyan
    Write-Host "  [Enter] minor -> $minor    [M] major -> $major    [N] keep $Version"
    $answer = Read-Host 'Version bump'
    switch -regex ($answer.Trim()) {
        '^(m|major)$' { return 'Major' }
        '^(n|no|none|keep)$' { return 'None' }
        default { return 'Minor' }
    }
}

function Invoke-Native([string]$Exe, [string[]]$Arguments) {
    Write-Host "$Exe $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed with exit code $LASTEXITCODE." }
}
