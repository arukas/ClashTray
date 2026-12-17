[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Compiler,
    [Parameter(Mandatory)][string]$ResultsDirectory
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$root = [IO.Path]::GetFullPath($ResultsDirectory)
if (Test-Path -LiteralPath $root) { throw "Use a fresh fixture directory: $root" }
$payload = Join-Path $root 'payload'
foreach ($part in 'App','Core','Dashboard','Geo') {
    $dir = New-Item -Path (Join-Path $payload $part) -ItemType Directory -Force
    [IO.File]::WriteAllText((Join-Path $dir.FullName 'fixture.txt'), 'compiler fixture')
}
[IO.File]::WriteAllText((Join-Path $payload 'Core/mihomo.manifest.json'), '{}')
[IO.File]::WriteAllText((Join-Path $payload 'Geo/GeoIP.dat'), 'compiler fixture')

$project = Join-Path $root 'VersionProbe.proj'
$results = foreach ($version in '0.3.12','0.3.12-rc.1') {
    $prefix = ($version -split '-',2)[0]
    [IO.File]::WriteAllText($project, "<Project><PropertyGroup><Version>$version</Version><VersionPrefix>$prefix</VersionPrefix></PropertyGroup></Project>")
    $product = & (Join-Path $repo 'packaging/Get-ProductVersion.ps1') -ProjectPath $project
    foreach ($variant in 'Full','NoCET') {
        $log = Join-Path $root "$version-$variant.log"
        & $Compiler "/DPackageVersion=$version" "/DPackageFileVersion=$($product.FileVersion)" "/DVariant=$variant" "/DPayloadRoot=$payload" "/DOutputDirectory=$root" "/DRepoRoot=$repo" (Join-Path $repo 'packaging/ClashTray.iss') *> $log
        if ($LASTEXITCODE -ne 0) { throw "Installer compilation failed. See $log" }
        $binary = Get-Item -LiteralPath (Join-Path $root "ClashTray-$version-win-x64-$variant.exe")
        $info = $binary.VersionInfo
        $actual = @($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart) -join '.'
        if ($actual -ne $product.FileVersion) { throw "Unexpected PE file version $actual for $($binary.Name)" }
        [pscustomobject]@{ File = $binary.Name; FileVersion = $actual }
    }
}
$results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'version-checks.json') -Encoding UTF8
$results
