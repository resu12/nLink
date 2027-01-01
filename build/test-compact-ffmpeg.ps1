# Compare the normal app decoder with the verified Go portable, each in a fresh test host.
param(
    [string]$TestDir = 'tests/nLink.SmokeTests.ScreenShare/bin/Release/net10.0',
    [string]$StockDir = 'src/nLink.App/bin/Release/net10.0/ffmpeg',
    [string]$CompactDir = 'artifacts/go-candidate/portable/nLink/win-x64/ffmpeg',
    [string]$ResultsDir = 'artifacts/go-candidate/results/decoder'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pins = Import-PowerShellDataFile "$PSScriptRoot/ffmpeg-h264-win-x64.psd1"
$results = (New-Item -ItemType Directory -Path $ResultsDir).FullName
$temp = [IO.Directory]::CreateTempSubdirectory('nlink-decoder-')
$work = $temp.FullName
$test = 'NLink.SmokeTests.PackagedFfmpegTests.PackagedDecoder_ReplaysHelperPixelsAfterReset'
try {
    foreach ($profile in 'stock', 'compact') {
        $source = if ($profile -eq 'stock') { $StockDir } else { $CompactDir }
        $dir = Join-Path $work $profile
        Copy-Item -LiteralPath $TestDir -Destination $dir -Recurse
        if (Test-Path -LiteralPath "$dir/ffmpeg") { throw 'Expected an unstaged test output.' }
        Copy-Item -LiteralPath $source -Destination "$dir/ffmpeg" -Recurse
        foreach ($name in $pins.Keys) {
            if ($profile -eq 'stock' -and $name -notlike '*.dll') { continue }
            $hash = (Get-FileHash -LiteralPath "$dir/ffmpeg/$name").Hash
            if (($hash -eq $pins[$name]) -ne ($profile -eq 'compact')) {
                throw "Unexpected $profile decoder input: $name"
            }
        }

        dotnet vstest "$dir/NLink.SmokeTests.ScreenShare.dll" "--TestCaseFilter:FullyQualifiedName=$test" `
            "--ResultsDirectory:$results" "--Logger:trx;LogFileName=$profile.trx"
        if ($LASTEXITCODE) { throw "$profile decoder replay failed." }
        [xml]$run = Get-Content -LiteralPath "$results/$profile.trx" -Raw
        $counts = $run.TestRun.ResultSummary.Counters
        if ($counts.total -ne '1' -or $counts.passed -ne '1') { throw "Expected one passing $profile replay without skips." }
        $stdout = $run.TestRun.Results.UnitTestResult.Output.StdOut
        $rows = [regex]::Matches($stdout, '(?m)^\s*BGRA SHA256 in packet order: ([A-F0-9]{64}(?:,[A-F0-9]{64}){6})\s*$')
        if ($rows.Count -ne 1) { throw "Missing or ambiguous $profile pixel hashes." }
        $pixels = $rows[0].Groups[1].Value
        if ($profile -eq 'stock') { $reference = $pixels }
        elseif ($reference -cne $pixels) { throw 'Compact decoder pixels differ from the stock decoder.' }
    }
}
finally {
    if ($temp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $temp.Name.StartsWith('nlink-decoder-') -and (Resolve-Path -LiteralPath $work).Path -eq $work) {
        # Windows can retain a test-host DLL briefly after VSTest returns.
        for ($attempt = 0; ; $attempt++) {
            try {
                Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop
                break
            }
            catch [System.IO.IOException], [System.UnauthorizedAccessException] {
                if ($attempt -ge 20) { throw }
                Start-Sleep -Milliseconds 250
            }
        }
    }
}
Write-Host 'Decoder parity: seven ordered BGRA frame hashes match, including replay after reset.'
