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
$temporary = [IO.Path]::GetTempFileName()
try {
    foreach ($mutation in $mutations) {
        $changed = foreach ($line in $source) { if ($line -ceq $row) { $mutation.Row } else { $line } }
        [IO.File]::WriteAllLines($temporary, [string[]]$changed)
        $observed = $null
        try { $null = & $checker -ResultsDirectory $ResultsDirectory -Index $temporary }
        catch { $observed = $_.Exception.Message }
        if (!$observed -or !$observed.StartsWith($mutation.Error, [StringComparison]::Ordinal)) {
            throw "Unexpected validation outcome for $($mutation.Name): $observed"
        }
        [pscustomobject]@{ Case=$mutation.Name; Diagnostic=$observed }
    }
}
finally { [IO.File]::Delete($temporary) }
