# Shared by the release builder, staging and installed-package checks.
$GoBridgeVersion = 'go1.25.14'
$GoBridgeSdkTree = 'db7bde17fffedcc2d21d53ebd82a921c7fd48f3a'
$GoBridgeSdk = 'github.com/nknorg/nkn-sdk-go@v1.4.8'
$GoBridgeFiles = @('nkn-bridge.exe', 'bridge-manifest.json', 'bridge-dependencies.json', 'THIRD-PARTY-NOTICES.txt')

function Get-GoBridgeHash([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-GoBridgeFiles([string]$BridgeDir) {
    if ((Get-Item -LiteralPath $BridgeDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Go bridge directory must not be a link.'
    }
    foreach ($item in Get-ChildItem -LiteralPath $BridgeDir -Force) {
        if ($item.PSIsContainer -or $item.Name -cnotin $GoBridgeFiles -or
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected Go bridge entry: $($item.Name)"
        }
    }
}

function Assert-GoBridgeBundle {
    param(
        [Parameter(Mandatory)][string]$BridgeDir,
        [Parameter(Mandatory)][string]$ExpectedAppVersion,
        [Parameter(Mandatory)][string]$ExpectedSha256
    )
    Assert-GoBridgeFiles $BridgeDir
    foreach ($name in $GoBridgeFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $BridgeDir $name) -PathType Leaf)) {
            throw "Missing Go bridge entry: $name"
        }
    }

    $manifest = Get-Content -LiteralPath (Join-Path $BridgeDir 'bridge-manifest.json') -Raw | ConvertFrom-Json
    if (($manifest.manifestVersion -isnot [int] -and $manifest.manifestVersion -isnot [long]) -or
        $manifest.manifestVersion -ne 2 -or $manifest.engine -cne 'go' -or
        $manifest.runtime -cne 'win-x64' -or $manifest.appVersion -cne $ExpectedAppVersion -or
        $manifest.goVersion -cne $GoBridgeVersion -or $manifest.sdk -cne $GoBridgeSdk -or
        $manifest.sdkTree -cne $GoBridgeSdkTree -or $manifest.sourceCommit -cnotmatch '^[a-f0-9]{40}$' -or
        $manifest.capabilities.ownerPidWatchdog -isnot [bool] -or !$manifest.capabilities.ownerPidWatchdog -or
        $manifest.capabilities.killOnCloseJob -isnot [bool] -or !$manifest.capabilities.killOnCloseJob -or
        $manifest.PSObject.Properties['nodeVersion'] -or $manifest.PSObject.Properties['bridgeScriptSha256']) {
        throw 'Invalid Go bridge manifest or version.'
    }

    $actual = Get-GoBridgeHash (Join-Path $BridgeDir 'nkn-bridge.exe')
    if ($ExpectedSha256 -notmatch '^[a-f0-9]{64}$' -or $actual -ne $ExpectedSha256 -or
        $manifest.bridgeExecutableSha256 -isnot [string] -or $actual -ne $manifest.bridgeExecutableSha256) {
        throw 'Go bridge binary does not match the build pin and manifest.'
    }
    $deps = Join-Path $BridgeDir 'bridge-dependencies.json'
    if ((Get-GoBridgeHash $deps) -ne $manifest.dependenciesSha256 -or
        (Get-GoBridgeHash (Join-Path $BridgeDir 'THIRD-PARTY-NOTICES.txt')) -ne $manifest.noticesSha256) {
        throw 'Go bridge dependency evidence or notices changed.'
    }
    $evidence = Get-Content -LiteralPath $deps -Raw | ConvertFrom-Json
    if ($evidence.sourceCommit -cne $manifest.sourceCommit -or $evidence.goVersion -cne $GoBridgeVersion -or
        $evidence.goModSha256 -cnotmatch '^[a-f0-9]{64}$' -or $evidence.goSumSha256 -cnotmatch '^[a-f0-9]{64}$' -or
        $evidence.modules.$GoBridgeSdk -cne $GoBridgeSdkTree) {
        throw 'Invalid Go bridge dependency evidence.'
    }
    foreach ($module in $evidence.modules.PSObject.Properties) {
        if ($module.Name -cne $GoBridgeSdk -and $module.Value -cnotmatch '^h1:[A-Za-z0-9+/]{43}=$') {
            throw 'Invalid Go bridge module checksum.'
        }
    }
}
