param([Parameter(Mandatory)][string]$RepositoryRoot, [Parameter(Mandatory)][string]$Fixture)
$ErrorActionPreference = 'Stop'

Set-Location -LiteralPath $Fixture
$output = New-Item -ItemType Directory -Path release-output
$env:RUNNER_TEMP = $Fixture
$env:GITHUB_REPOSITORY = 'fixture/ClashTray'
$env:GITHUB_SHA = '0000000000000000000000000000000000000001'
$env:RELEASE_NOTES_PATH = Join-Path $Fixture 'changes.md'
Set-Content -LiteralPath $env:RELEASE_NOTES_PATH -Value 'Fixture changelog.'
$manifest = '{"mihomo":{"version":"v1.0.0"},"metacubexd":{"version":"v1.1.0"},"clashTrayVersion":"fixture"}'
# Exercise the production resolver offline, leaving the repository pin untouched.
$pin = Join-Path $Fixture 'mihomo-release.json'
$resolver = Join-Path $RepositoryRoot 'packaging/Update-MihomoRelease.ps1'
function Invoke-RestMethod($Uri, $Headers, $MaximumRedirection, $TimeoutSec) {
    if ($Uri -cne 'https://api.github.com/repos/MetaCubeX/mihomo/releases/latest') { throw "Unexpected URI $Uri" }
    return $release
}
$asset = @{ name = 'mihomo-windows-amd64-v2.3.4.zip'; state = 'uploaded'; digest = 'sha256:' + ('AB' * 32) }
$variant = @{ name = 'mihomo-windows-amd64-compatible-v2.3.4.zip'; state = 'uploaded'; digest = 'sha256:' + ('cd' * 32) }
$release = @{ tag_name = 'v2.3.4'; draft = $false; prerelease = $false; assets = @($variant, $asset) }
& $resolver -ManifestPath $pin
$valid = Get-Content -LiteralPath $pin -Raw
$resolved = $valid | ConvertFrom-Json
if ($resolved.version -cne 'v2.3.4' -or $resolved.windowsAmd64Sha256 -cne ('ab' * 32)) { throw 'Incorrect Mihomo pin' }
$originalAsset = $asset
$originalRelease = $release
foreach ($change in @(
    { $release.draft = $true },
    { $release.prerelease = $true },
    { $release.tag_name = 'v2.3.4-rc.1' },
    { $release.assets = @($variant) },
    { $release.assets = @($asset, $asset) },
    { $asset.name = $asset.name.ToUpperInvariant() },
    { $asset.name = @($asset.name) },
    { $asset.state = 'new' },
    { $asset.state = @('uploaded') },
    { $asset.Remove('digest') },
    { $asset.digest = $null },
    { $asset.digest = 'sha512:' + ('ab' * 32) },
    { $asset.digest = 'sha256:' + ('a' * 63) },
    { $asset.digest = 'sha256:' + ('g' * 64) }
)) {
    $asset = $originalAsset.Clone()
    $release = $originalRelease.Clone()
    $release.assets = @($asset)
    & $change
    $rejected = $false
    try { & $resolver -ManifestPath $pin } catch { $rejected = $true }
    if (!$rejected -or (Get-Content -LiteralPath $pin -Raw) -cne $valid) { throw "Failed to reject $change safely" }
}
Remove-Item Function:Invoke-RestMethod

$project = Join-Path $Fixture 'VersionProbe.proj'
foreach ($version in '0.3.9', '1.21.300-alpha.1', '10.0.12-rc.7') {
    $prefix = ($version -split '-', 2)[0]
    Set-Content -LiteralPath $project -Value "<Project><PropertyGroup><Version>$version</Version><VersionPrefix>$prefix</VersionPrefix></PropertyGroup></Project>"
    $product = & (Join-Path $RepositoryRoot 'packaging/Get-ProductVersion.ps1') -ProjectPath $project
    if ($product.FileVersion -ne "$prefix.0" -or $product.Version -ne $version) { throw "Installer version mismatch for $version" }

    $override = & (Join-Path $RepositoryRoot 'packaging/Get-ProductVersion.ps1') -ProjectPath $project -PackageVersion "$prefix-override.1"
    if ($override.FileVersion -ne "$prefix.0" -or $override.Version -ne "$prefix-override.1") { throw "Incorrect override for $version" }

    $env:RELEASE_VERSION = $version
    $assets = @('release-manifest.json', 'SHA256SUMS.txt', 'mihomo-v1.0.0-source.tar.gz')
    foreach ($variant in 'Full', 'NoCET') {
        $name = "ClashTray-$version-win-x64-$variant"
        $assets += "$name.exe", "$name.sha256"
    }
    foreach ($asset in $assets) { Set-Content -LiteralPath (Join-Path $output.FullName $asset) -Value $manifest }

    foreach ($ref in 'main', 'release/candidate', "v$version") {
        $env:RELEASE_REF = $ref
        $arguments = @(& (Join-Path $RepositoryRoot 'packaging/Get-ReleaseArguments.ps1'))
        $tag = $arguments[0]
        $targetIndex = [array]::IndexOf($arguments, '--target')
        if ($tag -ne "v$version" -or $targetIndex -lt 0 -or $arguments[$targetIndex+1] -ne $env:GITHUB_SHA -or $arguments -contains '--verify-tag') {
            throw "Incorrect release target for $ref and $version"
        }
        if (($arguments -contains '--prerelease') -ne $version.Contains('-')) { throw "Prerelease mismatch for $version" }
        $notes = Get-Content -LiteralPath (Join-Path $Fixture 'clashtray-release-notes.md') -Raw
        foreach ($asset in $assets) {
            $assetPath = Join-Path $output.FullName $asset
            $url = "https://github.com/fixture/ClashTray/releases/download/$tag/$asset"
            if ($arguments -notcontains $assetPath -or !$notes.Contains($url)) { throw "Link and upload disagree for $url" }
        }
    }
    foreach ($asset in $assets) { Remove-Item -LiteralPath (Join-Path $output.FullName $asset) }
}

# MSBuild may set Version explicitly, independently of VersionPrefix.
Set-Content -LiteralPath $project -Value '<Project><PropertyGroup><Version>2.1.3-rc.1</Version><VersionPrefix>1.0.0</VersionPrefix></PropertyGroup></Project>'
$product = & (Join-Path $RepositoryRoot 'packaging/Get-ProductVersion.ps1') -ProjectPath $project
if ($product.FileVersion -ne '2.1.3.0') { throw 'File version did not follow the effective MSBuild version.' }
