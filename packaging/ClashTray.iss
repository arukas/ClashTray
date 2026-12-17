; ClashTray x64 installer (Inno Setup 7.1+).
; The build script stages the App and Service into one shared self-contained
; directory. Inno Setup compresses that directory and the Mihomo payload into
; one installer.

; The product version is owned by Directory.Build.props and must be passed in
; by Build-EXE.ps1 (resolved through Get-ProductVersion.ps1). There is no
; second hardcoded copy here, so installer output cannot drift from the tree.
#ifndef PackageVersion
  #error "PackageVersion is required; build through packaging\Build-EXE.ps1 so it is resolved from Directory.Build.props."
#endif
#ifndef PackageFileVersion
  #error "PackageFileVersion is required; build through packaging\Build-EXE.ps1."
#endif
#ifndef Variant
  #define Variant "Full"
#endif
#ifndef PayloadRoot
  #define PayloadRoot ".stage\payload"
#endif
#ifndef OutputDirectory
  #define OutputDirectory "out"
#endif
#ifndef RepoRoot
  #define RepoRoot ".."
#endif

[Setup]
AppId={{F2E7EAF2-2F87-4A0D-9C2B-6A6B5E40B6A4}
AppName=ClashTray
AppVersion={#PackageVersion}
AppVerName=ClashTray {#PackageVersion}
SetupArchitecture=x64
AppPublisher=ClashTray Project
AppPublisherURL=https://github.com/arukas/ClashTray
AppSupportURL=https://github.com/arukas/ClashTray
DefaultDirName={autopf}\ClashTray
DefaultGroupName=ClashTray
DisableProgramGroupPage=yes
DisableWelcomePage=yes
UninstallDisplayName=ClashTray
UninstallDisplayIcon={app}\App\ClashTray.App.exe
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex=Local\ClashTray.Desktop.SingleInstance
CloseApplications=no
RestartApplications=no
SetupLogging=yes
OutputDir={#OutputDirectory}
OutputBaseFilename=ClashTray-{#PackageVersion}-win-x64-{#Variant}
SetupIconFile={#RepoRoot}\src\ClashTray.App\Assets\App\ClashTray.ico
Compression=lzma2/max
SolidCompression=yes
VersionInfoVersion={#PackageFileVersion}
VersionInfoCompany=ClashTray Project
VersionInfoDescription=ClashTray Mihomo control center installer
VersionInfoProductName=ClashTray
VersionInfoProductVersion={#PackageFileVersion}
VersionInfoCopyright=Copyright (C) ClashTray Project
MinVersion=10.0.17763

[Files]
Source: "{#PayloadRoot}\App\*"; DestDir: "{app}\App"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadRoot}\Dashboard\*"; DestDir: "{commonappdata}\ClashTray\ui"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadRoot}\Geo\*"; DestDir: "{commonappdata}\ClashTray\geo"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadRoot}\Core\*"; DestDir: "{commonappdata}\ClashTray\core"; Excludes: "mihomo.manifest.json"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadRoot}\Core\mihomo.manifest.json"; DestDir: "{commonappdata}\ClashTray\core"; Flags: ignoreversion; AfterInstall: InstallVerifiedService

[Dirs]
Name: "{commonappdata}\ClashTray\core"; Permissions: users-readexec admins-full system-full
Name: "{commonappdata}\ClashTray\geo"; Permissions: users-readexec admins-full system-full
Name: "{commonappdata}\ClashTray\ui"; Permissions: users-readexec admins-full system-full

[Icons]
Name: "{autoprograms}\ClashTray\ClashTray.lnk"; Filename: "{app}\App\ClashTray.App.exe"; WorkingDir: "{app}\App"; Comment: "ClashTray Mihomo control center"; IconFilename: "{app}\App\ClashTray.App.exe"; Check: IsServiceVerified

[INI]
; Inno logs exceptions from file callbacks and continues. The value below is
; resolved inside the native install transaction before it commits uninstall
; metadata, so a failed readiness check produces an error and native rollback.
Filename: "{tmp}\clashtray-service-check.ini"; Section: "Service"; Key: "Verified"; String: "{code:RequireServiceVerification}"

[Run]
Filename: "{app}\App\ClashTray.App.exe"; WorkingDir: "{app}\App"; Description: "启动 ClashTray"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  ServiceName = 'ClashTrayService';
  ServiceKey = 'SYSTEM\CurrentControlSet\Services\ClashTrayService';
  ServiceExecutableName = 'ClashTray.Service.exe';
  StartupKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  StartupValueName = 'ClashTray';
  Utf16CharBytes = 2;
  RrfRegSz = $00000002;
  RrfNoExpand = $10000000;
  Rrf64BitView = $00010000;
  ErrorServiceDoesNotExist = 1060;
  ErrorServiceAlreadyRunning = 1056;
  ErrorServiceNotActive = 1062;
  ErrorServiceCannotAcceptControl = 1061;
  ErrorServiceMarkedForDelete = 1072;
  ErrorServiceRequestTimeout = 1053;
  ServiceStopped = 1;
  ServiceStopPending = 3;
  ServiceRunning = 4;

type
  TServiceStatus = record
    ServiceType, CurrentState, ControlsAccepted, Win32ExitCode,
    ServiceSpecificExitCode, CheckPoint, WaitHint: Cardinal;
  end;
  TUpgradeDirectory = record
    Path, Backup: string;
    Moved: Boolean;
  end;

var
  LastInstallerError: string;
  DeleteUserData: Boolean;
  InstallCommitted: Boolean;
  InstallPrepared: Boolean;
  InstallMutationStarted: Boolean;
  ServiceVerified: Boolean;
  ServiceVerificationError: string;
  ServiceBackupExists: Boolean;
  OldServiceWasRunning: Boolean;
  OldServiceStopped: Boolean;
  OldServiceImagePath: string;
  NewServiceCreated: Boolean;
  ServiceImagePathChanged: Boolean;
  NewServiceStartAttempted: Boolean;
  InstallUserSid: string;
  UpgradeDirectories: array [0..4] of TUpgradeDirectory;

function OpenSCManager(MachineName, DatabaseName: NativeUInt; DesiredAccess: Cardinal): NativeUInt;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function OpenService(Manager: NativeUInt; const Name: string; DesiredAccess: Cardinal): NativeUInt;
  external 'OpenServiceW@advapi32.dll stdcall';
function QueryServiceStatus(Service: NativeUInt; var Status: TServiceStatus): Boolean;
  external 'QueryServiceStatus@advapi32.dll stdcall';
function CloseServiceHandle(Handle: NativeUInt): Boolean;
  external 'CloseServiceHandle@advapi32.dll stdcall';

function ReadRegistryString(Root: HKEY; SubKey, ValueName: string; Flags: Cardinal;
  var ValueType: Cardinal; Buffer: string; var BufferBytes: Cardinal): Integer;
  external 'RegGetValueW@advapi32.dll stdcall';

procedure RemoveOwnedStartupEntry();
var
  Expected, Buffer: string;
  ValueType, Bytes: Cardinal;
begin
  Expected := '"' + ExpandConstant('{app}\App\ClashTray.App.exe') + '" --startup';
  SetLength(Buffer, Length(Expected) + 1);
  Bytes := Length(Buffer) * Utf16CharBytes;
  if ReadRegistryString(HKCU, StartupKey, StartupValueName, RrfRegSz or RrfNoExpand or Rrf64BitView,
      ValueType, Buffer, Bytes) <> 0 then
    exit;
  if (ValueType = 1) and (Bytes = (Length(Expected) + 1) * Utf16CharBytes)
      and (Copy(Buffer, 1, Length(Expected)) = Expected) then
    if not RegDeleteValue(HKCU64, StartupKey, StartupValueName) then
      Log('Uninstall: could not remove the owned startup entry.');
end;

function RunSc(const Params: string; var ResultCode: Integer): Boolean;
begin
  Result := Exec(ExpandConstant('{sys}\sc.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function ServiceExists(): Boolean;
begin
  Result := RegKeyExists(HKLM, ServiceKey);
end;

function IsOwnedServicePath(const ImagePath: string): Boolean;
var
  Candidate: string;
  ClosingQuote: Integer;
  ExecutableMarker: Integer;
begin
  Candidate := Trim(ImagePath);
  if (Length(Candidate) > 0) and (Candidate[1] = '"') then
  begin
    ClosingQuote := Pos('"', Copy(Candidate, 2, Length(Candidate)));
    if ClosingQuote > 0 then
    begin
      ClosingQuote := ClosingQuote + 1;
      Candidate := Copy(Candidate, 2, ClosingQuote - 2);
    end
    else
      StringChangeEx(Candidate, '"', '', True);
  end
  else
  begin
    ExecutableMarker := Pos(Lowercase(ServiceExecutableName), Lowercase(Candidate));
    if ExecutableMarker > 0 then
      Candidate := Copy(Candidate, 1, ExecutableMarker + Length(ServiceExecutableName) - 1);
  end;

  Result := (CompareText(Candidate, ExpandConstant('{app}\App\' + ServiceExecutableName)) = 0)
    or (CompareText(Candidate, ExpandConstant('{app}\Service\' + ServiceExecutableName)) = 0);
end;

function GetServiceImagePath(var ImagePath: string): Boolean;
begin
  Result := RegQueryStringValue(HKLM, ServiceKey, 'ImagePath', ImagePath);
end;

function FailWith(const Message: string): Boolean;
begin
  LastInstallerError := Message;
  Result := False;
end;

function QueryOwnedServiceState(): Cardinal;
var
  Manager, Service: NativeUInt;
  Status: TServiceStatus;
begin
  Result := 0;
  Manager := OpenSCManager(0, 0, 1);  // SC_MANAGER_CONNECT
  if Manager = 0 then
    exit;
  try
    Service := OpenService(Manager, ServiceName, 4);  // SERVICE_QUERY_STATUS
    if Service <> 0 then
    begin
      try
        if QueryServiceStatus(Service, Status) then
          Result := Status.CurrentState;
      finally
        CloseServiceHandle(Service);
      end;
    end;
  finally
    CloseServiceHandle(Manager);
  end;
end;

function StopOwnedService(ConfirmCoreStopped: Boolean): Boolean;
var
  ImagePath, ServiceExecutablePath: string;
  ResultCode: Integer;
  Attempt: Integer;
  State: Cardinal;
begin
  Result := True;
  LastInstallerError := '';
  if not ServiceExists() then
    exit;

  if not GetServiceImagePath(ImagePath) then
  begin
    Result := FailWith('无法读取 ClashTrayService 的服务路径。为避免误删其他服务，安装已停止。');
    exit;
  end;

  if not IsOwnedServicePath(ImagePath) then
  begin
    Result := FailWith('系统中已有同名 ClashTrayService，但它不是 ClashTray 服务。请先检查该服务后再安装。');
    exit;
  end;

  State := QueryOwnedServiceState();
  if State = ServiceStopped then
    exit;

  if ConfirmCoreStopped then
  begin
    ServiceExecutablePath := ExpandConstant('{app}\App\' + ServiceExecutableName);
    if not Exec(ServiceExecutablePath, '--stop-owned-core', ExtractFileDir(ServiceExecutablePath),
      SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    begin
      Result := FailWith('无法确认 Mihomo 已停止且 TUN 已关闭。已保留服务、文件和恢复记录，请修复服务后重试。');
      exit;
    end;
  end;

  if State <> ServiceStopPending then
  begin
    if not RunSc('stop ' + ServiceName, ResultCode) then
    begin
      Result := FailWith('无法调用 Windows 服务控制器停止 ClashTrayService。');
      exit;
    end;
    if (ResultCode <> 0) and (ResultCode <> ErrorServiceNotActive)
      and (ResultCode <> ErrorServiceCannotAcceptControl) then
    begin
      Result := FailWith(Format('停止 ClashTrayService 失败（错误代码 %d）。', [ResultCode]));
      exit;
    end;
  end;

  for Attempt := 1 to 600 do
  begin
    if not ServiceExists() or (QueryOwnedServiceState() = ServiceStopped) then
      exit;
    Sleep(100);
  end;

  Result := FailWith('ClashTrayService 未能在规定时间内停止，卸载/升级已中止。');
end;

function RemoveOwnedService(): Boolean;
var
  ImagePath: string;
  ResultCode: Integer;
  Attempt: Integer;
begin
  Result := True;
  LastInstallerError := '';
  if not ServiceExists() then
    exit;

  if not GetServiceImagePath(ImagePath) then
  begin
    Result := FailWith('无法读取 ClashTrayService 的服务路径。为避免误删其他服务，操作已停止。');
    exit;
  end;

  if not IsOwnedServicePath(ImagePath) then
  begin
    Result := FailWith('系统中已有同名 ClashTrayService，但它不是 ClashTray 服务。请先检查该服务。');
    exit;
  end;

  if not RunSc('delete ' + ServiceName, ResultCode) then
  begin
    Result := FailWith('无法调用 Windows 服务控制器删除 ClashTrayService。');
    exit;
  end;
  if (ResultCode <> 0) and (ResultCode <> ErrorServiceDoesNotExist) and (ResultCode <> ErrorServiceMarkedForDelete) then
  begin
    Result := FailWith(Format('删除 ClashTrayService 失败（错误代码 %d）。', [ResultCode]));
    exit;
  end;

  for Attempt := 1 to 100 do
  begin
    if not ServiceExists() then
      exit;
    Sleep(100);
  end;

  Result := FailWith('ClashTrayService 仍在等待删除，请稍后重试。');
end;

function CaptureOwnedServiceConfiguration(): Boolean;
var
  State: Cardinal;
begin
  Result := True;
  ServiceBackupExists := ServiceExists();
  if not ServiceBackupExists then
    exit;

  if not GetServiceImagePath(OldServiceImagePath) or not IsOwnedServicePath(OldServiceImagePath) then
  begin
    Result := FailWith('无法确认旧版 ClashTrayService 属于此安装目录，升级已停止。');
    exit;
  end;

  State := QueryOwnedServiceState();
  if (State <> ServiceStopped) and (State <> ServiceRunning) then
  begin
    Result := FailWith('旧版 ClashTrayService 状态暂无法确认。请等待服务状态稳定后重试。');
    exit;
  end;
  OldServiceWasRunning := State = ServiceRunning;
end;

// Escape a single argument for the Windows native command line parser.
function QuoteProcessArgument(const Value: string): string;
var
  I, Backslashes: Integer;
begin
  Result := '"';
  Backslashes := 0;
  for I := 1 to Length(Value) do
  begin
    if Value[I] = '\' then
      Backslashes := Backslashes + 1
    else
    begin
      if Value[I] = '"' then
        Result := Result + StringOfChar('\', Backslashes + 1);
      Result := Result + StringOfChar('\', Backslashes) + Value[I];
      Backslashes := 0;
    end;
  end;
  Result := Result + StringOfChar('\', Backslashes * 2) + '"';
end;

function ConfigureServiceImagePath(const ImagePath: string): Boolean;
var
  ResultCode: Integer;
begin
  if not RunSc('config ' + ServiceName + ' binPath= ' + QuoteProcessArgument(ImagePath), ResultCode) then
  begin
    Result := FailWith('无法调用 Windows 服务控制器更新 ClashTrayService 路径。');
    exit;
  end;
  Result := ResultCode = 0;
  if not Result then
    Result := FailWith(Format('更新 ClashTrayService 路径失败（错误代码 %d）。', [ResultCode]));
end;

function WaitForServiceRunning(): Boolean;
var
  Attempt: Integer;
begin
  for Attempt := 1 to 100 do
  begin
    if QueryOwnedServiceState() = ServiceRunning then
    begin
      Result := True;
      exit;
    end;
    Sleep(100);
  end;
  Result := FailWith('ClashTrayService 未能在规定时间内进入运行状态。');
end;

function GetActiveSessionUserSid(): string;
var
  PowerShellPath: string;
  Params: string;
  ResultCode: Integer;
  Output: TExecOutput;
  I: Integer;
  Line: string;
begin
  Result := '';
  PowerShellPath := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  if not FileExists(PowerShellPath) then
  begin
    Log('Setup: PowerShell not found; cannot resolve the active-session user SID.');
    exit;
  end;

  // The spawned PowerShell shares the installer's session. Resolving the user
  // through the session's explorer.exe owner yields the interactive account
  // that will run ClashTray, even when the installer itself was elevated with
  // over-the-shoulder administrator credentials (where whoami would report the
  // administrator instead).
  Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "'
    + '$ErrorActionPreference = ''Stop''; '
    + '$sessionId = (Get-Process -Id $PID).SessionId; '
    + '$explorer = Get-CimInstance Win32_Process | Where-Object { $_.Name -eq ''explorer.exe'' -and $_.SessionId -eq $sessionId } | Select-Object -First 1; '
    + 'if ($null -eq $explorer) { exit 2 }; '
    + '$owner = Invoke-CimMethod -InputObject $explorer -MethodName GetOwner; '
    + 'if ($owner.ReturnValue -ne 0) { exit 3 }; '
    + '$account = New-Object System.Security.Principal.NTAccount($owner.Domain, $owner.User); '
    + 'Write-Output $account.Translate([System.Security.Principal.SecurityIdentifier]).Value"';
  if not ExecAndCaptureOutput(
    PowerShellPath,
    Params,
    '',
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode,
    Output) then
  begin
    Log('Setup: failed to run the active-session SID probe.');
    exit;
  end;
  if ResultCode <> 0 then
  begin
    Log(Format('Setup: active-session SID probe exited with code %d.', [ResultCode]));
    exit;
  end;

  for I := 0 to GetArrayLength(Output.StdOut) - 1 do
  begin
    Line := Trim(Output.StdOut[I]);
    if Pos('S-1-', Line) = 1 then
    begin
      Result := Line;
      Log('Setup: active-session user SID is ' + Result + '.');
      exit;
    end;
  end;

  Log('Setup: active-session SID probe returned no SID line.');
end;

function GetCurrentUserSid(): string; forward;

function ResolveInstallUserSid(): string;
begin
  // Prefer the interactive session user so over-the-shoulder elevation keeps
  // per-user decisions (Windows App Runtime registration, service --user-sid)
  // anchored to the account that will actually run ClashTray.
  Result := GetActiveSessionUserSid();
  if Result = '' then
  begin
    Log('Setup: falling back to the installer identity (whoami) for the user SID.');
    Result := GetCurrentUserSid();
  end;
end;

function GetCurrentUserSid(): string;
var
  ResultCode: Integer;
  Output: TExecOutput;
  Line: string;
  StartIndex: Integer;
  EndIndex: Integer;
  I: Integer;
begin
  Result := '';
  if not ExecAndCaptureOutput(
    ExpandConstant('{sys}\whoami.exe'),
    '/user /fo csv /nh',
    '',
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode,
    Output) then
  begin
    Log('Setup: failed to run whoami for the installer identity SID.');
    exit;
  end;
  if ResultCode <> 0 then
  begin
    Log(Format('Setup: whoami exited with code %d.', [ResultCode]));
    exit;
  end;

  for I := 0 to GetArrayLength(Output.StdOut) - 1 do
  begin
    Line := Output.StdOut[I];
    StartIndex := Pos('S-1-', Line);
    if StartIndex = 0 then
      continue;

    EndIndex := StartIndex;
    while (EndIndex <= Length(Line)) and (Line[EndIndex] <> '"') and (Line[EndIndex] <> ',') and (Line[EndIndex] <> ' ') do
      Inc(EndIndex);
    Result := Copy(Line, StartIndex, EndIndex - StartIndex);
    Log('Setup: installer identity (whoami) user SID is ' + Result + '.');
    exit;
  end;

  Log('Setup: whoami output contained no SID.');
end;

function CheckUpgradeDirectories(): Boolean;
var
  I: Integer;
begin
  UpgradeDirectories[0].Path := ExpandConstant('{app}\App');
  UpgradeDirectories[1].Path := ExpandConstant('{app}\Service');
  UpgradeDirectories[2].Path := ExpandConstant('{commonappdata}\ClashTray\core');
  UpgradeDirectories[3].Path := ExpandConstant('{commonappdata}\ClashTray\ui');
  UpgradeDirectories[4].Path := ExpandConstant('{commonappdata}\ClashTray\geo');
  for I := 0 to GetArrayLength(UpgradeDirectories) - 1 do
  begin
    UpgradeDirectories[I].Backup := UpgradeDirectories[I].Path + '.previous';
    if DirExists(UpgradeDirectories[I].Backup) or FileExists(UpgradeDirectories[I].Backup) then
    begin
      Result := FailWith(Format('检测到旧版升级备份：%s。请先保留该路径并联系项目仓库。', [UpgradeDirectories[I].Backup]));
      exit;
    end;
  end;
  Result := True;
end;

function BackupExistingInstall(): Boolean;
var
  I, Attempt: Integer;
begin
  for I := 0 to GetArrayLength(UpgradeDirectories) - 1 do
    if DirExists(UpgradeDirectories[I].Path) then
    begin
      // SCM can report STOPPED just before the last executable handle closes.
      for Attempt := 1 to 20 do
      begin
        if RenameFile(UpgradeDirectories[I].Path, UpgradeDirectories[I].Backup) then
        begin
          UpgradeDirectories[I].Moved := True;
          break;
        end;
        Sleep(100);
      end;
      if not UpgradeDirectories[I].Moved then
      begin
        Result := FailWith(Format('无法暂存旧版安装目录：%s', [UpgradeDirectories[I].Path]));
        exit;
      end;
    end;
  Result := True;
end;

function RestorePreviousInstall(): Boolean;
var
  I: Integer;
begin
  for I := GetArrayLength(UpgradeDirectories) - 1 downto 0 do
    if UpgradeDirectories[I].Moved then
    begin
      if DirExists(UpgradeDirectories[I].Path) and not DelTree(UpgradeDirectories[I].Path, True, True, True) then
      begin
        Result := FailWith(Format('无法移除失败的升级目录：%s', [UpgradeDirectories[I].Path]));
        exit;
      end;
      if not RenameFile(UpgradeDirectories[I].Backup, UpgradeDirectories[I].Path) then
      begin
        Result := FailWith(Format('无法恢复旧版安装目录：%s', [UpgradeDirectories[I].Path]));
        exit;
      end;
      UpgradeDirectories[I].Moved := False;
    end;
  Result := True;
end;

procedure DeletePreviousInstallBackups();
var
  I: Integer;
begin
  for I := 0 to GetArrayLength(UpgradeDirectories) - 1 do
    if UpgradeDirectories[I].Moved then
    begin
      if DelTree(UpgradeDirectories[I].Backup, True, True, True) then
        UpgradeDirectories[I].Moved := False
      else
        Log('Setup: could not remove the completed upgrade backup ' + UpgradeDirectories[I].Backup);
    end;
end;

function RollbackFailedInstall(): Boolean;
var
  ResultCode: Integer;
begin
  Result := False;
  if NewServiceStartAttempted and not StopOwnedService(False) then
    exit;
  if NewServiceCreated and not RemoveOwnedService() then
    exit;
  if not RestorePreviousInstall() then
    exit;
  if ServiceImagePathChanged and not ConfigureServiceImagePath(OldServiceImagePath) then
    exit;

  if OldServiceStopped and OldServiceWasRunning then
  begin
    if not RunSc('start ' + ServiceName, ResultCode) then
    begin
      Result := FailWith('无法重新启动旧版 ClashTrayService。');
      exit;
    end;
    if (ResultCode <> 0) and (ResultCode <> ErrorServiceAlreadyRunning) then
    begin
      Result := FailWith(Format('重新启动旧版 ClashTrayService 失败（错误代码 %d）。', [ResultCode]));
      exit;
    end;
    if not WaitForServiceRunning() then
      exit;
  end;
  Result := True;
end;

function VerifyInstalledService(): Boolean;
var
  ServiceExecutablePath: string;
  ResultCode: Integer;
  Attempt: Integer;
begin
  Result := False;
  ServiceExecutablePath := ExpandConstant('{app}\App\ClashTray.Service.exe');
  ResultCode := -1;
  for Attempt := 1 to 5 do
  begin
    if Exec(
      ServiceExecutablePath,
      '--verify-service',
      ExtractFileDir(ServiceExecutablePath),
      SW_HIDE,
      ewWaitUntilTerminated,
      ResultCode) and (ResultCode = 0) then
    begin
      Result := True;
      exit;
    end;
    Sleep(500);
  end;

  if ResultCode = 3 then
    LastInstallerError := '新版 ClashTrayService 的命名管道协议检查失败：桌面程序与服务协议不兼容。'
  else if ResultCode = 5 then
    LastInstallerError := '新版 ClashTrayService 已启动，但状态查询未成功。'
  else if ResultCode = 6 then
    LastInstallerError := '新版 ClashTrayService 报告的运行绑定不完整。'
  else
    LastInstallerError := Format('新版 ClashTrayService 的命名管道状态检查失败（退出代码 %d）。', [ResultCode]);
end;

function InstallService(): Boolean;
var
  ServiceExecutablePath, ImagePath: string;
  Params: string;
  ResultCode: Integer;
begin
  Result := False;
  LastInstallerError := '';
  ServiceExecutablePath := ExpandConstant('{app}\App\ClashTray.Service.exe');
  if not FileExists(ServiceExecutablePath) then
  begin
    LastInstallerError := '安装包缺少 ClashTray.Service.exe。';
    exit;
  end;

  ImagePath := '"' + ServiceExecutablePath + '" --user-sid=' + InstallUserSid;
  if ServiceBackupExists then
  begin
    if not ConfigureServiceImagePath(ImagePath) then
      exit;
    ServiceImagePathChanged := True;
  end
  else
  begin
    Params := 'create ' + ServiceName + ' binPath= ' + QuoteProcessArgument(ImagePath)
      + ' start= auto type= own error= normal DisplayName= "ClashTray Service" obj= LocalSystem';
    if not RunSc(Params, ResultCode) then
    begin
      LastInstallerError := '无法调用 Windows 服务控制器创建 ClashTrayService。';
      exit;
    end;
    if ResultCode <> 0 then
    begin
      LastInstallerError := Format('创建 ClashTrayService 失败（错误代码 %d）。', [ResultCode]);
      exit;
    end;
    NewServiceCreated := True;
    if not RunSc('description ' + ServiceName + ' "ClashTray Mihomo lifecycle and TUN service"', ResultCode)
      or (ResultCode <> 0) then
    begin
      LastInstallerError := Format('设置 ClashTrayService 描述失败（错误代码 %d）。', [ResultCode]);
      exit;
    end;
  end;

  NewServiceStartAttempted := True;
  if not RunSc('start ' + ServiceName, ResultCode) then
  begin
    LastInstallerError := '无法启动 ClashTrayService。';
    exit;
  end;
  if (ResultCode <> 0) and (ResultCode <> ErrorServiceAlreadyRunning) then
  begin
    if ResultCode = ErrorServiceRequestTimeout then
      LastInstallerError := '启动 ClashTrayService 失败（错误代码 1053）。服务未及时响应启动请求；请查看 Windows 事件日志，并把 %ProgramData%\ClashTray\logs 下最新的服务日志发给项目仓库以便排查。'
    else
      LastInstallerError := Format('启动 ClashTrayService 失败（错误代码 %d）。', [ResultCode]);
    exit;
  end;

  if not WaitForServiceRunning() then
    exit;

  // A running SCM entry is not enough: prove the installed service answers
  // the current named-pipe protocol with a valid status before committing.
  Result := VerifyInstalledService();
end;

function GetInstalledServiceExecutable(): string;
begin
  Result := ExpandConstant('{app}\App\ClashTray.Service.exe');
  if not FileExists(Result) then
    Result := ExpandConstant('{app}\Service\ClashTray.Service.exe');
end;

function RestoreOwnedProxyState(): Boolean;
var
  ServiceExecutablePath: string;
  ResultCode: Integer;
begin
  Result := False;
  ServiceExecutablePath := GetInstalledServiceExecutable();
  if not FileExists(ServiceExecutablePath) then
  begin
    LastInstallerError := '找不到 ClashTray 服务程序，无法在卸载前恢复 System Proxy。';
    exit;
  end;

  if not Exec(
    ServiceExecutablePath,
    '--restore-owned-proxy',
    ExtractFileDir(ServiceExecutablePath),
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode) then
  begin
    LastInstallerError := '无法启动 ClashTray 的代理恢复流程。';
    exit;
  end;
  if ResultCode = 2 then
  begin
    // Another proxy client changed the registry after ClashTray enabled its
    // proxy. Do not overwrite that client; the recorded state stays for a
    // later manual retry if the user keeps ClashTray data.
    Log('Setup: System Proxy is now owned by another client; leaving its state untouched.');
    Result := True;
    exit;
  end;
  if ResultCode <> 0 then
  begin
    LastInstallerError := Format('恢复 ClashTray 拥有的 System Proxy 状态失败（错误代码 %d）。恢复记录已保留，可在解决后重新运行卸载。', [ResultCode]);
    exit;
  end;

  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  NeedsRestart := False;
  if InstallPrepared then
    exit;
  if InstallMutationStarted then
  begin
    Result := '请退出安装程序，等待旧版恢复后重新运行安装。';
    exit;
  end;
  if CheckForMutexes('Local\ClashTray.Desktop.SingleInstance') then
  begin
    Result := '请先从托盘退出正在运行的 ClashTray，然后重新运行安装程序。';
    exit;
  end;

  if not CheckUpgradeDirectories() or not CaptureOwnedServiceConfiguration() then
  begin
    Result := LastInstallerError;
    exit;
  end;
  InstallUserSid := ResolveInstallUserSid();
  if InstallUserSid = '' then
  begin
    Result := '无法确定当前 Windows 用户 SID，不能安全配置服务管道权限。';
    exit;
  end;

  if not StopOwnedService(False) then
  begin
    Result := LastInstallerError;
    exit;
  end;

  OldServiceStopped := ServiceBackupExists;
  InstallMutationStarted := True;
  if not BackupExistingInstall() then
  begin
    Result := LastInstallerError;
    exit;
  end;
  InstallPrepared := True;
end;

procedure InstallVerifiedService();
begin
  ServiceVerified := InstallService();
  if ServiceVerified then
    exit;

  ServiceVerificationError := LastInstallerError;
  if NewServiceStartAttempted and StopOwnedService(False) then
    NewServiceStartAttempted := False;
  Log('Setup: service verification failed. ' + ServiceVerificationError);
end;

function IsServiceVerified(): Boolean;
begin
  Result := ServiceVerified;
end;

function RequireServiceVerification(Param: string): string;
begin
  if not ServiceVerified then
  begin
    if ServiceVerificationError = '' then
      ServiceVerificationError := '新版 ClashTrayService 尚未通过安装检查。';
    RaiseException(ServiceVerificationError);
  end;
  Result := 'yes';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and ServiceVerified then
  begin
    InstallCommitted := True;
    DeletePreviousInstallBackups();
    DeleteFile(ExpandConstant('{app}\ClashTray.Setup.exe'));
  end;
end;

procedure DeinitializeSetup();
var
  Message: string;
begin
  if InstallCommitted or not InstallMutationStarted then
    exit;
  // Inno has finished removing the failed payload before restoring our backups.
  if RollbackFailedInstall() then
    Log('Setup: installer rollback completed.')
  else
  begin
    Message := '无法完成安装回滚：' + LastInstallerError + #13#10
      + '请保留尚存的 .previous 备份目录，并联系项目仓库。';
    Log(Message);
    SuppressibleMsgBox(Message, mbError, MB_OK, IDOK);
  end;
end;

function InitializeUninstall(): Boolean;
var
  Choice: Integer;
begin
  Result := False;
  if CheckForMutexes('Local\ClashTray.Desktop.SingleInstance') then
  begin
    Log('Uninstall blocked: ClashTray desktop is still running.');
    SuppressibleMsgBox('请先从托盘退出正在运行的 ClashTray，然后重新运行卸载程序。', mbError, MB_OK, IDOK);
    exit;
  end;

  if UninstallSilent then
  begin
    Choice := IDYES;
    Log('Silent uninstall retains ClashTray configurations, subscriptions and logs.');
  end
  else
    Choice := SuppressibleMsgBox(
      '是否保留 ClashTray 的配置、订阅和日志？' + #13#10 + #13#10
        + '选择“是”保留数据，选择“否”删除数据，选择“取消”停止卸载。',
      mbConfirmation,
      MB_YESNOCANCEL,
      IDYES);
  if Choice = IDCANCEL then
    exit;

  DeleteUserData := Choice = IDNO;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  // Inno Setup 7 does not call PrepareToUninstall. usUninstall runs after the
  // user confirms uninstall and before Inno removes files, so safety cleanup
  // must finish here. On failure the installer aborts and keeps every file and
  // recovery record needed for a retry.
  if CurUninstallStep = usUninstall then
  begin
    LastInstallerError := '';
    if not StopOwnedService(True) then
    begin
      Log('Uninstall aborted before file removal: ' + LastInstallerError);
      SuppressibleMsgBox(LastInstallerError, mbError, MB_OK, IDOK);
      Abort;
    end;

    if not RestoreOwnedProxyState() then
    begin
      Log('Uninstall aborted before file removal: ' + LastInstallerError);
      SuppressibleMsgBox(LastInstallerError, mbError, MB_OK, IDOK);
      Abort;
    end;

    if not RemoveOwnedService() then
    begin
      Log('Uninstall aborted before file removal: ' + LastInstallerError);
      SuppressibleMsgBox(LastInstallerError, mbError, MB_OK, IDOK);
      Abort;
    end;
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    RemoveOwnedStartupEntry();
    if DeleteUserData then
    begin
      DelTree(ExpandConstant('{localappdata}\ClashTray'), True, True, True);
      DelTree(ExpandConstant('{commonappdata}\ClashTray'), True, True, True);
    end;
  end;
end;
