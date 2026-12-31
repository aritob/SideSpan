#ifndef AppVersion
  #error "AppVersion must be passed via /DAppVersion=..."
#endif
#ifndef AppUrl
  #define AppUrl ""
#endif
#ifndef StagingDir
  #define StagingDir "..\..\..\.local\tmp\staging-win"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\..\dist"
#endif

[Setup]
AppId={{8E3C6B2A-4D7F-4A91-B5C2-9F0E1D2C3A45}
AppName=SideSpan
AppVersion={#AppVersion}
AppVerName=SideSpan {#AppVersion}
AppPublisher=SideSpan Contributors
#if AppUrl != ""
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
#endif
DefaultDirName={autopf}\SideSpan
DefaultGroupName=SideSpan
DisableProgramGroupPage=yes
LicenseFile=..\..\..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=SideSpan-Setup-{#AppVersion}-x64
SetupIconFile=..\..\..\src\windows\SideSpan.Host\Assets\SideSpan.ico
UninstallDisplayIcon={app}\SideSpan.exe
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
UsedUserAreasWarning=no
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#AppVersion}.0
VersionInfoProductVersion={#AppVersion}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional icons:"; Flags: unchecked
Name: "autostart"; Description: "Start SideSpan minimized to system tray at Windows sign-in"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#StagingDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\SideSpan"; Filename: "{app}\SideSpan.exe"
Name: "{autodesktop}\SideSpan"; Filename: "{app}\SideSpan.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SideSpan"; ValueData: """{app}\SideSpan.exe"" --minimized"; Tasks: autostart

[Run]
; Scoped inbound firewall rules (TCP 48984,48989,49010,8765 / UDP 48995,48998-49000,5353)
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-TCP"""; Flags: runhidden waituntilterminated
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-UDP"""; Flags: runhidden waituntilterminated
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""SideSpan-Host-TCP"" dir=in action=allow protocol=TCP localport=48984,48989,49010,8765 profile=private,public"; Flags: runhidden waituntilterminated
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""SideSpan-Host-UDP"" dir=in action=allow protocol=UDP localport=48995,48998-49000,5353 profile=private,public"; Flags: runhidden waituntilterminated
Filename: "{app}\SideSpan.exe"; Description: "Launch SideSpan"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; P0-02: Stop ONLY processes whose normalized full ExecutablePath matches THIS installation directory.
; Never uses `taskkill /IM` so concurrent portable instances in other folders survive untouched.
Filename: "{app}\runtime\host\SideSpan.Host.exe"; Parameters: "--recover-only"; Flags: runhidden waituntilterminated; RunOnceId: "RecoverDisplay"
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-TCP"""; Flags: runhidden waituntilterminated; RunOnceId: "DelFwTcp"
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-UDP"""; Flags: runhidden waituntilterminated; RunOnceId: "DelFwUdp"

[UninstallDelete]
; P0-02: NEVER recursively delete {app}\runtime; Inno Setup removes only its own tracked files,
; and dirifempty reclaims empty folders while preserving arbitrary user files.
Type: dirifempty; Name: "{app}\runtime\host"
Type: dirifempty; Name: "{app}\runtime\mac"
Type: dirifempty; Name: "{app}\runtime\sunshine"
Type: dirifempty; Name: "{app}\runtime"
Type: dirifempty; Name: "{app}"

[Code]
function IsVddInstalled(): Boolean;
begin
  Result := DirExists('C:\VirtualDisplayDriver') or
            RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\MttVDD') or
            RegKeyExists(HKLM, 'SOFTWARE\VirtualDrivers');
end;

function EscapePowerShellSingleQuoted(const S: String): String;
begin
  Result := S;
  StringChangeEx(Result, '''', '''''', True);
end;

procedure StopInstalledProcessesByFullPath();
var
  AppDir, PsCmd: String;
  ResultCode: Integer;
begin
  AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  PsCmd :=
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' +
    '$root = [System.IO.Path]::GetFullPath(''' + EscapePowerShellSingleQuoted(AppDir) + '''); ' +
    '$targets = @(' +
      '[System.IO.Path]::GetFullPath((Join-Path $root ''SideSpan.exe'')), ' +
      '[System.IO.Path]::GetFullPath((Join-Path $root ''runtime\host\SideSpan.Host.exe'')), ' +
      '[System.IO.Path]::GetFullPath((Join-Path $root ''runtime\sunshine\sunshine.exe''))' +
    '); ' +
    'Get-CimInstance Win32_Process -Filter \"Name=''SideSpan.exe'' OR Name=''SideSpan.Host.exe'' OR Name=''sunshine.exe''\" | ' +
    'ForEach-Object { ' +
      'if ($_.ExecutablePath) { ' +
        '$exe = [System.IO.Path]::GetFullPath($_.ExecutablePath); ' +
        'if ($targets | Where-Object { [string]::Equals($_, $exe, [System.StringComparison]::OrdinalIgnoreCase) }) { ' +
          'Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue ' +
        '} ' +
      '} ' +
    '}"';
  Exec('powershell.exe', PsCmd, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  VddStatus: String;
begin
  if IsVddInstalled() then
    VddStatus := 'Virtual Display Driver (MttVDD): Detected (no action required).'
  else
    VddStatus := 'Virtual Display Driver (MttVDD): NOT detected. Install from https://github.com/VirtualDrivers/Virtual-Display-Driver (MIT license) after setup.';

  Result := MemoDirInfo + NewLine + NewLine +
            'Firewall Rules:' + NewLine +
            Space + 'SideSpan-Host-TCP (inbound 48984,48989,49010,8765)' + NewLine +
            Space + 'SideSpan-Host-UDP (inbound 48995,48998-49000,5353)' + NewLine + NewLine +
            'Display Driver Check:' + NewLine +
            Space + VddStatus;
  if MemoTasksInfo <> '' then
    Result := Result + NewLine + NewLine + MemoTasksInfo;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrCode: Integer;
begin
  if (CurStep = ssPostInstall) and (not WizardSilent) and (not IsVddInstalled()) then
  begin
    if MsgBox(
      'SideSpan needs Virtual Display Driver (MttVDD, MIT license) to create the virtual extended display on Windows.' + #13#10 + #13#10 +
      'It was not detected on this PC. Would you like to open the official Virtual Display Driver release page?',
      mbInformation, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'https://github.com/VirtualDrivers/Virtual-Display-Driver/releases', '', '', SW_SHOWNORMAL, ewNoWait, ErrCode);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir, RunKey, Command, Launcher: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopInstalledProcessesByFullPath();
    RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
    Launcher := ExpandConstant('{app}\SideSpan.exe');
    if RegQueryStringValue(HKCU, RunKey, 'SideSpan', Command) then
    begin
      Command := Trim(Command);
      if (CompareText(Command, '"' + Launcher + '" --minimized') = 0) or
         (CompareText(Command, '"' + Launcher + '"') = 0) or
         (CompareText(Command, Launcher) = 0) then
        RegDeleteValue(HKCU, RunKey, 'SideSpan');
    end;
  end;
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{localappdata}\SideSpan');
    if DirExists(DataDir) then
    begin
      if MsgBox('Do you also want to remove SideSpan user settings and logs under ' + DataDir + '?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
