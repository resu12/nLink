function Assert-PackagedNknPathNoReparsePoint {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [switch]$Recurse
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $current = $fullPath
    while (-not [string]::IsNullOrWhiteSpace($current)) {
        $item = $null
        try { $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop }
        catch [System.Management.Automation.ItemNotFoundException] { }
        if ($null -ne $item -and ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            throw "Packaged runtime path contains a reparse point: $current"
        }
        $current = Split-Path -Parent $current
    }

    if ($Recurse -and (Test-Path -LiteralPath $fullPath -PathType Container)) {
        $pending = [System.Collections.Generic.Stack[string]]::new()
        $pending.Push($fullPath)
        while ($pending.Count -gt 0) {
            foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop) {
                if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                    throw "Packaged runtime path contains a reparse point: $($item.FullName)"
                }
                if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            }
        }
    }
}

function Resolve-PackagedNknFilesystemPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    $current = [System.IO.Path]::GetFullPath($Path)
    $suffix = [System.Collections.Generic.Stack[string]]::new()
    while (-not [string]::IsNullOrWhiteSpace($current)) {
        $item = $null
        try { $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop }
        catch [System.Management.Automation.ItemNotFoundException] { }
        if ($null -ne $item) {
            # Filesystem FullName expands existing 8.3 aliases. Resolve the nearest
            # existing ancestor before appending any not-yet-created output suffix.
            $resolved = $item.FullName
            foreach ($part in $suffix) { $resolved = Join-Path $resolved $part }
            return $resolved
        }
        $suffix.Push((Split-Path -Leaf $current))
        $current = Split-Path -Parent $current
    }
    throw "Cannot resolve packaged runtime filesystem path: $Path"
}

function Assert-PackagedNknOutputPath {
    param(
        [Parameter(Mandatory = $true)][string]$ResolvedExePath,
        [Parameter(Mandatory = $true)][string]$OutputPath,
        [switch]$Disjoint
    )

    $exePath = [System.IO.Path]::GetFullPath($ResolvedExePath)
    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "Packaged runtime executable was not found: $exePath"
    }
    $appDir = Split-Path -Parent $exePath
    Assert-PackagedNknPathNoReparsePoint -Path $appDir -Recurse
    Assert-PackagedNknPathNoReparsePoint -Path $OutputPath -Recurse:$Disjoint
    $source = (Resolve-PackagedNknFilesystemPath -Path $appDir).TrimEnd('\', '/')
    $output = (Resolve-PackagedNknFilesystemPath -Path $OutputPath).TrimEnd('\', '/')
    if ([string]::Equals($source, $output, [System.StringComparison]::OrdinalIgnoreCase) -or
        $output.StartsWith($source + '\', [System.StringComparison]::OrdinalIgnoreCase) -or
        ($Disjoint -and $source.StartsWith($output + '\', [System.StringComparison]::OrdinalIgnoreCase))) {
        throw "Packaged runtime output overlaps the supplied package: $output"
    }
}

function Test-VerifiedPackagedGoBridge {
    param([Parameter(Mandatory = $true)][string]$BridgeDir)

    # This is an acceptance input, never a runtime override. Do not repair a Go package with Node.
    $pin = $env:NLINK_ACCEPTANCE_GO_BRIDGE_SHA256
    if (-not $pin -and -not (Test-Path -LiteralPath (Join-Path $BridgeDir 'nkn-bridge.exe')) -and
        -not (Test-Path -LiteralPath (Join-Path $BridgeDir 'THIRD-PARTY-NOTICES.txt'))) {
        $manifestPath = Join-Path $BridgeDir 'bridge-manifest.json'
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { return $false }
        Assert-PackagedNknPathNoReparsePoint -Path $manifestPath
        $json = Get-Content -LiteralPath $manifestPath -Raw -ErrorAction Stop
        if ($json -notmatch '"engine"\s*:\s*"go"') { return $false }
    }
    if ($pin -notmatch '^[a-f0-9]{64}$') {
        throw 'Go acceptance requires the independent NLINK_ACCEPTANCE_GO_BRIDGE_SHA256 artifact pin.'
    }
    Assert-PackagedNknPathNoReparsePoint -Path $BridgeDir -Recurse
    . (Join-Path $PSScriptRoot '../build/GoBridgeBundle.ps1')
    $appVersion = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../VERSION') -Raw).Trim()
    Assert-GoBridgeBundle -BridgeDir $BridgeDir -ExpectedAppVersion $appVersion -ExpectedSha256 $pin
    return $true
}

function Assert-PackagedNknBridgeRuntime {
    param([Parameter(Mandatory = $true)][string]$BridgeDir)

    if (Test-VerifiedPackagedGoBridge -BridgeDir $BridgeDir) { return }
    Assert-PackagedNknPathNoReparsePoint -Path $BridgeDir -Recurse
    foreach ($name in @('index.js', 'node.exe', 'bridge-manifest.json',
            'bridge-dependencies.json', 'package.json', 'package-lock.json')) {
        $requiredPath = Join-Path $BridgeDir $name
        if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
            throw "NKN bridge runtime is incomplete; missing '$requiredPath'."
        }
    }
}
