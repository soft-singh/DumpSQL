<#
.SYNOPSIS
    Builds and publishes DumpSQL without Visual Studio (only the .NET 9 SDK is needed).

    The version comes from Directory.Build.props, where it is set together with the source changes
    (major for breaking changes, minor for new features). The script never changes it.

    The Publish folder then holds only the latest version: DumpSQL.exe (the application), dsql.exe
    (the command line version for scripts and other programs), the libraries (DLLs) both of them
    share and the Docs folder (user guide and the dsql.exe API). Older binaries are removed; a
    portable.txt and the Data folder of portable mode are kept.
    No zip file is made.

.EXAMPLE
    .\Publish.ps1
    .\Publish.ps1 -SelfContained -Runtime win-x64
    .\Publish.ps1 -NoPause -SkipTests
#>
param(
    [string]$Configuration = 'Release',
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    # Include the .NET runtime (larger, runs on PCs without .NET 9 Desktop Runtime).
    [switch]$SelfContained,
    [switch]$SkipTests,
    [switch]$NoPause
)

. (Join-Path $PSScriptRoot 'Common.ps1')
$exitCode = 0
try {
    Set-Location $RepoRoot
    Assert-Command 'dotnet' 'Install the .NET 9 SDK from https://dotnet.microsoft.com/download/dotnet/9.0'

    $version = Get-ProjectVersion
    $outDir = Join-Path $RepoRoot 'Publish'
    # built in the temp folder first, so a failed build keeps the old binaries and leaves nothing in the repository
    $staging = Join-Path ([System.IO.Path]::GetTempPath()) "DumpSQL-publish-$PID"
    $projects = @(
        (Join-Path $RepoRoot 'Sources\DumpSQL.App\DumpSQL.App.csproj'),
        (Join-Path $RepoRoot 'Sources\DumpSQL.Cli\DumpSQL.Cli.csproj')
    )
    $tests = Join-Path $RepoRoot 'Sources\DumpSQL.Tests\DumpSQL.Tests.csproj'

    Write-Step "DumpSQL $version ($Configuration, $Runtime, self-contained: $([bool]$SelfContained))"

    if (-not $SkipTests -and (Test-Path $tests)) {
        Write-Step 'Running tests'
        Invoke-Native 'dotnet' @('test', $tests, '-c', $Configuration, '--nologo', '-v', 'minimal')
    }

    Write-Step 'Publishing'
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    $sc = if ($SelfContained) { 'true' } else { 'false' }
    # Both programs go into one folder and share the same DLLs (same versions, same target framework).
    foreach ($project in $projects) {
        Invoke-Native 'dotnet' @(
            'publish', $project,
            '-c', $Configuration,
            '-r', $Runtime,
            "-p:SelfContained=$sc",
            '-p:DebugType=none',
            '-o', $staging,
            '--nologo')
    }

    # documentation of DumpSQL and of dsql.exe for other programs
    $docs = Join-Path $RepoRoot 'Sources\Docs'
    if (Test-Path $docs) { Copy-Item -LiteralPath $docs -Destination (Join-Path $staging 'Docs') -Recurse -Force }

    # Only the latest version in the Publish folder (built first, so a failed build keeps the old binaries).
    Write-Step 'Replacing the old binaries'
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    Get-ChildItem -LiteralPath $outDir -Force |
        Where-Object { $_.Name -notin @('portable.txt', 'Data') } |
        ForEach-Object {
            try { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction Stop }
            catch { throw "Cannot remove $($_.TargetObject): close DumpSQL / dsql if they are running from the Publish folder. ($($_.Exception.Message))" }
        }
    Get-ChildItem -LiteralPath $staging -Force | Move-Item -Destination $outDir -Force
    Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
    Set-Content -LiteralPath (Join-Path $outDir 'version.txt') -Value "DumpSQL $version ($Runtime)" -Encoding UTF8

    Write-Ok ''
    Write-Ok "Published to: $outDir"
    Write-Ok "Application:  $(Join-Path $outDir 'DumpSQL.exe')"
    Write-Ok "Command line: $(Join-Path $outDir 'dsql.exe')  (dsql help)"
    Write-Ok "Documentation: $(Join-Path $outDir 'Docs')"
}
catch {
    Write-Err "ERROR: $($_.Exception.Message)"
    if ($staging -and (Test-Path $staging)) { Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue }
    $exitCode = 1
}
Wait-AnyKey -NoPause:$NoPause
exit $exitCode
