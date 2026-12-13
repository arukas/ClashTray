[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [string]$TargetedDirectory,
    [switch]$IncludeIncremental,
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
$sections = (Get-Content -Raw -LiteralPath $Catalog) -split '(?m)^## 基线后修复\r?$'
foreach ($line in $sections[0] -split '\r?\n') {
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
$extra = @{}
$extraMethods = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
if ($IncludeIncremental) {
    if ($sections.Count -ne 2) { throw 'Expected one incremental property table.' }
    $checker = Join-Path $PSScriptRoot 'Measure-HistoricalRegressionCoverage.ps1'
    foreach ($row in (& $checker -Incremental -IncrementalResultsDirectory $ResultsDirectory)) {
        $extra.Add($row.Commit, $row.Status)
    }
    foreach ($line in $sections[1] -split '\r?\n') {
        if (!$line.StartsWith('|') -or $line.StartsWith('| 提交 |') -or $line.StartsWith('|---')) { continue }
        if ($line -cnotmatch '^\| `([a-f0-9]{7})` \| (增量性质|静态) \| `([A-Za-z0-9_.-]+)`(?: × ([1-9][0-9]*))? \| [^|\s][^|]* \|$') {
            throw "Malformed incremental property row: $line"
        }
        $id, $kind, $method, $minimum = $Matches[1], $Matches[2], $Matches[3], [int]$Matches[4]
        if (!$extra.ContainsKey($id) -or !$seen.Add($id)) { throw "Unknown or repeated fix $id." }
        if ($extra[$id] -eq 'ConfigChecked') {
            if ($kind -ne '静态' -or $method -cne 'Test-ReleaseSentryDsn.ps1' -or $minimum) { throw "Invalid static check for $id." }
            $null = & (Join-Path $PSScriptRoot 'Test-ReleaseSentryDsn.ps1')
            continue
        }
        if ($kind -ne '增量性质' -or $minimum -lt 1) { throw "Missing property case count for $id." }
        $match = Get-PassedMethod $passed $method $id
        if ($match.PassingCases -lt $minimum -or !$extraMethods.Add($match.Method)) { throw "Insufficient or repeated evidence for $id." }
    }
    foreach ($id in $extra.Keys) { if (!$seen.Contains($id)) { throw "Missing incremental property for $id." } }
}
[pscustomobject]@{
    Fixes = $seen.Count
    IncrementalProperties = $extraMethods.Count
    IncrementalStaticChecks = $extra.Count - $extraMethods.Count
    ExistingPropertyRows = $counts['性质']
    UpdatedPropertyRows = $counts['本轮性质']
    DistinctPropertyMethods = $properties.Count
    UpdatedMethods = $updated.Count
    ScenarioMatrices = $counts['矩阵']
    Gaps = $counts['缺口']
    External = $counts['外部']
}
