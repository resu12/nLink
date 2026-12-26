# Shared with offline lock and staged-layout tests. Never select a runtime from PATH.
function Start-BridgeLock {
    param([string]$TargetDir, [ValidateSet('Node','Go')][string]$Engine)

    $dir = Join-Path $TargetDir 'bridge/win-x64'
    $file = if ($Engine -eq 'Go') { 'nkn-bridge.exe' } else { 'node.exe' }
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $dir $file))
    $start.WorkingDirectory = $dir
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    if ($Engine -eq 'Go') {
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.EnvironmentVariables['NLINK_BRIDGE_OWNER_PID'] = [string]$PID
    } else {
        $start.Arguments = '-e "setInterval(() => {}, 60000);"'
    }

    $process = [Diagnostics.Process]::Start($start)
    try {
        if ($Engine -eq 'Go') {
            $process.StandardInput.WriteLine('{"cmd":"ping","id":"lock"}')
            $process.StandardInput.Flush()
            $reply = $process.StandardOutput.ReadLineAsync()
            if (!$reply.Wait(5000)) { throw 'Installed Go bridge ping timed out.' }
            $pong = $reply.Result | ConvertFrom-Json
            if ($pong.type -cne 'pong' -or $pong.id -cne 'lock') { throw 'Go bridge ping failed.' }
            # Periodic queue summaries must not fill stdout during the lock check.
            [void]$process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        }
        if ($process.WaitForExit(750)) { throw "Bridge lock exited early: $file" }
        return $process
    }
    catch {
        Stop-TestProcess $process
        throw
    }
}

function Stop-TestProcess($Process) {
    if (!$Process) { return }
    try {
        if (!$Process.HasExited) {
            $Process.Kill()
            if (!$Process.WaitForExit(5000)) { throw 'Failed to stop the bridge lock process.' }
        }
    }
    finally { $Process.Dispose() }
}

function Assert-BridgeLockReleased($Process) {
    if (!$Process.WaitForExit(5000)) { throw 'Installer did not release its bridge process.' }
}

function Assert-GoInstalledLayout {
    param([string]$TargetDir, [string]$ReferenceStage, [string]$ExpectedGoBridgeSha256)

    & (Join-Path $PSScriptRoot 'verify-package-manifest.ps1') -StageDir $TargetDir -BridgeEngine Go `
        -ExpectedGoBridgeSha256 $ExpectedGoBridgeSha256
    $source = (Resolve-Path -LiteralPath $ReferenceStage).Path
    foreach ($file in Get-ChildItem -LiteralPath $source -Force -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
        $installed = Join-Path $TargetDir $relative
        if (!(Test-Path -LiteralPath $installed -PathType Leaf) -or
            (Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Installed payload differs from the verified portable: $relative"
        }
    }
}
