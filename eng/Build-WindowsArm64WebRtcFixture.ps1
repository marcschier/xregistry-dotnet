# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

param(
    [Parameter(Mandatory)][string]$WorkDirectory,
    [Parameter(Mandatory)][string]$BundleDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

python -c 'import sys, sysconfig; assert sys.version_info[:2] == (3, 13) and sysconfig.get_platform() == "win-arm64"'
$work = [IO.Path]::GetFullPath($WorkDirectory)
$bundle = [IO.Path]::GetFullPath($BundleDirectory)
$built = Join-Path $work 'built'
New-Item -ItemType Directory -Path $work, $bundle, $built | Out-Null
$buildLock = Join-Path $PSScriptRoot 'requirements-webrtc-arm64-build.lock'
$lockTool = Join-Path $PSScriptRoot 'lock-built-webrtc-wheels.py'
python -m venv "$work\builder"
$builder = Join-Path $work 'builder\Scripts\python.exe'
$env:PATH = "$(Split-Path -Parent $builder);$env:PATH"
& $builder -m pip install --require-hashes --only-binary=:all: -r $buildLock

$ffmpegName = 'ffmpeg-n8.1.3-1018-g945159fc5b-winarm64-gpl-shared-8.1'
$archives = @{
    'aiohttp-3.13.3.tar.gz' = @('https://files.pythonhosted.org/packages/50/42/32cf8e7704ceb4481406eb87161349abb46a57fee3f008ba9cb610968646/aiohttp-3.13.3.tar.gz', 'a949eee43d3782f2daae4f4a2819b2cb9b0c5d3b7f7a927067cc84dafdbb9f88')
    'av-16.1.0.tar.gz' = @('https://files.pythonhosted.org/packages/78/cd/3a83ffbc3cc25b39721d174487fb0d51a76582f4a1703f98e46170ce83d4/av-16.1.0.tar.gz', 'a094b4fd87a3721dacf02794d3d2c82b8d712c85b9534437e82a8a978c175ffd')
    'cryptography-50.0.2.tar.gz' = @('https://files.pythonhosted.org/packages/9d/af/182eb91b0df3fe75c4d9f26fe70684569566745f6ba7e5c9c73a862c5252/cryptography-50.0.2.tar.gz', '7b46165bb56eb4704e2eaaf86f3c940d19154535d9b0ca7d6d590b04060e00d5')
    'google_crc32c-1.9.0.tar.gz' = @('https://files.pythonhosted.org/packages/fa/25/9cb0c1c31c45b893eb8f11ae70b3f4309432d59b5acaebca5dbe791729a4/google_crc32c-1.9.0.tar.gz', '7b8c84c3d159ab6817fe3f74e6e6cef099c3f95dcec3abc0d8afb1404642efbe')
    'openssl-3.5.6.tar.gz' = @('https://github.com/openssl/openssl/releases/download/openssl-3.5.6/openssl-3.5.6.tar.gz', 'deae7c80cba99c4b4f940ecadb3c3338b13cb77418409238e57d7f31f2a3b736')
    "$ffmpegName.zip" = @("https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-11-30-12-45/$ffmpegName.zip", '7505a91e3e3c5a044e229c6ac44e059bb575e547c7f72a88a18b751e60e18745')
}
foreach ($file in ($archives.Keys | Sort-Object)) {
    $url, $digest = $archives[$file]
    $archive = Join-Path $work $file
    curl.exe --fail --silent --show-error --location --proto '=https' --proto-redir '=https' `
        --max-time 120 --retry 3 $url --output $archive
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $digest) {
        throw "WebRTC build input digest mismatch: $file."
    }
}

$wheelArgs = @('-m', 'pip', 'wheel', '--no-deps', '--no-index', '--no-build-isolation')
$env:AIOHTTP_NO_EXTENSIONS = '1'
$env:CRC32C_PURE_PYTHON = '1'
& $builder @wheelArgs --wheel-dir $bundle "$work\aiohttp-3.13.3.tar.gz" "$work\google_crc32c-1.9.0.tar.gz"
Remove-Item Env:AIOHTTP_NO_EXTENSIONS, Env:CRC32C_PURE_PYTHON

tar.exe -xf "$work\$ffmpegName.zip" -C $work
$ffmpeg = Join-Path $work $ffmpegName
$include = $env:INCLUDE
$libraries = $env:LIB
try {
    $env:INCLUDE = "$ffmpeg\include;$include"
    $env:LIB = "$ffmpeg\lib;$libraries"
    & $builder @wheelArgs --wheel-dir $built "$work\av-16.1.0.tar.gz"
}
finally {
    $env:INCLUDE = $include
    $env:LIB = $libraries
}
$av = @(Get-ChildItem -LiteralPath $built -Filter 'av-16.1.0-*.whl')
if ($av.Count -ne 1) { throw 'Expected a single PyAV wheel.' }
& $builder -m delvewheel repair --add-path "$ffmpeg\bin" -w $bundle $av[0].FullName

tar.exe -xzf "$work\openssl-3.5.6.tar.gz" -C $work
$openssl = Join-Path $work 'openssl'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.ARM64 -property installationPath
if (!$vs) { throw 'The Windows Arm64 MSVC toolchain is unavailable.' }
$devCmd = Join-Path $vs 'Common7\Tools\VsDevCmd.bat'
$configure = 'call "{0}" -arch=arm64 -host_arch=arm64 && perl Configure VC-WIN64-ARM no-asm no-shared no-tests --prefix="{1}" && nmake && nmake install_sw' -f $devCmd, $openssl
Push-Location -LiteralPath "$work\openssl-3.5.6"
try { cmd.exe /d /c $configure }
finally { Pop-Location }
$env:OPENSSL_DIR = $openssl
$env:OPENSSL_STATIC = '1'
$env:CARGO_BUILD_TARGET = 'aarch64-pc-windows-msvc'
& $builder @wheelArgs --wheel-dir $bundle "$work\cryptography-50.0.2.tar.gz"

$lock = Join-Path $bundle 'runtime.lock'
& $builder -B $lockTool $bundle $lock
python -m venv "$work\preflight"
$python = Join-Path $work 'preflight\Scripts\python.exe'
& $python -m pip install --require-hashes --only-binary=:all: --find-links $bundle -r $lock
& $python -c 'from aiortc import RTCPeerConnection; from av import Codec; from cryptography.hazmat.backends.openssl.backend import backend; import aiohttp, google_crc32c; assert google_crc32c.value(b"123456789") == 0xe3069283; Codec("libx264", "w"); assert "OpenSSL 3.5.6" in backend.openssl_version_text()'
& $python -B (Join-Path $PSScriptRoot 'check-webrtc-video-peer.py') 'video/H264'

@(
    foreach ($file in ($archives.Keys | Sort-Object)) { "$($archives[$file][1])  $file  $($archives[$file][0])" }
    (& $python --version)
    (rustc --version)
    "build-lock-sha256=$((Get-FileHash -LiteralPath $buildLock -Algorithm SHA256).Hash)"
) | Set-Content -LiteralPath (Join-Path $bundle 'build-provenance.txt') -Encoding utf8
