. (Join-Path $PSScriptRoot 'GoBridgeBundle.ps1')

function Assert-BridgeBundleRuntime {
    param(
        [Parameter(Mandatory = $true)][string]$BridgeDir,
        [string]$ExpectedAppVersion = "",
        [ValidateSet("Node", "Go")][string]$BridgeEngine = "Node",
        [string]$ExpectedGoBridgeSha256 = ""
    )

    if ($BridgeEngine -eq 'Go') {
        Assert-GoBridgeBundle $BridgeDir $ExpectedAppVersion $ExpectedGoBridgeSha256
        return
    }

    if (-not (Test-Path $BridgeDir)) {
        throw "Bridge runtime not found. Run the bridge bundle build step first."
    }

    $items = @(Get-ChildItem -Path $BridgeDir -Force -ErrorAction SilentlyContinue)
    if (-not $items -or $items.Count -eq 0) {
        throw "Bridge runtime not found. Run the bridge bundle build step first."
    }

    $indexJs = Join-Path $BridgeDir "index.js"
    $bridgeExe = Join-Path $BridgeDir "nkn-bridge.exe"
    if (Test-Path $bridgeExe) {
        throw "Unexpected Go executable in Node bridge: mixed runtimes are not allowed."
    }
    if (-not (Test-Path $indexJs)) {
        throw "Bridge runtime not found. Run the bridge bundle build step first."
    }

    $nodeExe = Join-Path $BridgeDir "node.exe"
    if (-not (Test-Path $nodeExe)) {
        throw "Bridge runtime not found. Run the bridge bundle build step first."
    }

    foreach ($requiredFile in @("package.json", "package-lock.json", "bridge-manifest.json", "bridge-dependencies.json")) {
        if (-not (Test-Path (Join-Path $BridgeDir $requiredFile))) {
            throw "Bridge runtime not found. Run the bridge bundle build step first."
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($ExpectedAppVersion)) {
        $manifestPath = Join-Path $BridgeDir "bridge-manifest.json"
        $manifest = Get-Content -Path $manifestPath -Raw | ConvertFrom-Json
        $actualAppVersion = [string]$manifest.appVersion
        if ($actualAppVersion -ne $ExpectedAppVersion) {
            throw "Bridge runtime version mismatch: expected bridge-manifest.json appVersion '$ExpectedAppVersion', got '$actualAppVersion'. Rebuild the bridge bundle after changing VERSION: $manifestPath"
        }
    }

    if (Test-Path (Join-Path $BridgeDir "node_modules")) {
        throw "Bridge runtime must not ship node_modules. Rebuild the bridge bundle."
    }
}
