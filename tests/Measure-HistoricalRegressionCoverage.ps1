[CmdletBinding(DefaultParameterSetName='Historical')]
param(
    [Parameter(Mandatory, ParameterSetName='Historical')]
    [Parameter(ParameterSetName='Incremental')][string]$ResultsDirectory,
    [string]$Index = (Join-Path $PSScriptRoot '../docs/regression-history-2026-12-09.md'),
    [Parameter(ParameterSetName='Historical')][switch]$IncludeSupplementary,
    [Parameter(ParameterSetName='Incremental')][switch]$Incremental,
    [Parameter(ParameterSetName='Incremental')][string]$IncrementalResultsDirectory
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$baseline = '400147bd56b3b3fc8457a678d9e3004d6c42ee19'

function Get-IncrementalFixes([string[]]$HistoryLines) {
    foreach ($line in $HistoryLines) {
        if ($line -cmatch '^([0-9a-f]{40})\tfix(?:\([^)]+\))?:') { $Matches[1] }
    }
}

function Read-PassedMethods([string]$Directory) {
    $methods = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($file in 'core.trx', 'integration.trx') {
        $run = ([xml](Get-Content -Raw -LiteralPath (Join-Path $Directory $file))).TestRun
        $definitions = @{}
        foreach ($test in $run.TestDefinitions.UnitTest) {
            $definitions[[string]$test.id] = $test.TestMethod
        }
        if (!$definitions.Count -or !$run.Results.UnitTestResult) { throw "No tests in $file." }
        foreach ($result in $run.Results.UnitTestResult) {
            $method = $definitions[[string]$result.testId]
            if (!$method -or $result.outcome -ne 'Passed') { throw "Unconfirmed test in $file." }
            $name = [string]$method.name
            if (!$methods.ContainsKey($name)) { $methods[$name] = @{} }
            $class = $method.className.Split(',')[0]
            if (!$methods[$name].ContainsKey($class)) {
                $methods[$name][$class] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            }
            [void]$methods[$name][$class].Add([string]$result.testName)
        }
    }
    return $methods
}

function Get-PassedMethod($Methods, $Name, $Commit) {
    if (!$Methods.ContainsKey($Name)) { throw "Missing passed method $Name for $Commit." }
    if ($Methods[$Name].Count -ne 1) { throw "Ambiguous method $Name for $Commit." }
    $class = $Methods[$Name].Keys | Select-Object -First 1
    [pscustomobject]@{ Method = "$class.$Name"; PassingCases = $Methods[$Name][$class].Count }
}

$sections = (Get-Content -Raw -LiteralPath $Index) -split '(?m)^## 基线后修复\r?$'
if ($sections.Count -ne 2) { throw 'Expected one incremental section.' }
$commits = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
if ($Incremental -or $IncrementalResultsDirectory) {
    $history = @(git -C $repository log --no-merges '--format=%H%x09%s' "$baseline..HEAD")
    if ($LASTEXITCODE) { throw 'Cannot read incremental history.' }
    $fixes = @(Get-IncrementalFixes $history)
    if ($IncrementalResultsDirectory) { $methods = Read-PassedMethods $IncrementalResultsDirectory }
    $rows = foreach ($line in $sections[1] -split '\r?\n') {
        if (!$line.StartsWith('| `')) { continue }
        if ($line -cnotmatch '^\| `([a-f0-9]{7,40}|fix(?:\([^)]+\))?: [^`|]+)` \| `([A-Za-z][A-Za-z0-9_]*)`(?: × ([1-9][0-9]*))? \|$') { throw 'Malformed incremental row.' }
        $id, $name, $minimumCases = $Matches[1], $Matches[2], [int]$Matches[3]
        if ($id.StartsWith('fix', [StringComparison]::Ordinal)) {
            $resolved = @(Get-IncrementalFixes ($history | Where-Object { $_.Substring(41) -ceq $id }))
        } else {
            $resolved = @($fixes | Where-Object { $_.StartsWith($id) })
        }
        if ($resolved.Count -ne 1) { throw "Unknown or ambiguous incremental fix $id." }
        $revision = $resolved[0]
        $id = $revision.Substring(0, 7)
        if (!$commits.Add($revision)) { throw "Duplicate commit row for $id." }
        $linked = @()
        if ($revision.StartsWith('d78b960')) {
            $workflow = Get-Content -LiteralPath (Join-Path $repository '.github/workflows/release.yml')
            $dsn = @($workflow -match 'SENTRY_DSN')
            if ($name -cne 'ReleaseSentryDsn' -or $dsn.Count -ne 1 -or
                $dsn[0].Trim() -cne 'SENTRY_DSN: ${{ vars.SENTRY_DSN }}') { throw 'Invalid release DSN configuration.' }
            $status = 'ConfigChecked'
        } else {
            $declaration = "public (async )?(Task|void) $name\("
            $patch = @(git -C $repository show --format= --unified=0 $revision -- 'tests/*.cs')
            if ($LASTEXITCODE -or !($patch -cmatch "^\+\s*$declaration")) { throw "Missing added method $name for $id." }
            $files = @(git -C $repository grep -l -E "^[[:space:]]*$declaration" -- 'tests/*.cs')
            if ($LASTEXITCODE -or $files.Count -ne 1) { throw "Missing or ambiguous current method $name." }
            $status = 'PendingTrx'
            if ($IncrementalResultsDirectory) {
                $linked = @(Get-PassedMethod $methods $name $id)
                $className = [IO.Path]::GetFileNameWithoutExtension($files[0])
                if (!$linked[0].Method.EndsWith(".$className.$name", [StringComparison]::Ordinal)) {
                    throw "Unexpected test class for $name."
                }
                if ($linked[0].PassingCases -lt $minimumCases) { throw "Insufficient passed cases for $name." }
                $status = 'Passed'
            }
        }
        [pscustomobject]@{ Commit=$id; Check=$name; Status=$status; Methods=$linked }
    }
    $missing = @($fixes | Where-Object { !$commits.Contains($_) })
    if ($missing.Count) { throw "Missing incremental fix rows: $($missing -join ', ')." }
    $rows
    return
}

$methods = Read-PassedMethods $ResultsDirectory
$cutoff = git -C $repository show -s '--format=%ct' $baseline
if ($LASTEXITCODE) { throw 'Cannot read baseline time.' }
$history = @(git -C $repository log --all --no-merges "--until=@$cutoff" '--format=%H%x09%s')
if ($LASTEXITCODE) { throw "Cannot read repository history." }
$fixes = @($history | Where-Object { $_ -cmatch '^[0-9a-f]+\tfix:' } | ForEach-Object { $_.Split("`t")[0] })
$allRevisions = [string[]]@($history | ForEach-Object { $_.Split("`t")[0] })
[Array]::Sort($allRevisions, [StringComparer]::Ordinal)
$bytes = [Text.Encoding]::ASCII.GetBytes(($allRevisions -join "`n") + "`n")
$digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
if ($allRevisions.Count -ne 265 -or $fixes.Count -ne 111 -or
    $digest -ne '0aa68960eb2c963be05d50f017f15d7906c54e25d8873d5ff8d014c6d4f0d0b9') {
    throw 'Historical revision set differs from the 265-commit baseline.'
}
foreach ($line in $sections[0] -split '\r?\n') {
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
            Get-PassedMethod $methods $name $commit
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
if ($commits.Count - $fixes.Count -ne 16) { throw 'Expected 16 supplementary commits.' }
