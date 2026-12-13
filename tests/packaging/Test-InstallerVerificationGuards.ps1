[CmdletBinding()]
param([switch]$IncludeHistory)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path

# Structural checks for the Inno hooks. The separate transaction fixture tests
# what the engine actually commits or rolls back when the callback fails.
function Test-VerificationGuards([string]$ScriptText) {
    $sections = @{}
    $section = ''
    foreach ($raw in $ScriptText -split '\r?\n') {
        $line = $raw.Trim()
        if (!$line -or $line.StartsWith(';') -or $line.StartsWith('//')) { continue }
        if ($line -match '^\[(\w+)\]$') { $section = $Matches[1]; continue }
        $sections[$section] += "$line`n"
    }
    $files = @($sections.Files -split '\n' | Where-Object { $_ -match '^Source:' })
    if (!$files.Count -or $files[-1] -notmatch 'mihomo\.manifest\.json";.*; AfterInstall: InstallVerifiedService$') { return $false }
    $checks = @($sections.INI -split '\n' | Where-Object { $_ -match 'RequireServiceVerification' })
    if ($checks.Count -ne 1 -or $checks[0] -notmatch '^Filename: "\{tmp\}\\clashtray-service-check\.ini"; Section: "Service"; Key: "Verified"; String: "\{code:RequireServiceVerification\}"$') { return $false }
    if ($sections.Icons -notmatch '(?m)^Name: .*ClashTray\.lnk";.*; Check: IsServiceVerified$') { return $false }
    $code = $sections.Code -replace '\s+', ' '
    return $code.Contains('procedure InstallVerifiedService(); begin ServiceVerified := InstallService(); if ServiceVerified then exit; ServiceVerificationError := LastInstallerError;') -and
        $code.Contains('function IsServiceVerified(): Boolean; begin Result := ServiceVerified; end;') -and
        $code.Contains('function RequireServiceVerification(Param: string): string; begin if not ServiceVerified then begin') -and
        $code.Contains("RaiseException(ServiceVerificationError); end; Result := 'yes'; end;") -and
        $code.Contains('if (CurStep = ssPostInstall) and ServiceVerified then begin InstallCommitted := True; DeletePreviousInstallBackups();') -and
        $code.Contains('if InstallCommitted or not InstallMutationStarted then exit; if RollbackFailedInstall() then')
}

$scriptText = Get-Content -LiteralPath (Join-Path $repo 'packaging/ClashTray.iss') -Raw -Encoding utf8
$guards = @('AfterInstall: InstallVerifiedService', 'Check: IsServiceVerified', '[INI]',
    '{code:RequireServiceVerification}', 'ServiceVerified := InstallService();',
    'if not ServiceVerified then', 'RaiseException(ServiceVerificationError);',
    'and ServiceVerified then', 'if RollbackFailedInstall() then')
foreach ($mask in 0..((1 -shl $guards.Count) - 1)) {
    $sample = $scriptText
    for ($i = 0; $i -lt $guards.Count; $i++) {
        if ($mask -band (1 -shl $i)) { $sample = $sample.Replace($guards[$i], '') }
    }
    if ((Test-VerificationGuards $sample) -ne ($mask -eq 0)) { throw "Unexpected installer guard result for mask $mask." }
}
"Installer guards passed, $mask missing-guard combinations rejected."
if ($IncludeHistory) {
    foreach ($fix in '0b6b3d3', '15eef0a') {
        foreach ($revision in "${fix}^", $fix) {
            $text = (git -C $repo show "${revision}:packaging/ClashTray.iss") -join "`n"
            if ($LASTEXITCODE) { throw "Cannot read $revision" }
            $observed = Test-VerificationGuards $text
            if ($observed -ne ($revision -eq $fix)) { throw "Unexpected guard result for $revision" }
            "$revision guarded=$observed"
        }
    }
}
