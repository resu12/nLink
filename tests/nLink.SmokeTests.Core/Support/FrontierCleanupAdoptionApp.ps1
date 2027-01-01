param([string]$RepoRoot,[string]$Directory,[string]$Case,[int]$Ordinal)
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
& (Join-Path $RepoRoot 'tests/nLink.SmokeTests.Core/Support/Import-FrontierWorkerAssemblies.ps1') -RepoRoot $RepoRoot
[void][NLink.SmokeTests.FrontierCleanupAdoptionTests]::RunAppAsync($Directory,$Case,$Ordinal).GetAwaiter().GetResult()
