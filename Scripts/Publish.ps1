<#
.SYNOPSIS
    Builds and publishes DumpSQL without Visual Studio (only the .NET 9 SDK is needed).

    Every build raises the version in Directory.Build.props: minor (1.4.0 -> 1.5.0) by default,
    or major (1.4.0 -> 2.0.0). Started by double click, the script asks which one.

.EXAMPLE
    .\Publish.ps1
    .\Publish.ps1 -Bump Major
    .\Publish.ps1 -SelfContained -Runtime win-x64
    .\Publish.ps1 -NoPause -SkipTests -Bump None
#>
param(
    [string]$Configuration = 'Release',
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    # Include the .NET runtime (larger, runs on PCs without .NET 9 Desktop Runtime).
    [switch]$SelfContained,
    [switch]$SkipTests,
    [switch]$NoZip,
    # Version bump: Minor (default), Major or None. Asked interactively when not given.
    [ValidateSet('', 'Minor', 'Major', 'None')]
    [string]$Bump = '',
    [switch]$NoPause
)

. (Join-Path $PSScriptRoot 'Common.ps1')
$exitCode = 0
try {
    Set-Location $RepoRoot
    Assert-Command 'dotnet' 'Install the .NET 9 SDK from https://dotnet.microsoft.com/download/dotnet/9.0'

    $oldVersion = Get-ProjectVersion
    if (-not $Bump) { $Bump = if ($NoPause) { 'Minor' } else { Read-VersionBump $oldVersion } }
    $version = Get-BumpedVersion $oldVersion $Bump
    if ($version -ne $oldVersion) {
        Set-ProjectVersion $version
        Write-Ok "Version $oldVersion -> $version"
    }
    $outDir = Join-Path $RepoRoot "Publish\DumpSQL-$version-$Runtime"
    $project = Join-Path $RepoRoot 'Sources\DumpSQL.App\DumpSQL.App.csproj'
    $tests = Join-Path $RepoRoot 'Sources\DumpSQL.Tests\DumpSQL.Tests.csproj'

    Write-Step "DumpSQL $version ($Configuration, $Runtime, self-contained: $([bool]$SelfContained))"

    if (-not $SkipTests -and (Test-Path $tests)) {
        Write-Step 'Running tests'
        Invoke-Native 'dotnet' @('test', $tests, '-c', $Configuration, '--nologo', '-v', 'minimal')
    }

    Write-Step 'Publishing'
    if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
    $sc = if ($SelfContained) { 'true' } else { 'false' }
    Invoke-Native 'dotnet' @(
        'publish', $project,
        '-c', $Configuration,
        '-r', $Runtime,
        "-p:SelfContained=$sc",
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:DebugType=none',
        '-o', $outDir,
        '--nologo')

    if (-not $NoZip) {
        Write-Step 'Creating zip'
        $zip = "$outDir.zip"
        if (Test-Path $zip) { Remove-Item $zip -Force }
        Compress-Archive -Path (Join-Path $outDir '*') -DestinationPath $zip
        Write-Ok "Zip: $zip"
    }

    Write-Ok ''
    Write-Ok "Published to: $outDir"
    Write-Ok "Run: $(Join-Path $outDir 'DumpSQL.exe')"
}
catch {
    Write-Err "ERROR: $($_.Exception.Message)"
    if ($oldVersion -and $version -and $version -ne $oldVersion) {
        Set-ProjectVersion $oldVersion
        Write-Warn "Version set back to $oldVersion."
    }
    $exitCode = 1
}
Wait-AnyKey -NoPause:$NoPause
exit $exitCode
