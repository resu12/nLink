# Offline only: exercise the upgrade checks on a copy, never invoke Setup or an uninstaller.
param(
    [Parameter(Mandatory)][string]$StageDir,
    [Parameter(Mandatory)][string]$ExpectedGoBridgeSha256,
    [string]$NodeDir = (Join-Path $PSScriptRoot '../artifacts')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'BridgeUpgrade.ps1')

$node = Join-Path $NodeDir 'bridge/win-x64/node.exe'
if ((Get-FileHash -LiteralPath $node).Hash -ne 'e3be0545990c90995d7bf3a7af5d64af1f2e0fc1bbd9b79c27f7abc1e9676e50') {
    throw 'Expected the reference Node runtime.'
}

$temp = [IO.Directory]::CreateTempSubdirectory('nlink-bridge-upgrade-')
try {
    $dir = Join-Path $temp.FullName 'install location'
    Copy-Item -LiteralPath $StageDir -Destination $dir -Recurse
    Assert-GoInstalledLayout $dir $StageDir $ExpectedGoBridgeSha256
    $nodeLock = Start-BridgeLock $NodeDir Node
    try {
        if ($nodeLock.HasExited) { throw 'No reference Node lock.' }
    }
    finally { Stop-TestProcess $nodeLock }
    $goLock = Start-BridgeLock $dir Go
    try {
        try {
            Assert-BridgeLockReleased $goLock
            throw 'Accepted a live bridge after uninstall.'
        }
        catch {
            if ($_.Exception.Message -notlike 'Installer did not release*') { throw }
        }
        $goLock.StandardInput.WriteLine('{"cmd":"shutdown"}')
        $goLock.StandardInput.Flush()
        Assert-BridgeLockReleased $goLock
        if ($goLock.ExitCode -ne 0) { throw 'Go lock did not exit cleanly.' }
    }
    finally { Stop-TestProcess $goLock }

    $extra = Join-Path $dir 'bridge/win-x64/node.exe'
    New-Item -ItemType File -Path $extra | Out-Null
    try {
        Assert-GoInstalledLayout $dir $StageDir $ExpectedGoBridgeSha256
        throw 'Accepted a leftover Node image.'
    } catch { if ($_.Exception.Message -notlike 'Unexpected Go bridge entry: node.exe') { throw } }
    Remove-Item -LiteralPath $extra
    [IO.File]::AppendAllText((Join-Path $dir 'appsettings.json'), ' ')
    try {
        Assert-GoInstalledLayout $dir $StageDir $ExpectedGoBridgeSha256
        throw 'Accepted altered application configuration.'
    } catch { if ($_.Exception.Message -notlike 'Installed payload differs*appsettings.json') { throw } }
    Write-Host 'Offline upgrade checks passed: layout, Node and Go locks, release proof, leftover Node and changed payload.'
}
finally {
    if ((Resolve-Path -LiteralPath $temp.FullName).Path -ne $temp.FullName) { throw 'Temporary directory changed.' }
    Remove-Item -LiteralPath $temp.FullName -Recurse -Force
}
