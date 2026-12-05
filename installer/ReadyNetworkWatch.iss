; Ready Network Watch installer (Inno Setup 6).
; Build with installer\build-installer.ps1: it publishes the app and passes AppVersion and SourceDir in.
;   ISCC.exe /DAppVersion=1.2.0 /DSourceDir=C:\path\to\publish ReadyNetworkWatch.iss
; Installs in Program Files with administrator rights, which the "full capture at sign-in" task needs anyway.
; Recorded traffic and settings live in %LOCALAPPDATA%\ReadyNetworkWatch; the uninstaller asks before deleting them.
; Before version 1.2 the app was called Traffic Atlas. Installing over it moves it to the new name: the old
; program folder, shortcuts, sign-in task and startup entry are removed, and the app moves its data folder over
; the first time it starts.
; Setup asks whether this PC gets the full app or the companion (records this PC's traffic for a PC with the full
; app to view over the local network). The companion is the same program with companion.mode next to it.
; A quiet install takes /TYPE=full or /TYPE=companion (otherwise the previous choice, else the full app).
; The app's own updater (Settings > Updates, or the companion window) downloads a new installer from GitHub Releases,
; checks its .sha256, and runs it with /SILENT /TYPE=<same as now> /RELAUNCH=1: Ready Network Watch starts again afterwards.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "publish"
#endif

#define AppName "Ready Network Watch"
#define AppExe "ReadyNetworkWatch.exe"
; The app reads and writes this task name and Run value for Settings > Start with Windows (Startup in
; Core\SystemActions.cs), so the installer and the app stay in sync.
#define TaskName "Ready Network Watch"
#define RunValue "ReadyNetworkWatch"
; Firewall blocks made from inside the app are named "Ready Network Watch - block ..." (older: "Traffic Atlas - block ...").
#define RulePrefix "Ready Network Watch - "
#define LegacyName "Traffic Atlas"
#define LegacyExe "TrafficAtlas.exe"
#define LegacyRunValue "TrafficAtlas"
#define LegacyRulePrefix "Traffic Atlas - "
#define CompanionName "Ready Network Watch Companion"
; Must match RemoteConst in Remote\RemoteCore.cs. Not "Ready Network Watch - ...": that prefix marks the user's own blocks.
#define CompanionRule "Ready Network Watch Companion"

