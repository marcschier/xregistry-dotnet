# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64')]
    [string]$RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$platform = if ($IsWindows) { 'win' } elseif ($IsLinux) { 'linux' } else { throw 'Windows or Linux is required.' }
if ($RuntimeIdentifier -ne "$platform-$architecture") {
    throw 'Native sample qualification must execute on the selected OS architecture.'
}
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$output = Join-Path $repository "artifacts\client-native\$RuntimeIdentifier"
$build = Join-Path $output ("build-" + [Guid]::NewGuid().ToString('N'))
$project = Join-Path $repository 'samples\XRegistry.Client\XRegistry.Client.csproj'
$oldPath = $env:PATH
Push-Location $repository
try {
    if ($IsWindows) {
        $env:PATH = (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer') + ';' + $env:PATH
    }
    & dotnet publish $project -c Release -f net10.0 -r $RuntimeIdentifier -p:PublishAot=true -p:IsAotCompatible=true `
        -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true --artifacts-path $build -o $output --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'Native client sample publication failed.' }
    $name = if ($IsWindows) { 'XRegistry.Sample.Client.exe' } else { 'XRegistry.Sample.Client' }
    $controls = @(Get-ChildItem -LiteralPath (Join-Path $build 'bin') -Recurse -File -Filter 'XRegistry.Sample.Client.dll')
    if ($controls.Count -ne 1) { throw 'Expected exactly one managed client control from this build.' }
    & python (Join-Path $PSScriptRoot 'verify_client_sample.py') --rid $RuntimeIdentifier --client (Join-Path $output $name) `
        --managed-control $controls[0].FullName --report (Join-Path $output 'qualification.json')
    if ($LASTEXITCODE -ne 0) { throw 'Native client sample fixture qualification failed.' }
    Copy-Item -LiteralPath (Join-Path $output $name) -Destination (Join-Path $output 'native-executable.bin')
    Copy-Item -LiteralPath $controls[0].FullName -Destination (Join-Path $output 'managed-control.dll')
}
finally {
    Pop-Location
    $env:PATH = $oldPath
}
