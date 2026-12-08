[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultsDirectory)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$root = [IO.Path]::GetFullPath($ResultsDirectory)
if (Test-Path -LiteralPath $root) { throw "Use a fresh results directory: $root" }
$null = [IO.Directory]::CreateDirectory($root)
$testName = 'StoredCertificateReferencesFollowTheTrustModeRegardlessOfAvailabilityOrSecret'
$fixed = 'fb02b060581b32b960ad348d19f2a9c0193153a3'
$sourcePath = 'src/ClashTray.Core/EndpointStore.cs'
$matrix = foreach ($revision in ($fixed + '^'), $fixed) {
    $commit = (git -C $repo rev-parse --verify $revision).Trim()
    if ($LASTEXITCODE) { throw "Missing historical revision $revision." }
    $dir = Join-Path $root $commit.Substring(0, 7)
    $null = [IO.Directory]::CreateDirectory($dir)
    $archive = Join-Path $dir 'source.zip'
    git -C $repo archive --format=zip -o $archive $commit -- .editorconfig Directory.Build.props Directory.Packages.props src/ClashTray.Core src/ClashTray.Contracts src/ClashTray.App/FlyoutPlacement.cs src/ClashTray.App/NativeMethods.cs src/ClashTray.App/TrayCallback.cs packaging/mihomo-release.json tests/ClashTray.Core.Tests
    if ($LASTEXITCODE) { throw "Could not archive $commit." }
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $dir)
    $blob = (git -C $repo rev-parse ($commit + ':' + $sourcePath)).Trim()
    $actual = (git -C $repo hash-object --path=$sourcePath (Join-Path $dir $sourcePath)).Trim()
    if ($LASTEXITCODE -or $actual -ne $blob) { throw "Historical endpoint store differs from $commit." }
    $projectDir = Join-Path $dir 'tests/ClashTray.Core.Tests'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ClashTray.Core.Tests/EndpointMetadataTrustTests.cs') -Destination $projectDir
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Shared/TestFixtureDirectory.cs') -Destination $projectDir
    $project = Join-Path $projectDir 'ClashTray.Core.Tests.csproj'
    dotnet restore $project -p:NuGetAudit=false *> (Join-Path $dir 'restore.log')
    if ($LASTEXITCODE) { throw "Historical restore failed. See $dir/restore.log." }
    dotnet test $project -c Release --no-restore -p:RunAnalyzers=false --filter "FullyQualifiedName~EndpointMetadataTrustTests.$testName" --logger 'trx;LogFileName=cases.trx' --results-directory $dir *> (Join-Path $dir 'test.log')
    $exitCode = $LASTEXITCODE
    $isFixed = $commit -eq $fixed
    if ($exitCode -ne [int](!$isFixed)) { throw "Unexpected test exit $exitCode for $commit. See $dir/test.log." }
    $run = ([xml](Get-Content -Raw -LiteralPath (Join-Path $dir 'cases.trx'))).TestRun
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($result in $run.Results.UnitTestResult) {
        $name = [string]$result.testName
        if (!$seen.Add($name) -or $name -cnotmatch "^$testName \((HttpsSystemTrust|HttpsCustomCertificate|HttpExplicitlyConfirmed),(True|False),(True|False),(True|False)\)$") {
            throw "Unexpected historical case: $name"
        }
        $expectedFailure = !$isFixed -and $Matches[1] -ne 'HttpsCustomCertificate' -and $Matches[4] -eq 'True'
        $outcome = if ($expectedFailure) { 'Failed' } else { 'Passed' }
        if ($result.outcome -ne $outcome) { throw "$commit $name returned $($result.outcome); expected $outcome." }
        if ($expectedFailure -and $result.Output.ErrorInfo.Message -notmatch '<Recovered>.*<Loaded>') {
            throw "The parent failed for a different reason: $name"
        }
        [pscustomobject]@{ Commit=$commit; Blob=$blob; Case=$name; Outcome=$outcome }
    }
    if ($seen.Count -ne 24) { throw "Expected 24 distinct inputs for $commit, found $($seen.Count)." }
}
$matrix | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'results.json') -Encoding utf8
$matrix | Group-Object Commit,Outcome | Select-Object Name,Count
