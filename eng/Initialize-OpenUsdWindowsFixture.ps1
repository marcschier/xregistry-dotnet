# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

param(
    [Parameter(Mandatory)][string]$InstallDirectory,
    [Parameter(Mandatory)][string]$EnvironmentDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$install = (Resolve-Path -LiteralPath $InstallDirectory).Path
$modulePath = Join-Path $install 'lib\python'
if (!(Test-Path -LiteralPath (Join-Path $modulePath 'pxr') -PathType Container)) {
    throw 'The OpenUSD fixture does not contain its Python modules.'
}
python -m venv --without-pip $EnvironmentDirectory
if ($LASTEXITCODE -ne 0) { throw 'Could not create the OpenUSD fixture Python environment.' }

$peer = Join-Path $EnvironmentDirectory 'Scripts\python.exe'
$sitePackages = Join-Path $EnvironmentDirectory 'Lib\site-packages'
$directories = @('lib', 'bin', 'tbb\bin') | ForEach-Object { Join-Path $install $_ } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Container }
$paths = ConvertTo-Json -InputObject @($directories) -Compress -EscapeHandling EscapeNonAscii
$pythonPath = ConvertTo-Json -InputObject $modulePath -Compress -EscapeHandling EscapeNonAscii
$configuration = "import os, sys; sys.path.append($pythonPath); sys._xregistry_usd_dlls = [os.add_dll_directory(path) for path in $paths]"
Set-Content -LiteralPath (Join-Path $sitePackages 'xregistry_openusd.pth') -Value $configuration -Encoding ascii
& $peer -c @'
import sys, sysconfig
from pathlib import Path
from pxr import Sdf, Usd
expected = Path(sys.argv[1]).resolve()
if (sysconfig.get_platform() != "win-arm64" or Usd.GetVersion() != (0, 26, 5)
        or not Path(Usd.__file__).resolve().is_relative_to(expected)
        or not Sdf.Layer.CreateAnonymous("fixture.usda")):
    raise SystemExit("Expected the bundled native Windows Arm64 OpenUSD 26.5 fixture.")
'@ $modulePath
if ($LASTEXITCODE -ne 0) { throw 'The Windows Arm64 OpenUSD fixture failed its Python preflight.' }
if ($env:GITHUB_ENV) { "XREGISTRY_TEST_OPENUSD_PYTHON=$peer" >> $env:GITHUB_ENV }
