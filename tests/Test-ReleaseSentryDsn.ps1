$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Match the release workflow's block-style root env mapping. Never execute YAML.
function Test-ReleaseSentryDsn([string[]] $Lines) {
    $inRootEnv = $false
    $sources = 0
    $envBlocks = 0
    foreach ($line in $Lines) {
        if ($line -match '^[^\s#]') {
            $inRootEnv = $line -cmatch '^env:\s*$'
            if ($inRootEnv) { $envBlocks++ }
        }
        if ($line -match 'SENTRY_DSN') {
            $sources++
            if (!$inRootEnv -or $line.TrimEnd() -cne '  SENTRY_DSN: ${{ vars.SENTRY_DSN }}') {
                return $false
            }
        }
    }
    return $sources -eq 1 -and $envBlocks -eq 1
}

$workflow = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot '../.github/workflows/release.yml'))
if (!(Test-ReleaseSentryDsn $workflow)) { throw 'Invalid release DSN source.' }
$mutations = [ordered]@{
    absent = @()
    empty = @('  SENTRY_DSN:')
    literal = @('  SENTRY_DSN: https://example.invalid/1')
    secret = @('  SENTRY_DSN: ${{ secrets.SENTRY_DSN }}')
    otherVariable = @('  SENTRY_DSN: ${{ vars.OTHER }}')
    fallback = @('  SENTRY_DSN: ${{ vars.SENTRY_DSN || ''https://example.invalid/1'' }}')
    duplicate = @('  SENTRY_DSN: ${{ vars.SENTRY_DSN }}', '  SENTRY_DSN: ${{ vars.SENTRY_DSN }}')
    shadow = @('  SENTRY_DSN: ${{ vars.SENTRY_DSN }}', '  sentry_dsn: override')
    nested = @('  OTHER: |', '    SENTRY_DSN: ${{ vars.SENTRY_DSN }}')
    wrongScope = @('other:', '  SENTRY_DSN: ${{ vars.SENTRY_DSN }}')
}
foreach ($mutation in $mutations.GetEnumerator()) {
    $candidate = @(foreach ($line in $workflow) {
        if ($line -match 'SENTRY_DSN') { $mutation.Value } else { $line }
    })
    if (Test-ReleaseSentryDsn $candidate) { throw "Accepted mutation $($mutation.Key)" }
    Write-Output "Rejected $($mutation.Key)"
}
Write-Output "ReleaseSentryDsn passed, $($mutations.Count) mutations rejected."
