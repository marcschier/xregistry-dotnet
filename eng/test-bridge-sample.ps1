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
    throw 'The native bridge must execute on the selected OS architecture.'
}
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$sample = Join-Path $repository 'samples\XRegistry.FederationBridge'
$output = Join-Path $repository "artifacts\bridge-native\$RuntimeIdentifier"
$build = Join-Path $output ("build-" + [Guid]::NewGuid().ToString('N'))
$oldPath = $env:PATH
Push-Location $repository
try {
    if ($IsWindows) {
        $env:PATH = (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer') + ';' + $env:PATH
    }
    & dotnet publish (Join-Path $sample 'XRegistry.FederationBridge.csproj') -c Release -f net10.0 `
        -r $RuntimeIdentifier -p:PublishAot=true -p:IsAotCompatible=true -p:TrimmerSingleWarn=false `
        -p:IlcTreatWarningsAsErrors=true --artifacts-path $build -o $output --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'Native federation bridge publication failed.' }
    $name = if ($IsWindows) { 'XRegistry.FederationBridge.exe' } else { 'XRegistry.FederationBridge' }
    $controls = @(Get-ChildItem -LiteralPath (Join-Path $build 'bin') -Recurse -File -Filter 'XRegistry.FederationBridge.dll')
    if ($controls.Count -ne 1) { throw 'Expected exactly one managed bridge control from this build.' }
    $evidence = Join-Path $output 'evidence'
    & pwsh -NoProfile -File (Join-Path $sample 'verify-native.ps1') -NativeHost (Join-Path $output $name) `
        -ManagedHost $controls[0].FullName -OutputDirectory $evidence
    if ($LASTEXITCODE -ne 0) { throw 'Native federation bridge execution or JIT negative control failed.' }
    Copy-Item -LiteralPath (Join-Path $output $name) -Destination (Join-Path $evidence 'native-executable.bin')
    Copy-Item -LiteralPath $controls[0].FullName -Destination (Join-Path $evidence 'managed-control.dll')
}
finally {
    Pop-Location
    $env:PATH = $oldPath
}
