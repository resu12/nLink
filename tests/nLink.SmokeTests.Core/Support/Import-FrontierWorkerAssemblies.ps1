param([string]$RepoRoot,[switch]$CoreOnly,[switch]$ReportConfiguration)
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
$configuration=$env:NLINK_TEST_FRONTIER_WORKER_CONFIGURATION
if($configuration -cnotin @('Debug','Release')) {throw 'Unsupported frontier worker configuration'}
if($PSVersionTable.PSVersion -lt [version]'7.6.0' -or [Environment]::Version.Major -lt 10) {
    throw 'Frontier assembly workers require PowerShell 7.6+ (pwsh) with .NET 10 or later.'
}
$corePath=Join-Path $RepoRoot "src/nLink.Core/bin/$configuration/net10.0/nLink.Core.dll"
$testsPath=Join-Path $RepoRoot "tests/nLink.SmokeTests.Core/bin/$configuration/net10.0/NLink.SmokeTests.Core.dll"
$paths=@($corePath)
if(-not $CoreOnly) {$paths+=$testsPath}
foreach($path in $paths) {
    $assembly=[Reflection.Assembly]::LoadFrom($path)
    $attribute=@($assembly.GetCustomAttributes([Reflection.AssemblyConfigurationAttribute],$false))
    if($attribute.Count -ne 1 -or $attribute[0].Configuration -cne $configuration) {throw 'Frontier worker assembly configuration mismatch'}
}
if($ReportConfiguration) {
    "frontier-worker-configuration=$configuration; core_sha256=$((Get-FileHash -LiteralPath $corePath -Algorithm SHA256).Hash); tests_sha256=$((Get-FileHash -LiteralPath $testsPath -Algorithm SHA256).Hash)"
}
