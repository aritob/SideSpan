#ifndef AppVersion
  #define AppVersion "1.0.0"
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
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SideSpan"; ValueData: """{app}\SideSpan.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; Scoped inbound firewall rules (TCP 48984,48989,49010,8765 / UDP 48995,48998-49000,5353)
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-TCP"""; Flags: runhidden waituntilterminated
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-UDP"""; Flags: runhidden waituntilterminated
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""SideSpan-Host-TCP"" dir=in action=allow protocol=TCP localport=48984,48989,49010,8765 profile=private,public"; Flags: runhidden waituntilterminated
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""SideSpan-Host-UDP"" dir=in action=allow protocol=UDP localport=48995,48998-49000,5353 profile=private,public"; Flags: runhidden waituntilterminated
Filename: "{app}\SideSpan.exe"; Description: "Launch SideSpan"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Safely stop only SideSpan-owned processes, run semantic display recovery, and remove scoped firewall rules
Filename: "taskkill"; Parameters: "/IM SideSpan.exe /F"; Flags: runhidden waituntilterminated; RunOnceId: "KillSideSpanLauncher"
Filename: "taskkill"; Parameters: "/IM SideSpan.Host.exe /F"; Flags: runhidden waituntilterminated; RunOnceId: "KillSideSpanHost"
Filename: "powershell"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Get-CimInstance Win32_Process -Filter \""Name='sunshine.exe'\"" | Where-Object {{ $_.ExecutablePath -eq '{app}\runtime\sunshine\sunshine.exe' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}"""; Flags: runhidden waituntilterminated; RunOnceId: "KillPrivateSunshine"
Filename: "{app}\runtime\host\SideSpan.Host.exe"; Parameters: "--recover-only"; Flags: runhidden waituntilterminated; RunOnceId: "RecoverDisplay"
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-TCP"""; Flags: runhidden waituntilterminated; RunOnceId: "DelFwTcp"
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""SideSpan-Host-UDP"""; Flags: runhidden waituntilterminated; RunOnceId: "DelFwUdp"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\runtime"
Type: dirifempty; Name: "{app}"

[Code]
function IsVddInstalled(): Boolean;
begin
  Result := DirExists('C:\VirtualDisplayDriver') or
            RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\MttVDD') or
            RegKeyExists(HKLM, 'SOFTWARE\VirtualDrivers');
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
  DataDir: String;
begin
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
