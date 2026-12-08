[Setup]
AppName=ClashTray historical prerequisite test
AppVersion=1
SetupArchitecture=x64
DefaultDirName={tmp}\ClashTrayPrerequisiteTest
PrivilegesRequired=lowest
CreateAppDir=no
Uninstallable=no
OutputBaseFilename=prerequisite-test
OutputDir=.

[Code]
var
  LastInstallerError: string;
  Mask: Integer;
  InstallerVariant: string;
  ServiceReached, SawDiagnostic: Boolean;

function GetCurrentUserSid(): string;
begin
  Result := 'S-1-5-21-1-2-3-1001';
end;

function FixtureFileExists(const Path: string): Boolean;
begin
  Result := (CompareText(ExtractFileName(Path), 'dotnet.exe') <> 0) or ((Mask and 1) <> 0);
end;

function FixtureCapture(const FileName, Params, WorkingDir: string; ShowCmd: Integer;
  Wait: TExecWait; var ResultCode: Integer; var Output: TExecOutput): Boolean;
begin
  Result := True;
  ResultCode := 0;
  if Params = '--list-runtimes' then
  begin
    SetArrayLength(Output.StdOut, 2);
    Output.StdOut[0] := 'Microsoft.NETCore.App 9.0.1 [fixture]';
    Output.StdOut[1] := 'Microsoft.WindowsDesktop.App 11.0.1 [fixture]';
    if (Mask and 2) <> 0 then Output.StdOut[0] := 'Microsoft.NETCore.App 10.0.1 [fixture]';
    if (Mask and 4) <> 0 then Output.StdOut[1] := 'Microsoft.WindowsDesktop.App 10.0.1 [fixture]';
  end
  else
  begin
    if not SaveStringToFile(ExpandConstant('{src}\package-command.txt'), Params, False) then
      RaiseException('Could not capture the historical package command.');
    if (Mask and 8) <> 0 then
    begin
      SetArrayLength(Output.StdOut, 1);
      Output.StdOut[0] := '2.4.0.0';
    end
    else ResultCode := 1;
  end;
end;

#include "predicate.inc"

procedure FixtureMessage();
begin
  SawDiagnostic := LastInstallerError <> '';
end;

function InstallService(): Boolean;
begin
  ServiceReached := True;
  Result := True;
end;

#include "callbacks.inc"

procedure RecordDecision(const Check: string; Accepted: Boolean);
var
  Value: string;
begin
  if Accepted then Value := '1' else Value := '0';
  if not SaveStringToFile(ExpandConstant('{src}\admissions.csv'),
    Check + ',' + IntToStr(Mask) + ',' + Value + #13#10, True) then
    RaiseException('Could not write prerequisite decision.');
end;

function InitializeSetup(): Boolean;
var
  VariantIndex: Integer;
begin
  for Mask := 0 to 15 do
  begin
    RecordDecision('prerequisites', CheckMiniPrerequisites());
    for VariantIndex := 0 to 1 do
    begin
      if VariantIndex = 0 then InstallerVariant := 'Mini' else InstallerVariant := 'Full';
      RecordDecision(InstallerVariant + '-initial', HistoricalInitialize());
      ServiceReached := False;
      SawDiagnostic := False;
      try
        HistoricalStep(ssPostInstall);
      except
        if not SawDiagnostic then RaiseException(GetExceptionMessage());
      end;
      RecordDecision(InstallerVariant + '-service', ServiceReached);
    end;
  end;
  Result := False;
end;
