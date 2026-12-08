[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Compiler,
    [Parameter(Mandatory)][string]$ResultsDirectory
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($ResultsDirectory)
if (Test-Path -LiteralPath $root) { throw "Use a fresh fixture directory: $root" }
$null = New-Item -Path $root -ItemType Directory
$source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../../packaging/ClashTray.iss'))

function Read-ProductionStatement([string]$pattern) {
    $matchesFound = [regex]::Matches($source,$pattern)
    if ($matchesFound.Count -ne 1) { throw "Expected one production statement matching $pattern" }
    return $matchesFound[0].Value.Trim()
}

$afterInstall = Read-ProductionStatement '(?m)(?<=; )AfterInstall: InstallVerifiedService\s*$'
$transactionCheck = Read-ProductionStatement '(?m)^Filename: .*String: "\{code:RequireServiceVerification\}"\s*$'
$verification = Read-ProductionStatement '(?ms)^procedure InstallVerifiedService\(\);.*?^function RequireServiceVerification\(Param: string\): string;.*?^end;'

# Use the production callback and native INI transaction gate. Only the SCM
# call is simulated. All payload and uninstall files belong to this fixture.
$template = @'
[Setup]
AppId=ClashTray.TransactionFixture
AppName=ClashTray transaction fixture
AppVersion=1
DefaultDirName={tmp}\ClashTray.TransactionFixture
PrivilegesRequired=lowest
CreateUninstallRegKey=no
UsePreviousAppDir=no
DisableProgramGroupPage=yes
OutputDir=.
OutputBaseFilename=transaction-fixture
[Files]
Source: "fixture.txt"; DestDir: "{app}"; Flags: ignoreversion; @@CALLBACK@@
[INI]
@@TRANSACTION@@
[Code]
var
  ServiceVerified, NewServiceStartAttempted: Boolean;
  LastInstallerError, ServiceVerificationError: string;
function InstallService(): Boolean;
var Mode: string;
begin
  Mode := ExpandConstant('{param:fixture|success}');
  Result := Mode = 'success';
  if Mode = 'detail' then LastInstallerError := 'fixture verification failure';
end;
function StopOwnedService(Required: Boolean): Boolean;
begin
  Result := True;
end;
@@VERIFICATION@@
'@
$template = $template.Replace('@@CALLBACK@@',$afterInstall).Replace('@@TRANSACTION@@',$transactionCheck).Replace('@@VERIFICATION@@',$verification)
$iss = Join-Path $root 'fixture.iss'
[IO.File]::WriteAllText($iss,$template,[Text.UTF8Encoding]::new($true))
[IO.File]::WriteAllText((Join-Path $root 'fixture.txt'),'verified payload')
& $Compiler $iss *> (Join-Path $root 'compile.log')
if ($LASTEXITCODE -ne 0) { throw 'Inno fixture compilation failed; inspect compile.log.' }
$binary = Join-Path $root 'transaction-fixture.exe'

function Run-Fixture([string]$directory,[string]$mode,[string]$log) {
    $arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',("/DIR=""{0}""" -f $directory),
        ("/LOG=""{0}""" -f $log),"/fixture=$mode")
    $process = Start-Process -FilePath $binary -ArgumentList $arguments -WindowStyle Hidden -PassThru
    try {
        if (!$process.WaitForExit(120000)) {
            $process.Kill($true)
            throw "The fixture timed out for $mode. See $log"
        }
        if (($process.ExitCode -eq 0) -ne ($mode -eq 'success')) { throw "Unexpected exit $($process.ExitCode) for $mode. See $log" }
        return $process.ExitCode
    } finally {
        $process.Dispose()
    }
}

function Get-UninstallMetadata([string]$directory) {
    if (Test-Path -LiteralPath $directory) {
        foreach ($file in Get-ChildItem -LiteralPath $directory -Filter 'unins*' -File | Sort-Object Name) {
            "$($file.Name) $((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)"
        }
    }
}

$rows = foreach ($installed in $false,$true) {
    foreach ($mode in 'success','detail','empty') {
        $case = "$installed-$mode"
        $target = Join-Path $root $case
        if ($installed) { $null = Run-Fixture $target 'success' (Join-Path $root "$case-previous.log") }
        $before = @(Get-UninstallMetadata $target)
        $log = Join-Path $root "$case.log"
        $code = Run-Fixture $target $mode $log
        $after = @(Get-UninstallMetadata $target)
        if ($mode -eq 'success') {
            if ($after.Count -lt 2 -or !(Test-Path -LiteralPath (Join-Path $target 'fixture.txt'))) {
                throw "A verified $case did not commit payload and uninstaller."
            }
        } else {
            $reason = if ($mode -eq 'detail') { 'fixture verification failure' } else { '新版 ClashTrayService 尚未通过安装检查。' }
            if (![IO.File]::ReadAllText($log).Contains($reason)) { throw "Missing reason for $case in $log" }
            if (($before -join '|') -cne ($after -join '|')) { throw "Failed $case changed uninstall metadata. See $log" }
            if (!$installed -and (Test-Path -LiteralPath (Join-Path $target 'fixture.txt'))) { throw "Failed $case kept new payload." }
        }
        [pscustomobject]@{ PreviousInstall=$installed; Verification=$mode; ExitCode=$code; UninstallFiles=$after.Count }
    }
}
$rows | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'transactions.json') -Encoding UTF8
$rows
