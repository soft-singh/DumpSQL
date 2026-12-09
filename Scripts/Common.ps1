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

function Invoke-Native([string]$Exe, [string[]]$Arguments) {
    Write-Host "$Exe $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed with exit code $LASTEXITCODE." }
}
