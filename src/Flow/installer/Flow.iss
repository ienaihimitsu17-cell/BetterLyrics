; Flow installer (Inno Setup 6). Built by .github/workflows/build-flow.yml:
;   iscc /DAppVersion=0.1.123 /DSourceDir=<publish folder> /DOutputDir=<out> Flow.iss
; Per-user install (no admin): %LOCALAPPDATA%\Programs\Flow. Settings, logs and caches stay in %LOCALAPPDATA%\Flow.

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\..\out\Flow"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\..\out"
#endif
#define KoreanIsl AddBackslash(CompilerPath) + "Languages\Korean.isl"

[Setup]
AppId={{6E3C1F0A-4B7D-4C2E-9A51-2F8D7B1C9E40}
AppName=Flow
AppVersion={#AppVersion}
AppVerName=Flow {#AppVersion}
AppPublisher=Flow
DefaultDirName={localappdata}\Programs\Flow
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=FlowSetup-{#AppVersion}
SetupIconFile=..\Flow.App\Assets\Flow.ico
UninstallDisplayIcon={app}\Flow.exe
UninstallDisplayName=Flow
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
MinVersion=10.0.19041

[Languages]
#if FileExists(KoreanIsl)
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"
#else
Name: "en"; MessagesFile: "compiler:Default.isl"
#endif

[CustomMessages]
DesktopIcon=바탕화면에 아이콘 만들기
Autostart=PC를 켜면 Flow 자동 실행 (추천)
LaunchFlow=Flow 실행
InstallPear=음악 앱(Pear) 받아서 같이 설치 (Flow가 음악을 트는 앱이에요)
DownloadingPear=음악 앱(Pear)을 받는 중이에요...
InstallingPear=음악 앱(Pear)을 설치하는 중이에요...
Shortcuts=바로 가기:
Startup=시작:
MusicApp=음악 앱:

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; GroupDescription: "{cm:Shortcuts}"
Name: "autostart"; Description: "{cm:Autostart}"; GroupDescription: "{cm:Startup}"
Name: "pear"; Description: "{cm:InstallPear}"; GroupDescription: "{cm:MusicApp}"; Check: not PearInstalled

[InstallDelete]
; A copy installed from local code by "Flow 설치.cmd" turns into a normal, self-updating install.
Type: files; Name: "{app}\local-build"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Flow"; Filename: "{app}\Flow.exe"
Name: "{autodesktop}\Flow"; Filename: "{app}\Flow.exe"; Tasks: desktopicon

[Registry]
; The installer's choice is what Flow uses until the user changes it in Flow's settings.
Root: HKCU; Subkey: "Software\Flow"; ValueType: dword; ValueName: "InstallerAutostart"; ValueData: "1"; Tasks: autostart; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Flow"; ValueType: dword; ValueName: "InstallerAutostart"; ValueData: "0"; Tasks: not autostart; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Flow"; ValueData: """{app}\Flow.exe"" --autostart"; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\Flow.exe"; Description: "{cm:LaunchFlow}"; Flags: postinstall nowait skipifsilent
; An update installed by Flow itself (/FLOWRUN=...) starts Flow again in DeinitializeSetup, which
; runs whether the install worked or not.

[Code]
const
  FlowMutex = 'Local\Flow.SingleInstance';
  WebView2Key = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2KeyWow = 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

const
  PearUrl = 'https://github.com/ienaihimitsu17-cell/pear-desktop/releases/latest/download/Pear-Personal-Setup.exe';

function PearInstalled: Boolean;
begin
  // The personal Pear installs as youtube-music; that is the only one Flow can start and control.
  Result := FileExists(ExpandConstant('{localappdata}\Programs\youtube-music\YouTube Music.exe'));
end;

// Pear is downloaded only when it is missing and the box is checked; a failure never blocks Flow's own install.
procedure InstallPear;
var
  Code: Integer;
begin
  WizardForm.StatusLabel.Caption := CustomMessage('DownloadingPear');
  try
    DownloadTemporaryFile(PearUrl, 'Pear-Personal-Setup.exe', '', nil);
  except
    SuppressibleMsgBox('음악 앱(Pear)을 받지 못했어요. 인터넷 연결을 확인하고, Flow를 켠 뒤 안내에 따라 설치해 주세요.' + #13#10 + GetExceptionMessage, mbError, MB_OK, IDOK);
    exit;
  end;
  WizardForm.StatusLabel.Caption := CustomMessage('InstallingPear');
  if not Exec(ExpandConstant('{tmp}\Pear-Personal-Setup.exe'), '/S', '', SW_SHOW, ewWaitUntilTerminated, Code) or (Code <> 0) then
    SuppressibleMsgBox('음악 앱(Pear) 설치가 끝나지 않았어요. Flow를 켠 뒤 안내에 따라 설치해 주세요.', mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('pear') and not PearInstalled then
    InstallPear;
end;

function HasWebView2: Boolean;
var
  V: String;
begin
  Result :=
    (RegQueryStringValue(HKLM, WebView2KeyWow, 'pv', V) and (V <> '') and (V <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM, WebView2Key, 'pv', V) and (V <> '') and (V <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, WebView2Key, 'pv', V) and (V <> '') and (V <> '0.0.0.0'));
end;

function InitializeSetup: Boolean;
var
  Code: Integer;
begin
  Result := True;
  if not HasWebView2 then
  begin
    if SuppressibleMsgBox('Flow 화면을 그리는 Microsoft Edge WebView2 런타임이 이 PC에 없어요.' + #13#10 +
              '설치 페이지를 열까요? 설치한 뒤 Flow를 실행하면 돼요.', mbConfirmation, MB_YESNO, IDNO) = IDYES then
      ShellExec('open', 'https://developer.microsoft.com/microsoft-edge/webview2/', '', '', SW_SHOWNORMAL, ewNoWait, Code);
  end;
end;

// Ask a running Flow to close itself (it saves settings first) before files are replaced.
function WaitForFlowToClose(Seconds: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Seconds * 4 do
  begin
    if not CheckForMutexes(FlowMutex) then
    begin
      Result := True;
      exit;
    end;
    Sleep(250);
  end;
  Result := not CheckForMutexes(FlowMutex);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Exe: String;
begin
  Result := '';
  if not CheckForMutexes(FlowMutex) then exit;
  Exe := ExpandConstant('{app}\Flow.exe');
  if FileExists(Exe) then
    Exec(Exe, '--quit', '', SW_HIDE, ewNoWait, Code);
  if not WaitForFlowToClose(12) then
    Result := 'Flow가 실행 중이에요. 트레이 아이콘을 우클릭해서 "Flow 끝내기"를 누른 뒤 다시 시도해 주세요.';
end;

// After an update started by Flow: start Flow again, also when the install failed or was cancelled,
// so a failed update never leaves the user without Flow. "open" = the user had clicked Flow.
procedure DeinitializeSetup;
var
  Code: Integer;
  Run, Exe: String;
begin
  if not WizardSilent then exit;
  Run := ExpandConstant('{param:FLOWRUN|}');
  // Flow 0.1.83 and older start the update without /FLOWRUN: bring Flow back quietly for them too.
  if Run = '' then Run := 'autostart';
  Exe := ExpandConstant('{localappdata}\Programs\Flow\Flow.exe');
  if not FileExists(Exe) or CheckForMutexes(FlowMutex) then exit;
  if Run = 'open' then
    Exec(Exe, '', '', SW_SHOWNORMAL, ewNoWait, Code)
  else
    Exec(Exe, '--autostart', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

function InitializeUninstall: Boolean;
var
  Code: Integer;
  Exe: String;
begin
  Result := True;
  if not CheckForMutexes(FlowMutex) then exit;
  Exe := ExpandConstant('{app}\Flow.exe');
  if FileExists(Exe) then
    Exec(Exe, '--quit', '', SW_HIDE, ewNoWait, Code);
  if not WaitForFlowToClose(12) then
  begin
    SuppressibleMsgBox('Flow가 실행 중이에요. 트레이 아이콘을 우클릭해서 "Flow 끝내기"를 누른 뒤 다시 시도해 주세요.', mbError, MB_OK, IDOK);
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  // Flow itself may have written the startup entry (setting turned on later in the app).
  if CurUninstallStep = usUninstall then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Flow');
  if CurUninstallStep = usPostUninstall then
    if SuppressibleMsgBox('Flow 설정, 가사 저장본, 기록도 지울까요?' + #13#10 +
              '"아니요"를 누르면 다시 설치했을 때 그대로 이어서 쓸 수 있어요.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(ExpandConstant('{localappdata}\Flow'), True, True, True);
end;
