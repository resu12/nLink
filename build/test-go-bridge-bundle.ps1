param(
    [Parameter(Mandatory)][string]$ExpectedSha256,
    [string]$BridgeDir = (Join-Path $PSScriptRoot '../artifacts/bridge-go/bundle/win-x64')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'GoBridgeBundle.ps1')
$version = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../VERSION') -Raw).Trim()
Assert-GoBridgeBundle $BridgeDir $version $ExpectedSha256

# Work only on private copies. A rewritten adjacent manifest cannot replace the build pin.
$temp = [IO.Directory]::CreateTempSubdirectory('nlink-bridge-check-')
try {
    $cases = [ordered]@{
        'missing' = { Remove-Item -LiteralPath $exe }
        'mixed node' = { New-Item -ItemType File -Path (Join-Path $dir 'node.exe') | Out-Null }
        'mixed script' = { New-Item -ItemType File -Path (Join-Path $dir 'index.js') | Out-Null }
        'extra directory' = { New-Item -ItemType Directory -Path (Join-Path $dir 'node_modules') | Out-Null }
        'corrupt image' = { [IO.File]::AppendAllText($exe, 'changed') }
        'image and manifest' = {
            [IO.File]::WriteAllText($exe, 'replacement')
            $manifest.bridgeExecutableSha256 = Get-GoBridgeHash $exe
        }
        'wrong runtime' = { $manifest.runtime = 'win-arm64' }
        'wrong version' = { $manifest.appVersion = '0.0.0' }
        'string manifest version' = { $manifest.manifestVersion = '2' }
        'string capability' = { $manifest.capabilities.killOnCloseJob = 'true' }
        'wrong toolchain' = { $manifest.goVersion = 'go0' }
        'wrong SDK tree' = { $manifest.sdkTree = '0' * 40 }
        'missing watchdog' = { $manifest.capabilities.ownerPidWatchdog = $false }
        'dependency evidence' = { [IO.File]::AppendAllText((Join-Path $dir 'bridge-dependencies.json'), ' ') }
        'license notices' = { [IO.File]::AppendAllText((Join-Path $dir 'THIRD-PARTY-NOTICES.txt'), ' ') }
    }
    foreach ($case in $cases.Keys) {
        $dir = (New-Item -ItemType Directory -Path (Join-Path $temp.FullName $case)).FullName
        foreach ($name in $GoBridgeFiles) { Copy-Item -LiteralPath (Join-Path $BridgeDir $name) -Destination $dir }
        $exe = Join-Path $dir 'nkn-bridge.exe'
        $path = Join-Path $dir 'bridge-manifest.json'
        $manifest = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        & $cases[$case]
        $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path -Encoding utf8NoBOM
        try { Assert-GoBridgeBundle $dir $version $ExpectedSha256 }
        catch {
            if ($_.Exception.Message -notmatch '^(Unexpected Go bridge entry|Missing Go bridge entry|Invalid Go bridge|Go bridge (binary|dependency))') { throw }
            continue
        }
        throw "Accepted an invalid Go bridge bundle: $case"
    }
    Write-Host "Go bridge bundle: valid image and $($cases.Count) rejection checks passed."
}
finally {
    if ((Resolve-Path -LiteralPath $temp.FullName).Path -ne $temp.FullName) { throw 'Temporary directory changed.' }
    Remove-Item -LiteralPath $temp.FullName -Recurse -Force
}