[Setup]
; Never change AppId: it is how upgrades (including from Traffic Atlas) and the uninstaller find an existing installation.
AppId={{E7011657-E218-4AC3-99AB-3A69E16FE982}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=seenixh
AppPublisherURL=https://github.com/seenixh/ReadyNetworkWatch
AppSupportURL=https://github.com/seenixh/ReadyNetworkWatch/issues
AppUpdatesURL=https://github.com/seenixh/ReadyNetworkWatch/releases
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
DefaultDirName={autopf}\{#AppName}
; Don't reuse "...\Traffic Atlas" from an older install: the app moves to a folder with its new name.
UsePreviousAppDir=no
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\src\ReadyNetworkWatch\Assets\app.ico
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=Output
OutputBaseFilename=ReadyNetworkWatch-Setup-{#AppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
PrivilegesRequired=admin
; Close a running copy so its files can be replaced during an upgrade (an older Traffic Atlas is stopped in PrepareToInstall).
CloseApplications=force
RestartApplications=no
; The sign-in task and startup entry are per user, made for the account that runs the installer.
UsedUserAreasWarning=no

[Tasks]
Name: "startup"; Description: "Start {#AppName} when I sign in, with full capture (no permission prompt; also lets the Start menu shortcut open it with full capture)"; GroupDescription: "Startup:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; The dashboard is plain files: clear the old copy on upgrade so renamed or removed files don't linger.
Type: filesandordirs; Name: "{app}\wwwroot"
; Traffic Atlas, the same app under its old name: its program folder and shortcuts.
Type: filesandordirs; Name: "{autopf}\{#LegacyName}"; Check: LegacyDirIsNotApp
Type: files; Name: "{autoprograms}\{#LegacyName}.lnk"
Type: files; Name: "{autodesktop}\{#LegacyName}.lnk"
; Switching between the full app and the companion: [Icons] makes the right shortcut again.
Type: files; Name: "{autoprograms}\{#AppName}.lnk"
Type: files; Name: "{autodesktop}\{#AppName}.lnk"
Type: files; Name: "{autoprograms}\{#CompanionName}.lnk"
Type: files; Name: "{autodesktop}\{#CompanionName}.lnk"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "See where your PC's internet traffic goes"; Check: not IsCompanion
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "See where your PC's internet traffic goes"; Tasks: desktopicon; Check: not IsCompanion
Name: "{autoprograms}\{#CompanionName}"; Filename: "{app}\{#AppExe}"; Comment: "Records this PC's traffic for a PC running Ready Network Watch"; Check: IsCompanion
Name: "{autodesktop}\{#CompanionName}"; Filename: "{app}\{#AppExe}"; Comment: "Records this PC's traffic for a PC running Ready Network Watch"; Tasks: desktopicon; Check: IsCompanion

[UninstallDelete]
Type: files; Name: "{app}\companion.mode"

[Registry]
; The elevated task replaces the plain (limited mode) startup entry, so the app doesn't start twice at sign-in.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#RunValue}"; Flags: deletevalue; Tasks: startup
; The old name's startup entry would start a program that is no longer there.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#LegacyRunValue}"; Flags: deletevalue
; Remove the entry on uninstall even if it was turned on later from inside the app.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#RunValue}"; Flags: uninsdeletevalue

[Run]
; The companion answers paired PCs on TCP 47820 and "who's there?" broadcasts on UDP 47821, from the local network only.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#CompanionRule}"""; Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#CompanionRule}"" dir=in action=allow protocol=TCP localport=47820 remoteip=localsubnet program=""{app}\{#AppExe}"" profile=any enable=yes"; Flags: runhidden waituntilterminated; StatusMsg: "Letting paired PCs connect..."; Check: IsCompanion
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#CompanionRule}"" dir=in action=allow protocol=UDP localport=47821 remoteip=localsubnet program=""{app}\{#AppExe}"" profile=any enable=yes"; Flags: runhidden waituntilterminated; Check: IsCompanion
; Same task the app makes from Settings > Start with Windows: at sign-in, as administrator (full capture), 20 s after sign-in.
Filename: "{sys}\schtasks.exe"; Parameters: "/Create /F /TN ""{#TaskName}"" /TR ""\""{app}\{#AppExe}\"" --minimized"" /SC ONLOGON /RL HIGHEST /DELAY 0000:20"; Flags: runhidden waituntilterminated; StatusMsg: "Setting up start at sign-in..."; Tasks: startup
; schtasks leaves Windows' defaults on the task: stop it after 3 days, and don't run it on battery. The app lifts those.
Filename: "{app}\{#AppExe}"; Parameters: "--fix-startup-task"; Flags: runhidden waituntilterminated; Tasks: startup
; With the task, start as the signed-in user: the app hands over to the task and opens with full capture.
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{code:ProductName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser; Tasks: startup
; Without it, start it from here: setup already runs as administrator, so this is full capture too.
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{code:ProductName}}"; Flags: nowait postinstall skipifsilent; Tasks: not startup
; Started by the app's updater (/SILENT /RELAUNCH=1): start it again the same way, without asking.
Filename: "{app}\{#AppExe}"; Flags: nowait runasoriginaluser; Tasks: startup; Check: RelaunchAfterUpdate
Filename: "{app}\{#AppExe}"; Flags: nowait; Tasks: not startup; Check: RelaunchAfterUpdate

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden waituntilterminated; RunOnceId: "StopApp"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""{#TaskName}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveStartupTask"
; Capture sessions outlive a stopped process: end the app's own (never the shared "NT Kernel Logger").
Filename: "{sys}\logman.exe"; Parameters: "stop ReadyNetworkWatch-Kernel -ets"; Flags: runhidden waituntilterminated; RunOnceId: "StopKernelSession"
Filename: "{sys}\logman.exe"; Parameters: "stop ReadyNetworkWatch-DNS -ets"; Flags: runhidden waituntilterminated; RunOnceId: "StopDnsSession"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#CompanionRule}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveCompanionRule"

[Code]
const
  WebView2Key = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

var
  TypePage: TInputOptionWizardPage;

// Full app or companion: asked once, remembered for upgrades, or given as /TYPE=full|companion.
procedure InitializeWizard;
var
  Choice: String;
begin
  TypePage := CreateInputOptionPage(wpSelectDir, 'What should this PC run?',
    'Choose the full app, or the companion for a PC you want to watch from another one.',
    'Both record this PC''s network traffic. The companion has no dashboard of its own: you view its traffic from a PC with the full app, over your local network, after pairing the two with a one-time code.',
    True, False);
  TypePage.Add('Ready Network Watch (full app): dashboard, map, reports and widget, and it can view the PCs you pair with it');
  TypePage.Add('Ready Network Watch Companion: only records this PC''s traffic, for a PC with the full app to view');
  Choice := Lowercase(ExpandConstant('{param:TYPE|}'));
  if Choice = '' then Choice := GetPreviousData('SetupType', 'full');
  if Choice = 'companion' then TypePage.SelectedValueIndex := 1 else TypePage.SelectedValueIndex := 0;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  if TypePage.SelectedValueIndex = 1 then SetPreviousData(PreviousDataKey, 'SetupType', 'companion')
  else SetPreviousData(PreviousDataKey, 'SetupType', 'full');
end;

function IsCompanion: Boolean;
begin
  Result := TypePage.SelectedValueIndex = 1;
end;

function RelaunchAfterUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;

function ProductName(Param: String): String;
begin
  if IsCompanion then Result := '{#CompanionName}' else Result := '{#AppName}';
end;

// The app reads companion.mode next to itself to know it is the companion. Written before anything starts it.
procedure CurStepChanged(CurStep: TSetupStep);
var
  Marker: String;
begin
  if CurStep = ssInstall then
  begin
    ForceDirectories(ExpandConstant('{app}'));
    Marker := ExpandConstant('{app}\companion.mode');
    if IsCompanion then SaveStringToFile(Marker, 'companion', False)
    else if FileExists(Marker) then DeleteFile(Marker);
  end;
end;

function HasWebView2(Root: Integer): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(Root, WebView2Key, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0');
end;

// The dashboard and widget are drawn by the Microsoft Edge WebView2 Runtime (part of Windows 11).
function InitializeSetup: Boolean;
begin
  Result := True;
  if not (HasWebView2(HKLM32) or HasWebView2(HKLM64) or HasWebView2(HKCU)) then
    Result := SuppressibleMsgBox('{#AppName} needs the Microsoft Edge WebView2 Runtime, which doesn''t seem to be installed.' + #13#10#13#10 +
      'You can get it free from Microsoft (search for "WebView2 Runtime"). Install {#AppName} anyway?',
      mbConfirmation, MB_YESNO, IDYES) = IDYES;
end;

function LegacyDirIsNotApp: Boolean;
begin
  Result := CompareText(ExpandConstant('{app}'), ExpandConstant('{autopf}\{#LegacyName}')) <> 0;
end;

procedure RunHidden(const FileName, Params: String);
var
  Code: Integer;
begin
  Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

// Traffic Atlas (the old name) runs from another folder, so closing applications for the files being replaced
// doesn't reach it: stop it, its capture sessions and its sign-in task here.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  RunHidden(ExpandConstant('{sys}\taskkill.exe'), '/IM {#LegacyExe} /F');
  RunHidden(ExpandConstant('{sys}\logman.exe'), 'stop TrafficAtlas-Kernel -ets');
  RunHidden(ExpandConstant('{sys}\logman.exe'), 'stop TrafficAtlas-DNS -ets');
  RunHidden(ExpandConstant('{sys}\schtasks.exe'), '/Delete /F /TN "{#LegacyName}"');
  Result := '';
end;

function PowerShell(const Command: String; var ExitCode: Integer): Boolean;
begin
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + Command + '"', '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Count: Integer;
  Data, Legacy: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    // Blocks made in the app would keep blocking those apps/addresses with no app left to manage them.
    // Ask, since some may be deliberate (a quiet uninstall keeps them).
    if PowerShell('exit @(Get-NetFirewallRule -DisplayName ''{#RulePrefix}*'',''{#LegacyRulePrefix}*'' -ErrorAction SilentlyContinue).Count', Count) and (Count > 0) then
      if SuppressibleMsgBox(Format('You blocked %d app(s) or address(es) in Windows Firewall from {#AppName}.' + #13#10#13#10 +
          'Remove those blocks too? (Choose No to keep them; you can still manage them in Windows Defender Firewall.)', [Count]),
          mbConfirmation, MB_YESNO, IDNO) = IDYES then
        PowerShell('Get-NetFirewallRule -DisplayName ''{#RulePrefix}*'',''{#LegacyRulePrefix}*'' -ErrorAction SilentlyContinue | Remove-NetFirewallRule', Count);
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    Data := ExpandConstant('{localappdata}\ReadyNetworkWatch');
    Legacy := ExpandConstant('{localappdata}\TrafficAtlas');
    if DirExists(Data) or DirExists(Legacy) then
      if SuppressibleMsgBox('Also delete your recorded traffic history, settings and the downloaded location database?' + #13#10#13#10 + Data,
          mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      begin
        DelTree(Data, True, True, True);
        DelTree(Legacy, True, True, True);
      end;
  end;
end;
