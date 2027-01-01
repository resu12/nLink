param([string]$RepoRoot,[string]$Directory,[string]$Case,[int]$Ordinal)
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
[void][Reflection.Assembly]::LoadFrom((Join-Path $RepoRoot 'src/nLink.Core/bin/Debug/net10.0/nLink.Core.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $RepoRoot 'tests/nLink.SmokeTests.Core/bin/Debug/net10.0/NLink.SmokeTests.Core.dll'))
[void][NLink.SmokeTests.FrontierCleanupAdoptionTests]::RunAppAsync($Directory,$Case,$Ordinal).GetAwaiter().GetResult()
