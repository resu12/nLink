# Run from the repository root with the candidate image and the offline relay staged.
param(
    [Parameter(Mandatory)][string]$ExpectedGoBridgeSha256,
    [Parameter(Mandatory)][string]$ExpectedRelaySha256,
    [string]$ResultsDir = 'artifacts/go-candidate/results'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$env:NLINK_TEST_GO_RACE = '0'
$env:NLINK_TEST_GO_BRIDGE_SHA256 = $ExpectedGoBridgeSha256
$env:NLINK_TEST_GO_NODE_SHA256 = $ExpectedRelaySha256
$env:NLINK_TEST_NODE_SHA256 = 'e3be0545990c90995d7bf3a7af5d64af1f2e0fc1bbd9b79c27f7abc1e9676e50'
$env:NLINK_BRIDGE_RUNTIME_DIR = (Resolve-Path 'artifacts/bridge/win-x64').Path
$env:NLINK_TEST_NODE_MODULES = (Resolve-Path 'tools/nkn-bridge/node_modules').Path
$env:NO_PROXY = '127.0.0.1,localhost,::1'
$env:GOPROXY = 'off'
$env:GOWORK = 'off'
$env:GOTOOLCHAIN = 'local'
$env:CGO_ENABLED = '0'
$out = (New-Item -ItemType Directory -Path $ResultsDir).FullName
$lines = go -C tools/nkn-bridge-go test -mod=readonly -buildvcs=false -timeout=90s -count=1 -json -run '^TestBridgeExecutable' ./testdata/identity
$goExit = $LASTEXITCODE
$lines | Set-Content -LiteralPath (Join-Path $out 'go-executable.jsonl') -Encoding utf8NoBOM
if ($goExit) { throw 'Go executable regressions failed. See go-executable.jsonl.' }
$events = @($lines | ConvertFrom-Json)
$passed = @($events | Where-Object { $_.Action -eq 'pass' -and $_.PSObject.Properties['Test'] -and $_.Test -notmatch '/' })
if ($passed.Count -ne 9 -or @($events | Where-Object Action -eq 'skip').Count) {
    throw 'Expected all nine top-level Go executable tests without skips.'
}

$filter = 'FullyQualifiedName~BridgeStdinFramingTests.GoExecutable_|FullyQualifiedName~WindowsBridgeLifetimeTests.GoExecutable_|FullyQualifiedName~BridgeStdinFramingTests.Disconnect_RetiresReadyFastPath'
$filter += '|FullyQualifiedName~GoBridgeSelectionTests|(FullyQualifiedName~FileTransferPackagedRuntimeTests&DisplayName~Go)'
dotnet test tests/nLink.SmokeTests.Core/nLink.SmokeTests.Core.csproj -c Release --no-build --no-restore `
    --filter $filter --results-directory $out --logger 'trx;LogFileName=go-bridge.trx'
if ($LASTEXITCODE) { throw 'Supervised Go bridge regressions failed.' }
[xml]$result = Get-Content -LiteralPath (Join-Path $out 'go-bridge.trx') -Raw
$counts = $result.TestRun.ResultSummary.Counters
if ($counts.total -ne '22' -or $counts.passed -ne '22') {
    throw 'Expected 7 executable/reconnect, 13 selection and 2 package checks without skips.'
}
Write-Host 'Go bridge: 9 executable and 22 .NET checks passed without skips.'
