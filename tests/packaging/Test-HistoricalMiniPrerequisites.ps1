[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Compiler,
    [Parameter(Mandatory)][string]$ResultsDirectory
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($ResultsDirectory)
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (Test-Path -LiteralPath $root) { throw "Use a fresh fixture directory: $root" }
$null = New-Item -ItemType Directory -Path $root

function Test-PackageQuery([string]$Query, [object[]]$Packages) {
    # Run the captured command in its own runspace so historical 'exit 1'
    # only ends this query. Test-Path still checks the real fixture paths.
    $preamble = @'
param($candidatePackages)
function Get-AppxPackage($User, $Name, $PackageTypeFilter) {
    if ($User -ne 'S-1-5-21-1-2-3-1001' -or $Name -ne 'Microsoft.WindowsAppRuntime.2') {
        throw 'Wrong user or package name'
    }
    $candidatePackages | Where-Object { !$PackageTypeFilter -or ($PackageTypeFilter -eq 'Framework' -and $_.IsFramework) }
}
'@
    $session = [PowerShell]::Create()
    try {
        $null = $session.AddScript($preamble + [Environment]::NewLine + $Query).AddArgument($Packages)
        $answer = @($session.Invoke())
        if ($session.HadErrors) { throw ($session.Streams.Error -join [Environment]::NewLine) }
        $answer | ForEach-Object { $_.ToString() }
    } finally { $session.Dispose() }
}

$versions = [ordered]@{
    parent = 'a0050f2ec0a15866d207d898ee21ac6f726e462a'
    fixed = '37e048e0f45b97901d414cfbeafbe778fc22a4dd'
}
$rows = foreach ($name in $versions.Keys) {
    $revision = $versions[$name]
    $dir = (New-Item -ItemType Directory -Path (Join-Path $root $name)).FullName
    # Read the UTF-8 blob without decoding it through the active Windows console code page.
    $info = [Diagnostics.ProcessStartInfo]::new('git')
    $info.WorkingDirectory = $repo
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $info.ArgumentList.Add('show')
    $info.ArgumentList.Add("${revision}:packaging/ClashTray.iss")
    $reader = [Diagnostics.Process]::Start($info)
    try {
        $source = $reader.StandardOutput.ReadToEnd()
        $reader.WaitForExit()
        if ($reader.ExitCode -ne 0) { throw "Git history is missing $revision" }
    } finally { $reader.Dispose() }
    $predicate = [regex]::Match($source, '(?ms)^function (?:GetX64DotNetHostPath|HasDotNet10DesktopRuntime)\(\).*?^function CheckMiniPrerequisites\(\): Boolean;.*?^end;')
    if (!$predicate.Success) { throw "Missing historical prerequisite functions in $revision" }
    $body = $predicate.Value.Replace('FileExists(', 'FixtureFileExists(').Replace('ExecAndCaptureOutput(', 'FixtureCapture(')
    [IO.File]::WriteAllText((Join-Path $dir 'predicate.inc'), $body, [Text.UTF8Encoding]::new($true))
    $initial = [regex]::Match($source, '(?ms)^function InitializeSetup\(\): Boolean;.*?^end;').Value
    if (!$initial) { $initial = 'function InitializeSetup(): Boolean; begin Result := True; end;' }
    $step = [regex]::Match($source, '(?ms)^procedure CurStepChanged\(CurStep: TSetupStep\);.*?^end;').Value
    if (!$step) { throw "Missing the historical service callback in $revision" }
    $callbacks = $initial.Replace('InitializeSetup()', 'HistoricalInitialize()') + [Environment]::NewLine +
        $step.Replace('CurStepChanged(', 'HistoricalStep(')
    $callbacks = $callbacks.Replace('MsgBox(LastInstallerError, mbError, MB_OK)', 'FixtureMessage()')
    [IO.File]::WriteAllText((Join-Path $dir 'callbacks.inc'), $callbacks, [Text.UTF8Encoding]::new($true))
    $fixture = Join-Path $dir 'HistoricalMiniPrerequisites.iss'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'HistoricalMiniPrerequisites.iss') -Destination $fixture
    & $Compiler $fixture *> (Join-Path $dir 'compile.log')
    if ($LASTEXITCODE -ne 0) { throw "Fixture compilation failed in $dir" }
    $app = Start-Process -FilePath (Join-Path $dir 'prerequisite-test.exe') -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -WindowStyle Hidden -PassThru
    try {
        if (!$app.WaitForExit(30000)) { $app.Kill(); throw 'Prerequisite fixture timed out' }
        if ($app.ExitCode -ne 1) { throw "Unexpected setup exit code $($app.ExitCode)" }
    } finally { $app.Dispose() }

    $admissions = @(Import-Csv -LiteralPath (Join-Path $dir 'admissions.csv') -Header Check,Mask,Accepted)
    foreach ($check in 'prerequisites','Mini-initial','Mini-service','Full-initial','Full-service') {
        $cases = @($admissions | Where-Object Check -eq $check)
        if (($cases.Mask -join ',') -ne ((0..15) -join ',')) { throw "Incomplete $name matrix for $check" }
        foreach ($case in $cases) {
            $expected = $check.StartsWith('Full-') -or $case.Mask -eq 15
            [pscustomobject]@{ Revision=$name; Check=$check; Mask=[int]$case.Mask; Expected=$expected; Actual=($case.Accepted -eq 1) }
        }
    }

    $captured = [IO.File]::ReadAllText((Join-Path $dir 'package-command.txt'))
    $command = [regex]::Match($captured, '(?s)-Command "(.*)"$')
    if (!$command.Success) { throw "Missing package query for $name" }
    foreach ($mask in 0..15) {
        $package = [pscustomobject]@{
            Architecture = if ($mask -band 1) { 'X64' } else { 'X86' }
            Version = if ($mask -band 2) { [version]'2.4.0.0' } else { [version]'2.3.99.0' }
            IsFramework = [bool]($mask -band 4)
            InstallLocation = if ($mask -band 8) { $dir } else { Join-Path $dir 'missing' }
        }
        $result = @(Test-PackageQuery $command.Groups[1].Value @($package))
        [pscustomobject]@{ Revision=$name; Check='package'; Mask=$mask; Expected=($mask -eq 15); Actual=($result.Count -gt 0) }
    }
}
$rows | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'results.json') -Encoding UTF8
$wrong = @($rows | Where-Object { $_.Expected -ne $_.Actual })
$failed = @($wrong | Where-Object Revision -eq 'fixed')
if ($failed.Count) { throw "Fixed version violated $($failed.Count) properties" }
foreach ($check in 'prerequisites','package','Mini-initial','Mini-service','Full-initial','Full-service') {
    $observed = @($wrong | Where-Object { $_.Revision -eq 'parent' -and $_.Check -eq $check }).Mask -join ','
    $expected = switch -Wildcard ($check) {
        'package' { '3,7,11' }
        'prerequisites' { '13' }
        'Mini-*' { (0..14) -join ',' }
        'Full-*' { '' }
    }
    if ($observed -ne $expected) { throw "Historical counterexamples for $check changed: $observed" }
}
$rows | Group-Object Revision,Check | Select-Object Name,Count
