param(
    [Parameter(Mandatory)][string]$StageDir,
    [Parameter(Mandatory)][string]$ZipPath,
    [Parameter(Mandatory)][string]$ExpectedGoBridgeSha256,
    [string]$ExpectedAppVersion = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '../VERSION') -Raw).Trim()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'GoBridgeBundle.ps1')

function Read-Payload([string]$Dir) {
    foreach ($file in Get-ChildItem -LiteralPath $Dir -Recurse -File -Force) {
        $path = [IO.Path]::GetRelativePath($Dir, $file.FullName)
        "$path|$(Get-GoBridgeHash $file.FullName)"
    }
}

function Assert-SelfTest([string]$Dir, [bool]$ExpectDrift) {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $Dir 'nLink.exe'), '--self-test')
    $start.WorkingDirectory = $Dir
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    [void]$start.EnvironmentVariables.Remove('NLINK_TRANSPORT')
    $child = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if (!$child.WaitForExit(20000)) {
            $child.Kill($true)
            throw 'Packaged bridge self-test timed out.'
        }
        $output = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        if ($ExpectDrift) {
            if ($child.ExitCode -ne 1 -or $errors -notmatch 'failed integrity verification' -or
                $output -match '(?m)^(PASS|Node:|Go:)') {
                throw 'Expected pre-launch integrity rejection for the modified Go bundle.'
            }
        }
        elseif ($child.ExitCode -ne 0 -or $output -notmatch '(?m)^Go: .+nkn-bridge\.exe\r?$' -or
            $output -cnotmatch '(?m)^Transport: NKN \(auto\)\r?$' -or
            $output -notmatch '(?m)^PASS\r?$' -or $output -match '(?m)^Node:') {
            throw "Expected the packaged Go bridge self-test to pass (exit $($child.ExitCode)). $errors"
        }
    }
    finally { $child.Dispose() }
}

$stage = (Resolve-Path -LiteralPath $StageDir).Path
$temp = [IO.Directory]::CreateTempSubdirectory('nlink-offline-portable-')
try {
    [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $ZipPath).Path, $temp.FullName)
    $files = @(Read-Payload $stage)
    $extracted = @(Read-Payload $temp.FullName)
    if (Compare-Object -ReferenceObject $files -DifferenceObject $extracted -CaseSensitive) {
        throw 'Portable ZIP contents differ from the installer stage.'
    }
    & (Join-Path $PSScriptRoot 'verify-package-manifest.ps1') -StageDir $temp.FullName -BridgeEngine Go `
        -ExpectedAppVersion $ExpectedAppVersion -ExpectedGoBridgeSha256 $ExpectedGoBridgeSha256
    Assert-SelfTest $temp.FullName $false

    # Change only a throwaway copy. A matching adjacent manifest is not the app's pin.
    $bridge = Join-Path $temp.FullName 'bridge/win-x64'
    $image = Join-Path $bridge 'nkn-bridge.exe'
    $manifestPath = Join-Path $bridge 'bridge-manifest.json'
    [IO.File]::AppendAllText($image, 'drift')
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $manifest.bridgeExecutableSha256 = Get-GoBridgeHash $image
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
    Assert-SelfTest $temp.FullName $true
    Write-Host "Go portable verified: $($files.Count) files, offline hello/ping/shutdown and image + manifest drift rejection."
}
finally {
    if ((Resolve-Path -LiteralPath $temp.FullName).Path -ne $temp.FullName) { throw 'Temporary directory changed.' }
    Remove-Item -LiteralPath $temp.FullName -Recurse -Force
}
