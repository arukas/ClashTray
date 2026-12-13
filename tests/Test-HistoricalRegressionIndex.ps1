[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultsDirectory)

$ErrorActionPreference = 'Stop'
$checker = Join-Path $PSScriptRoot 'Measure-HistoricalRegressionCoverage.ps1'
$index = (Resolve-Path (Join-Path $PSScriptRoot '../docs/regression-history-2026-12-09.md')).Path
$source = [IO.File]::ReadAllLines($index)
$checked = @(& $checker -ResultsDirectory $ResultsDirectory -IncludeSupplementary)
$fix = @($checked | Where-Object { !$_.Supplementary })[0]
$row = $source | Where-Object { $_.StartsWith('| `') -and $_.Trim('|').Split('|').Count -eq 3 } | Select-Object -First 1
$id = [regex]::Match($row.Split('|')[1], '`([a-f0-9]+)`').Groups[1].Value
$method = [regex]::Match($row.Split('|')[3], '`([A-Z][A-Za-z0-9]+)`').Groups[1].Value
if (!$id -or !$method -or !$fix) { throw 'Expected a verified fix and supplementary method.' }

$mutations = @(
    @{ Name='unknown commit'; Row=$row.Replace($id, ('0' * 40)); Error='Unknown or ambiguous historical commit' }
    @{ Name='missing method'; Row=$row.Replace($method, 'MissingHistoricalMethodForTest'); Error='Missing passed method' }
    @{ Name='duplicate commit'; Row=$row + [Environment]::NewLine + $row; Error='Duplicate commit row' }
    @{ Name='fix in supplementary table'; Row=$row.Replace($id, $fix.Commit); Error='Wrong table for historical commit' }
)
$newChecks = @(. $checker -ResultsDirectory $ResultsDirectory -Incremental)
$plain = 'a' * 40
$scoped = 'b' * 40
$recognized = @(Get-IncrementalFixes @(
    "$plain`tfix: legacy", "$scoped`tfix(proxy): scoped", "$plain`tfix(): empty",
    "$plain`trefix: unrelated", "$plain`tfeat: fix(scope): embedded", "$plain`tfix(proxy) missing colon"
))
if (($recognized -join ',') -cne "$plain,$scoped") { throw 'Incorrect incremental fix title filter.' }
[pscustomobject]@{ Case='plain and scoped fix titles'; Diagnostic='2 accepted, 4 rejected' }

$newRow = $source | Where-Object { $_.StartsWith('| `93a712c`') }
$releaseRow = $source | Where-Object { $_.StartsWith('| `d78b960`') }
if (!$newRow -or !$releaseRow -or $newChecks.Count -lt 7 -or
    @($newChecks | Where-Object Status -eq 'PendingTrx').Count -lt 6 -or
    @($newChecks | Where-Object Status -eq 'ConfigChecked').Commit -ne 'd78b960' -or
    @($newChecks | Where-Object { $_.Methods.Count }).Count) { throw 'Unexpected incremental evidence.' }
$subjectRow = $source | Where-Object { $_.StartsWith('| `fix(proxy): recheck core liveness after every proxy enable`') }
if (!$subjectRow) { throw 'Expected proxy enable regression.' }
$mutations += @(
    @{ Name='unknown fix subject'; Target=$subjectRow; Row=$subjectRow.Replace('recheck core', 'unknown core'); Incremental=$true; Error='Unknown or ambiguous incremental fix' }
    @{ Name='missing supplementary row'; Target=$row; Row=''; Error='Expected 16 supplementary commits' }
    @{ Name='missing incremental fix'; Target=$newRow; Row=''; Incremental=$true; Error='Missing incremental fix rows: 93a712c' }
    @{ Name='duplicate incremental fix'; Target=$newRow; Row="$newRow`n$newRow"; Incremental=$true; Error='Duplicate commit row' }
    @{ Name='unrelated regression'; Target=$newRow; Row=$newRow.Replace(($newChecks | Where-Object Commit -eq '93a712c').Check, $method); Incremental=$true; Error='Missing added method' }
    @{ Name='missing release check'; Target=$releaseRow; Row=''; Incremental=$true; Error='Missing incremental fix rows: d78b960' }
)
$fixture = Join-Path $PSScriptRoot ([IO.Path]::GetRandomFileName())
$temporary = Join-Path $fixture 'index.md'
$absent = ($newChecks | Where-Object Commit -eq '93a712c').Check
$mutations += @{ Name='old TRX as incremental'; Target=$newRow; Row=$newRow; Incremental=$true; Trx=$fixture; Error="Missing passed method $absent for 93a712c" }
$null = New-Item -Path $fixture -ItemType Directory
try {
    # The input can be a current run. Simulate the old run missing this exact method.
    foreach ($name in 'core.trx', 'integration.trx') {
        [xml]$report = Get-Content -Raw -LiteralPath (Join-Path $ResultsDirectory $name)
        $run = $report.TestRun
        $ids = @($run.TestDefinitions.UnitTest | Where-Object { $_.TestMethod.name -ceq $absent } | ForEach-Object id)
        foreach ($test in @($run.Results.UnitTestResult)) {
            if ($test.testId -in $ids) { $null = $run.Results.RemoveChild($test) }
        }
        $report.Save((Join-Path $fixture $name))
    }
    foreach ($mutation in $mutations) {
        $target = if ($mutation.Target) { $mutation.Target } else { $row }
        $changed = foreach ($line in $source) { if ($line -ceq $target) { $mutation.Row } else { $line } }
        [IO.File]::WriteAllLines($temporary, [string[]]$changed)
        $observed = $null
        $options = @{}
        if ($mutation.Incremental) { $options.Incremental = $true }
        if ($mutation.Trx) { $options.IncrementalResultsDirectory = $mutation.Trx }
        try { $null = & $checker -ResultsDirectory $ResultsDirectory -Index $temporary @options }
        catch { $observed = $_.Exception.Message }
        if (!$observed -or !$observed.StartsWith($mutation.Error, [StringComparison]::Ordinal)) {
            throw "Unexpected validation outcome for $($mutation.Name): $observed"
        }
        [pscustomobject]@{ Case=$mutation.Name; Diagnostic=$observed }
    }
}
finally { Remove-Item -LiteralPath $fixture -Recurse -Force }
