[CmdletBinding()]
param(
    [string]$ManifestPath = (Join-Path $PSScriptRoot 'mihomo-release.json')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$headers = @{ Accept = 'application/vnd.github+json' }
if ($env:GH_TOKEN) {
    $headers.Authorization = "Bearer $env:GH_TOKEN"
}
$release = Invoke-RestMethod -Uri 'https://api.github.com/repos/MetaCubeX/mihomo/releases/latest' `
    -Headers $headers -MaximumRedirection 0 -TimeoutSec 60
$tag = $release.tag_name
if (
    $release.draft -isnot [bool] -or $release.draft -or
    $release.prerelease -isnot [bool] -or $release.prerelease -or
    $tag -isnot [string] -or $tag -cnotmatch '\Av(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}\z' -or
    $release.assets -isnot [array]
) {
    throw 'Expected a stable Mihomo release with a vX.Y.Z tag and an asset list.'
}

$name = "mihomo-windows-amd64-$tag.zip"
$assets = @($release.assets | Where-Object {
    $_.name -is [string] -and $name.Equals($_.name, [StringComparison]::Ordinal)
})
if ($assets.Count -ne 1 -or $assets[0].state -isnot [string] -or $assets[0].state -cne 'uploaded') {
    throw "Expected exactly one uploaded Mihomo asset named $name."
}
$digest = $assets[0].digest
if ($digest -isnot [string] -or $digest -cnotmatch '\Asha256:([0-9a-fA-F]{64})\z') {
    throw "Missing or invalid official SHA-256 digest for $name."
}

$manifest = [ordered]@{
    version = $tag
    windowsAmd64Sha256 = $Matches[1].ToLowerInvariant()
}
$manifest | ConvertTo-Json | Set-Content -LiteralPath $ManifestPath -Encoding utf8
Write-Host "Resolved $name ($digest)"
