# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64')]
    [string]$RuntimeIdentifier,
    [Parameter(Mandatory)]
    [string]$DataRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$platform = if ($IsWindows) { 'win' } elseif ($IsLinux) { 'linux' } else { throw 'Windows or Linux is required.' }
if ($RuntimeIdentifier -ne "$platform-$architecture") {
    throw 'The native server must execute on the selected OS architecture.'
}
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$project = Join-Path $repository 'samples\XRegistry.FileServer\XRegistry.FileServer.csproj'
$output = Join-Path $repository "artifacts\file-server-native\$RuntimeIdentifier"
$build = Join-Path $output ("build-" + [Guid]::NewGuid().ToString('N'))
$data = [IO.Path]::GetFullPath($DataRoot)
$oldPath = $env:PATH
Push-Location $repository
try {
    if ($IsWindows) {
        $env:PATH = (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer') + ';' + $env:PATH
    }
    & dotnet publish $project -c Release -f net10.0 -r $RuntimeIdentifier -p:PublishAot=true -p:IsAotCompatible=true `
        -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true --artifacts-path $build -o $output --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'Native file-server publication failed.' }
    $name = if ($IsWindows) { 'XRegistry.Sample.FileServer.exe' } else { 'XRegistry.Sample.FileServer' }
    $controls = @(Get-ChildItem -LiteralPath (Join-Path $build 'bin') -Recurse -File -Filter 'XRegistry.Sample.FileServer.dll')
    if ($controls.Count -ne 1) { throw 'Expected exactly one managed file-server control from this build.' }
    $evidence = Join-Path $output 'evidence'
    & python (Join-Path $PSScriptRoot 'verify_file_server.py') --rid $RuntimeIdentifier --server (Join-Path $output $name) `
        --managed-control $controls[0].FullName --data-root $data --output $evidence
    if ($LASTEXITCODE -ne 0) { throw 'Native durable HTTP server qualification failed.' }
    Copy-Item -LiteralPath (Join-Path $output $name) -Destination (Join-Path $evidence 'native-executable.bin')
    Copy-Item -LiteralPath $controls[0].FullName -Destination (Join-Path $evidence 'managed-control.dll')
}
finally {
    Pop-Location
    $env:PATH = $oldPath
}
