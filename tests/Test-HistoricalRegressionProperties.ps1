[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [string]$TargetedDirectory,
    [string]$Catalog = (Join-Path $PSScriptRoot '../docs/regression-properties-2026-12-13.md')
)

$ErrorActionPreference = 'Stop'
# Use the original revision check and its strict testId / class / method resolution.
$original = @(. (Join-Path $PSScriptRoot 'Measure-HistoricalRegressionCoverage.ps1') -ResultsDirectory $ResultsDirectory)
$passed = Read-PassedMethods $ResultsDirectory
$current = if ($TargetedDirectory) { Read-PassedMethods $TargetedDirectory } else { $passed }
$expected = @{}
foreach ($item in $original) { $expected.Add($item.Commit, $item) }
if ($expected.Count -ne 111) { throw 'Expected 111 historical fixes.' }

$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$properties = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$updated = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$counts = @{'性质'=0; '本轮性质'=0; '矩阵'=0; '缺口'=0; '外部'=0}
foreach ($line in Get-Content -LiteralPath $Catalog) {
    if (!$line.StartsWith('|') -or $line.StartsWith('| 提交 |') -or $line.StartsWith('|---')) { continue }
    if ($line -cnotmatch '^\| `([a-f0-9]{7})` \| (性质|本轮性质|矩阵|缺口|外部) \| (?:`([A-Za-z][A-Za-z0-9_]*)`|—) \| [^|\s][^|]* \|$') {
        throw "Malformed property row: $line"
    }
    $revision, $kind, $methodName = $Matches[1], $Matches[2], $Matches[3]
    if (!$expected.ContainsKey($revision)) { throw "Unexpected fix $revision." }
    if (!$seen.Add($revision)) { throw "Duplicate fix $revision." }
    $counts[$kind]++
    if (($kind -eq '外部') -ne ($expected[$revision].Methods.Count -eq 0)) { throw "Wrong external classification for $revision." }
    if ($kind -eq '外部') {
        if ($methodName) { throw "Unexpected test for external check $revision." }
        continue
    }
    if (!$methodName) { throw "Missing method for $revision." }
    $results = if ($kind -eq '本轮性质') { $current } else { $passed }
    $resolvedMethod = (Get-PassedMethod $results $methodName $revision).Method
    if ($kind -eq '本轮性质') { [void]$updated.Add($resolvedMethod) }
    if ($kind -in '性质', '本轮性质') { [void]$properties.Add($resolvedMethod) }
}
$absent = @($expected.Keys | Where-Object { !$seen.Contains($_) })
if ($absent.Count) { throw "Missing fixes: $($absent -join ', ')." }
[pscustomobject]@{
    Fixes = $seen.Count
    ExistingPropertyRows = $counts['性质']
    UpdatedPropertyRows = $counts['本轮性质']
    DistinctPropertyMethods = $properties.Count
    UpdatedMethods = $updated.Count
    ScenarioMatrices = $counts['矩阵']
    Gaps = $counts['缺口']
    External = $counts['外部']
}
