[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [string]$Index = (Join-Path $PSScriptRoot '../docs/regression-history-2026-12-09.md'),
    [switch]$IncludeSupplementary
)

$ErrorActionPreference = 'Stop'
$methods = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($file in 'core.trx', 'integration.trx') {
    $run = ([xml](Get-Content -Raw -LiteralPath (Join-Path $ResultsDirectory $file))).TestRun
    $definitions = @{}
    foreach ($test in $run.TestDefinitions.UnitTest) {
        $definitions[[string]$test.id] = $test.TestMethod
    }
    if (!$definitions.Count -or !$run.Results.UnitTestResult) { throw "No tests in $file." }
    foreach ($result in $run.Results.UnitTestResult) {
        $method = $definitions[[string]$result.testId]
        if (!$method -or $result.outcome -ne 'Passed') { throw "Unconfirmed test in $file ($($result.testName))." }
        $name = [string]$method.name
        if (!$methods.ContainsKey($name)) { $methods[$name] = @{} }
        $class = $method.className.Split(',')[0]
        if (!$methods[$name].ContainsKey($class)) {
            $methods[$name][$class] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        }
        [void]$methods[$name][$class].Add([string]$result.testName)
    }
}

$commits = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$repository = Split-Path -Parent $PSScriptRoot
$history = @(git -C $repository log --all --no-merges '--format=%H%x09%s')
if ($LASTEXITCODE) { throw "Cannot read repository history." }
$fixes = @($history | Where-Object { $_ -cmatch '^[0-9a-f]+\tfix:' } | ForEach-Object { $_.Split("`t")[0] })
$allRevisions = @($history | ForEach-Object { $_.Split("`t")[0] })
foreach ($line in Get-Content -LiteralPath $Index) {
    if (!$line.StartsWith('| `', [StringComparison]::Ordinal)) { continue }
    $columns = $line.Trim('|').Split('|')
    if ($columns.Count -notin 3, 4) { throw "Unexpected historical table row: $line" }
    $supplement = $columns.Count -eq 3
    $evidence = $columns[-2].Trim()
    $checks = $columns[-1]
    $references = [regex]::Matches($columns[0], '`([^`]+)`')
    if (!$references.Count -or (!$supplement -and $references.Count -ne 1)) { throw "Missing or ambiguous commit in $line." }
    $identifiers = @(foreach ($reference in $references) {
        $id = $reference.Groups[1].Value
        if ($id -cnotmatch '^[a-f0-9]{7,40}$') { throw "Malformed historical commit $id." }
        $resolved = @($allRevisions | Where-Object { $_.StartsWith($id, [StringComparison]::Ordinal) })
        if ($resolved.Count -ne 1) { throw "Unknown or ambiguous historical commit $id." }
        if (($resolved[0] -in $fixes) -eq $supplement) { throw "Wrong table for historical commit $id." }
        if (!$commits.Add($resolved[0])) { throw "Duplicate commit row for $id." }
        $id
    })
    $commit = $identifiers -join ', '
    $linked = @(
        foreach ($match in [regex]::Matches($checks, '`([A-Za-z][A-Za-z0-9]+)`')) {
            $name = $match.Groups[1].Value
            if (!$methods.ContainsKey($name)) { throw "Missing passed method $name for $commit." }
            if ($methods[$name].Count -ne 1) { throw "Ambiguous method $name for $commit." }
            $class = $methods[$name].Keys | Select-Object -First 1
            [pscustomobject]@{ Method = "$class.$name"; PassingCases = $methods[$name][$class].Count }
        }
    )
    if (!$supplement -or $IncludeSupplementary) {
        foreach ($id in $identifiers) {
            [pscustomobject]@{
                Commit = $id
                Supplementary = $supplement
                Evidence = $evidence
                Methods = $linked
                HasMultipleNamedCases = @($linked | Where-Object PassingCases -gt 1).Count -gt 0
            }
        }
    }
}
if (!$commits.Count) { throw "No historical fix rows found in $Index." }
$missing = @($fixes | Where-Object { !$commits.Contains($_) })
if ($missing.Count) { throw "Missing fix rows: $($missing -join ', ')." }
