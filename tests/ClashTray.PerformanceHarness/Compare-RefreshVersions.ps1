[CmdletBinding()]
param([ValidateRange(1, 20)][int]$Rounds = 2)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$root = Join-Path $repo "artifacts/refresh-comparison-$([Guid]::NewGuid().ToString('N'))"
$envBefore = $env:DOTNET_TieredCompilation
$versions = [ordered]@{
    '--controller-refresh' = @('88c4f8f', '980bcca', '4362793')
    '--state-updates' = @('754377a', 'fce8c29', '4362793')
}
function Get-Median([double[]]$Values) {
    $ordered = @($Values | Sort-Object)
    $middle = $ordered.Count -shr 1
    if ($ordered.Count % 2) { return $ordered[$middle] }
    return ($ordered[$middle - 1] + $ordered[$middle]) / 2
}

$null = New-Item -ItemType Directory -Path $root
try {
    $binaries = @{}
    foreach ($revision in ($versions.Values | ForEach-Object { $_ } | Sort-Object -Unique)) {
        $dir = Join-Path $root $revision
        $zip = "$dir.zip"
        git -C $repo archive --format=zip -o $zip $revision -- .editorconfig Directory.Build.props Directory.Packages.props global.json src/ClashTray.Core src/ClashTray.Contracts tests/ClashTray.PerformanceHarness tests/Shared packaging/mihomo-release.json
        if ($LASTEXITCODE) { throw "Missing Git history for $revision" }
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $dir)
        $project = Join-Path $dir 'tests/ClashTray.PerformanceHarness'
        $build = @(dotnet build $project -c Release -p:RestoreLockedMode=true -v:q)
        if ($LASTEXITCODE) { throw "Build failed for $revision`n$($build -join "`n")" }
        $binaries[$revision] = (Get-Item "$project/bin/Release/net*/ClashTray.PerformanceHarness.dll").FullName
    }

    $env:DOTNET_TieredCompilation = '0'
    $samples = foreach ($flag in $versions.Keys) {
        $cases = if ($flag -eq '--controller-refresh') { 'controller/None','controller/Metrics' }
            else { 'state/none','state/short','state/urls','state/resources','state/replace-one','state/replace-both' }
        for ($pass = 0; $pass -lt 3 * $Rounds; $pass++) {
            for ($offset = 0; $offset -lt 3; $offset++) {
                $revision = $versions[$flag][($pass + $offset) % 3]
                $lines = @(dotnet $binaries[$revision] $flag)
                if ($LASTEXITCODE -or $lines.Count -ne $cases.Count) { throw "Failed benchmark $revision $flag" }
                foreach ($i in 0..($lines.Count - 1)) {
                    if ($lines[$i] -cnotmatch '^(\S+) batch=\d+ ns/op median=([0-9.]+) p95=([0-9.]+) bytes/op=(\d+)$' -or $Matches[1] -cne $cases[$i]) {
                        throw "Unexpected output for $revision $($lines[$i])"
                    }
                    [pscustomobject]@{ Case=$Matches[1]; Revision=$revision; Median=[double]$Matches[2]; P95=[double]$Matches[3]; Bytes=[long]$Matches[4] }
                }
            }
        }
    }
    foreach ($group in ($samples | Group-Object Case,Revision)) {
        if ($group.Count -ne 3 * $Rounds) { throw "Missing observations for $($group.Name)" }
        [pscustomobject]@{
            Case=$group.Group[0].Case
            Revision=$group.Group[0].Revision
            Processes=$group.Count
            MedianNs=Get-Median $group.Group.Median
            P95Ns=Get-Median $group.Group.P95
            Bytes=Get-Median $group.Group.Bytes
        }
    }
} finally {
    $env:DOTNET_TieredCompilation = $envBefore
    Remove-Item -LiteralPath $root -Recurse -Force
}
