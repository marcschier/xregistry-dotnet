# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

param(
    [Parameter(Mandatory)][ValidatePattern('^[1-9][0-9]*$')][string]$ArtifactId,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{64}$')][string]$ArtifactDigest
)

$ErrorActionPreference = 'Stop'
if (-not $env:GH_TOKEN -or -not $env:GITHUB_API_URL -or -not $env:GITHUB_REPOSITORY -or -not $env:GITHUB_RUN_ID) {
    throw 'The GitHub Actions run environment and an Actions read token are required.'
}

$uri = "$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/actions/runs/$env:GITHUB_RUN_ID/artifacts?per_page=100"
$headers = @{
    Authorization = "Bearer $env:GH_TOKEN"
    Accept = 'application/vnd.github+json'
}

for ($attempt = 1; $attempt -le 15; $attempt++) {
    $pages = Invoke-RestMethod -Uri $uri -Headers $headers -FollowRelLink -MaximumRedirection 0 -TimeoutSec 10
    $artifacts = @($pages | ForEach-Object { $_.artifacts } | Where-Object { "$($_.id)" -ceq $ArtifactId })
    if ($artifacts.Count -gt 0) {
        if ($artifacts.Count -ne 1 -or $artifacts[0].expired -ne $false -or
            $artifacts[0].digest -ine "sha256:$ArtifactDigest") {
            throw "Artifact $ArtifactId has invalid metadata or does not match the uploaded SHA-256 digest."
        }

        Write-Host "Artifact $ArtifactId is listed for workflow run $env:GITHUB_RUN_ID with the uploaded digest."
        return
    }

    if ($attempt -lt 15) {
        Start-Sleep -Seconds 2
    }
}

throw "Artifact $ArtifactId did not appear in the list for workflow run $env:GITHUB_RUN_ID after 15 attempts."
