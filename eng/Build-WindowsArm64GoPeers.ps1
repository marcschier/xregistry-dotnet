# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

param(
    [Parameter(Mandatory)][string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

$env:GOENV = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOWORK = 'off'
$env:GOFLAGS = '-mod=readonly'
$env:CGO_ENABLED = '0'
if ((go version) -notmatch '\bgo1\.27\.2 windows/(amd64|arm64)$') {
    throw 'The Windows peer build requires Go 1.27.2.'
}

$work = [IO.Path]::GetFullPath($WorkDirectory)
New-Item -ItemType Directory -Path $work | Out-Null
$revision = 'e65f9411a56b19076a0dfde1fb4a59414bdf642c'
$sourceDigest = '78bd15071b594b62d352ed252727cb40dc7117a2b38d3b194b91f7e0fb4ce709'
$archive = Join-Path $work 'mediamtx.tar.gz'
curl.exe --fail --silent --show-error --location --proto '=https' --proto-redir '=https' `
    --max-time 120 --retry 3 "https://codeload.github.com/bluenviron/mediamtx/tar.gz/$revision" --output $archive
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $sourceDigest) {
    throw 'The pinned MediaMTX source archive digest does not match.'
}
tar.exe -xzf $archive -C $work
$source = Join-Path $work "mediamtx-$revision"
$mediamtx = Join-Path $work 'mediamtx.exe'
$turn = Join-Path $work 'turn-peer.exe'

Push-Location -LiteralPath $source
try {
    # This upstream generator verifies the embedded HLS asset against its checked-in hash.
    go generate ./internal/servers/hls
    # The source archive has no .git directory for the upstream tag generator.
    [IO.File]::WriteAllText((Join-Path $source 'internal\core\VERSION'), 'v1.21.4')
    $env:GOOS = 'windows'
    $env:GOARCH = 'arm64'
    go build -buildvcs=false -trimpath -o $mediamtx .
    go mod verify
}
finally { Pop-Location }

Push-Location -LiteralPath (Join-Path $PSScriptRoot 'turn-peer')
try {
    go build -buildvcs=false -trimpath -o $turn .
    go mod verify
}
finally { Pop-Location }

foreach ($peer in @($mediamtx, $turn)) {
    $metadata = (go version -m $peer) -join "`n"
    if ($metadata -notmatch '(?m)\bGOOS=windows$' -or
        $metadata -notmatch '(?m)\bGOARCH=arm64$' -or $metadata -notmatch '(?m)\bCGO_ENABLED=0$') {
        throw "The built peer is not a native Windows Arm64 executable: $peer."
    }
}
