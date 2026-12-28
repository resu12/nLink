param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Runtime = "win-x64",
    [string]$RepoRoot = "",
    [string]$ReleasesRoot = "artifacts/releases"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}

$releasesRootAbs = Join-Path $RepoRoot $ReleasesRoot
$releaseDir = Join-Path $releasesRootAbs $Version

if (-not (Test-Path $releaseDir)) {
    throw "Release assets directory not found: $releaseDir"
}

$expectedFiles = @(
    "nLink-Portable-$Runtime-$Version.zip",
    "nLink-Setup-win-x64-$Version.exe",
    "SHA256SUMS.txt"
)

$actualFiles = @(Get-ChildItem -LiteralPath $releaseDir -Force | Select-Object -ExpandProperty Name | Sort-Object)
$expectedSorted = @($expectedFiles | Sort-Object)

if (@($actualFiles).Count -ne @($expectedSorted).Count) {
    throw "Release assets mismatch in '$releaseDir'. Expected: $($expectedSorted -join ', '). Actual: $($actualFiles -join ', ')"
}

for ($i = 0; $i -lt $expectedSorted.Count; $i++) {
    if ($actualFiles[$i] -cne $expectedSorted[$i]) {
        throw "Release assets mismatch in '$releaseDir'. Expected: $($expectedSorted -join ', '). Actual: $($actualFiles -join ', ')"
    }
}

foreach ($fileName in $expectedFiles) {
    $filePath = Join-Path $releaseDir $fileName
    if (-not (Test-Path -LiteralPath $filePath -PathType Leaf)) {
        throw "Expected release asset not found: $filePath"
    }

    $fileInfo = Get-Item $filePath
    if ($fileInfo.Length -le 0) {
        throw "Release asset is empty: $filePath"
    }
}

$checksumsPath = Join-Path $releaseDir "SHA256SUMS.txt"
$checksums = @(Get-Content -LiteralPath $checksumsPath)
if ($checksums.Count -ne 2) { throw 'Expected exactly two release checksums.' }
foreach ($requiredName in @(
        "nLink-Portable-$Runtime-$Version.zip",
        "nLink-Setup-win-x64-$Version.exe"
    )) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $releaseDir $requiredName) -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($checksums -cnotcontains "$hash  $requiredName") {
        throw "SHA256SUMS.txt does not match '$requiredName'."
    }
}

Write-Host "[nLink] Release assets verified: $releaseDir"
Write-Host "[nLink] Verified files: $($expectedFiles -join ', ')"
