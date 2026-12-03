# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

function Assert-EmbeddingSourceFingerprint {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [psobject]$Before,
        [Parameter(Mandatory)]
        [psobject]$After,
        [Parameter(Mandatory)]
        [string]$Phase
    )

    foreach ($manifest in @($Before, $After)) {
        $version = $manifest.PSObject.Properties['schemaVersion']
        $hash = $manifest.PSObject.Properties['sha256']
        if ($null -eq $version -or
            ($version.Value -isnot [int] -and $version.Value -isnot [long]) -or
            $version.Value -ne 2 -or $null -eq $hash -or
            $hash.Value -isnot [string] -or $hash.Value -cnotmatch '\A[a-f0-9]{64}\z') {
            throw 'Embedding source fingerprint is invalid.'
        }
    }
    if (![StringComparer]::Ordinal.Equals($Before.sha256, $After.sha256)) {
        throw "Source inputs changed during $Phase."
    }
}
