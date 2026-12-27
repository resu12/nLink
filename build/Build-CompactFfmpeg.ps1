# Windows x64 candidate. Return the verified directory, keeping compiler output off the success stream.
param(
    [Parameter(Mandatory)][string]$SourceArchive,
    [Parameter(Mandatory)][string]$ToolchainBin,
    [Parameter(Mandatory)][string]$WinpthreadsLicense,
    [string]$GitTools = "$env:ProgramFiles/Git/usr/bin"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pins = Import-PowerShellDataFile "$PSScriptRoot/ffmpeg-h264-win-x64.psd1"
$tools = (Resolve-Path -LiteralPath $ToolchainBin).Path
$GitTools = (Resolve-Path -LiteralPath $GitTools).Path
$work = Join-Path $PSScriptRoot "../artifacts/ffmpeg-h264/$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path "$work/build" | Out-Null
$out = (New-Item -ItemType Directory -Path "$work/ffmpeg").FullName
Copy-Item -LiteralPath $WinpthreadsLicense -Destination "$out/COPYING.winpthreads"
if ((Get-FileHash -LiteralPath "$out/COPYING.winpthreads").Hash -ne $pins['COPYING.winpthreads']) {
    throw 'Expected MinGW-w64 14.0.0 winpthreads COPYING.'
}
$archive = "$work/ffmpeg-7.1.6.tar.xz"
Copy-Item -LiteralPath $SourceArchive -Destination $archive
if ((Get-FileHash -LiteralPath $archive).Hash -ne 'D1406DEA139DBA8B99409D78222272FE25FE30CC5DAD7E11C70874F45E4ED17F') {
    throw 'Expected the signed upstream FFmpeg 7.1.6 archive.'
}
& "$env:SystemRoot/System32/tar.exe" -xf $archive -C $work | Out-Host
if ($LASTEXITCODE) { throw 'FFmpeg extraction failed.' }

$saved = @{}
Push-Location "$work/build"
try {
    foreach ($key in 'PATH', 'MSYSTEM', 'CHERE_INVOKING', 'LC_ALL', 'SOURCE_DATE_EPOCH') {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    $env:PATH = "$tools;$GitTools;$env:SystemRoot/System32;$env:SystemRoot"
    $env:MSYSTEM = 'MINGW64'
    $env:CHERE_INVOKING = '1'
    $env:LC_ALL = 'C'
    $env:SOURCE_DATE_EPOCH = '1796161123'
    $options = @(
        '--target-os=mingw32', '--arch=x86_64', '--disable-everything', '--disable-autodetect',
        '--disable-network', '--disable-programs', '--disable-doc', '--disable-debug',
        '--disable-avformat', '--disable-avdevice', '--disable-avfilter', '--disable-postproc',
        '--disable-static', '--enable-shared', '--enable-avcodec', '--enable-avutil',
        '--enable-swscale', '--enable-swresample', '--enable-decoder=h264', '--enable-parser=h264',
        '--enable-x86asm', '--disable-pthreads', '--enable-w32threads',
        '--extra-ldflags=-static-libgcc', '--extra-ldflags=-Wl,--no-insert-timestamp'
    )
    & "$GitTools/bash.exe" --noprofile --norc ../ffmpeg-7.1.6/configure @options | Out-Host
    if ($LASTEXITCODE) { throw 'FFmpeg configure failed.' }

    # Use relative paths for native make. Link the MinGW clock helpers into avutil.
    $targets = foreach ($name in $pins.Keys -like '*.dll') { "lib$($name.Split('-')[0])/$name" }
    & "$tools/mingw32-make.exe" -j6 -f ../ffmpeg-7.1.6/Makefile SHELL=sh SRC_PATH=../ffmpeg-7.1.6 `
        SRC_LINK=../ffmpeg-7.1.6 'EXTRALIBS=-l:libwinpthread.a' @targets | Out-Host
    if ($LASTEXITCODE) { throw 'FFmpeg build failed.' }

    foreach ($target in $targets) {
        & "$tools/strip.exe" --strip-unneeded -o "$out/$(Split-Path -Leaf $target)" $target | Out-Host
        if ($LASTEXITCODE) { throw "Cannot strip $target." }
    }
    Copy-Item -LiteralPath ../ffmpeg-7.1.6/COPYING.LGPLv2.1 -Destination $out
}
finally {
    Pop-Location
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
}
foreach ($name in $pins.Keys) {
    if ((Get-FileHash -LiteralPath "$out/$name").Hash -ne $pins[$name]) { throw "Unexpected FFmpeg build: $name" }
}
Write-Host "[nLink] Verified compact FFmpeg: $out"
return $out
