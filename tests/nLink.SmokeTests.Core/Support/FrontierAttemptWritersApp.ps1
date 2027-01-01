param([string]$RepoRoot,[string]$Directory,[string]$Role,[string]$Signal,[string]$Case)
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
# Reject an invalid caller before resolving anything under the supplied repository root.
if($env:NLINK_TEST_FRONTIER_WORKER_CONFIGURATION -cnotin @('Debug','Release')) {throw 'Unsupported frontier worker configuration'}
& (Join-Path $RepoRoot 'tests/nLink.SmokeTests.Core/Support/Import-FrontierWorkerAssemblies.ps1') -RepoRoot $RepoRoot -ReportConfiguration
[void][NLink.SmokeTests.FrontierAttemptWritersTests]::RunAppAsync($Directory,$Role,$Signal,$Case).GetAwaiter().GetResult()
