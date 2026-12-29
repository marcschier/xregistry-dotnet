# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$Project,
    [ValidateRange(1, 32)]
    [int]$MaxParallelTestModules = 2,
    [switch]$NoBuild,
    [ValidateRange(1, [int]::MaxValue)]
    [int]$MaxParallelTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Push-Location (Join-Path $PSScriptRoot '..')
try {
    & python -m unittest discover -s (Join-Path $PSScriptRoot '..\tests\Tooling') -v
    if ($LASTEXITCODE -ne 0) { throw 'Repository tooling tests failed.' }

    & python (Join-Path $PSScriptRoot 'specification\manage.py') check
    if ($LASTEXITCODE -ne 0) { throw 'Pinned specification consistency failed.' }
    & python (Join-Path $PSScriptRoot 'sync_models.py') --check
    if ($LASTEXITCODE -ne 0) { throw 'Pinned model resource consistency failed.' }

    $arguments = @(
        'test', '-c', $Configuration, '--minimum-expected-tests', '1',
        '--zero-tests-policy', 'strict', '--no-ansi',
        '--max-parallel-test-modules', $MaxParallelTestModules
    )
    if ($Project) { $arguments += @('--project', $Project) }
    else { $arguments += @('--solution', 'XRegistry.slnx') }
    if ($NoBuild) { $arguments += '--no-build' }
    if ($PSBoundParameters.ContainsKey('MaxParallelTests')) {
        $arguments += @('--maximum-parallel-tests', $MaxParallelTests)
    }
    # SDK 11 otherwise applies --timeout to the entire run, not to each test application.
    $arguments += @('--', '--timeout', '5m')
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Managed tests failed or did not execute required cases.' }
}
finally {
    Pop-Location
}
