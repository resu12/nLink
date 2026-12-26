param([Parameter(Mandatory)][string]$OutDir)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $root 'build/GoBridgeBundle.ps1')

# Source identity includes the local SDK replacement, which go mod verify skips.
$source = 'tools/nkn-bridge-go'
$module = Join-Path $root $source
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $commit -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot identify bridge source.' }
$tree = git -C $root rev-parse "${commit}:$source/third_party/nkn-sdk-go"
if ($LASTEXITCODE -or $tree -cne $GoBridgeSdkTree) { throw 'Unreviewed regular bridge SDK tree.' }
$changes = git -C $root status --porcelain --untracked-files=all --ignored -- $source
if ($LASTEXITCODE -or $changes) { throw 'Package only a clean, committed Go bridge source tree.' }

$destination = [IO.Path]::GetFullPath((Join-Path $root $OutDir))
$artifacts = Join-Path $root 'artifacts'
if (!$destination.StartsWith("$artifacts\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Build the Go bridge under artifacts/.'
}
New-Item -ItemType Directory -Force -Path $destination | Out-Null
Assert-GoBridgeFiles $destination
$exe = Join-Path $destination 'nkn-bridge.exe'
$envOverrides = @{
    GOENV = 'off'; GOWORK = 'off'; GOFLAGS = ''; GOTOOLCHAIN = 'local'; CGO_ENABLED = '0'
    GOOS = 'windows'; GOARCH = 'amd64'; GOAMD64 = 'v1'; GOEXPERIMENT = ''
}
$saved = @{}
try {
    foreach ($key in $envOverrides.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $envOverrides[$key])
    }
    $version = go -C $module env GOVERSION
    if ($LASTEXITCODE -or $version -cne $GoBridgeVersion) { throw "Go bridge requires $GoBridgeVersion." }
    $goRoot = go -C $module env GOROOT
    if ($LASTEXITCODE) { throw 'Failed to locate the Go toolchain.' }
    go -C $module mod verify | Out-Host
    if ($LASTEXITCODE) { throw 'Go bridge module verification failed.' }
    $rows = go -C $module list -mod=readonly -buildvcs=false -deps -f '{{with .Module}}{{if not .Main}}{{.Path}}@{{.Version}}|{{.Sum}}|{{.Dir}}{{end}}{{end}}' ./cmd/nkn-bridge
    if ($LASTEXITCODE) { throw 'Cannot enumerate Go bridge dependencies.' }
    $modules = [ordered]@{}
    $notices = [Text.StringBuilder]::new()
    [void]$notices.AppendLine("Go $version").AppendLine([IO.File]::ReadAllText((Join-Path $goRoot 'LICENSE')))
    foreach ($row in $rows | Sort-Object -Unique) {
        if (!$row) { continue }
        $name, $sum, $dir = $row.Split('|')
        if ($name -ceq $GoBridgeSdk) {
            if ([IO.Path]::GetFullPath($dir) -ne (Join-Path $module 'third_party\nkn-sdk-go')) { throw 'Unexpected SDK path.' }
            $sum = $tree
            [void]$notices.AppendLine("nLink modified $name (Git tree $tree).")
        }
        elseif ($sum -cnotmatch '^h1:[A-Za-z0-9+/]{43}=$') { throw "Missing module checksum: $name" }
        $modules[$name] = $sum
        [void]$notices.AppendLine($name).AppendLine([IO.File]::ReadAllText((Join-Path $dir 'LICENSE')))
    }
    if ($modules[$GoBridgeSdk] -cne $tree) { throw 'Expected the reviewed Go SDK dependency.' }
    go -C $module build -mod=readonly -trimpath -buildvcs=false -o $exe ./cmd/nkn-bridge
    if ($LASTEXITCODE) { throw 'Go bridge build failed.' }
    $changes = git -C $root status --porcelain --untracked-files=all --ignored -- $source
    if ($LASTEXITCODE -or $changes -or (git -C $root rev-parse HEAD) -cne $commit) {
        throw 'Go bridge source changed during packaging.'
    }
}
finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
}

$utf8 = [Text.UTF8Encoding]::new($false)
$licenses = Join-Path $destination 'THIRD-PARTY-NOTICES.txt'
[IO.File]::WriteAllText($licenses, $notices.ToString(), $utf8)
$deps = Join-Path $destination 'bridge-dependencies.json'
$evidence = [ordered]@{
    sourceCommit = $commit
    goVersion = $version
    goModSha256 = Get-GoBridgeHash (Join-Path $module 'go.mod')
    goSumSha256 = Get-GoBridgeHash (Join-Path $module 'go.sum')
    modules = $modules
}
[IO.File]::WriteAllText($deps, ($evidence | ConvertTo-Json -Depth 4), $utf8)
$manifest = [ordered]@{
    manifestVersion = 2
    engine = 'go'
    appVersion = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
    runtime = 'win-x64'
    buildTimestampUtc = [DateTime]::UtcNow.ToString('o')
    sourceCommit = $commit
    goVersion = $version
    sdk = $GoBridgeSdk
    sdkTree = $tree
    bridgeExecutableSha256 = Get-GoBridgeHash $exe
    dependenciesSha256 = Get-GoBridgeHash $deps
    noticesSha256 = Get-GoBridgeHash $licenses
    capabilities = @{ ownerPidWatchdog = $true; killOnCloseJob = $true }
}
[IO.File]::WriteAllText((Join-Path $destination 'bridge-manifest.json'), ($manifest | ConvertTo-Json -Depth 4), $utf8)
Assert-GoBridgeBundle $destination $manifest.appVersion $manifest.bridgeExecutableSha256
Write-Host "[nLink] Verified Go bridge SHA-256: $($manifest.bridgeExecutableSha256)"
return $manifest.bridgeExecutableSha256
