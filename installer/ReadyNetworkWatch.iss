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
; Updates: Download and install (Settings > Updates, or the companion's window; 1.7.0 and later) downloads a new
; installer from GitHub Releases, checks it, and runs it with
;   /SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /LOG="..." /TYPE=<same as now> /UPDATE=click /UPDATEPID=<pid>
; (see UpdateFromApp.iss): once Setup has administrator rights it asks Ready Network Watch to close, and at the end it
; opens it again, whether or not the update went in. Versions before 1.7.0 run it with /SILENT /CLOSEAPPLICATIONS
; /RELAUNCH=1 /TYPE=..., which still works as before.
; Test builds (/DTestDir=<folder>) install into <folder>\app for the current user only, with nothing else changed on
; the PC (no sign-in task, firewall rule, shortcut, Run entry or uninstall entry), for testing updates with a test copy
; (one with its own data folder: --data-dir or READYNETWORKWATCH_DATA). /DTestFail stops before installing, like a
; real Setup that can't go on; /DTestQuit ends before asking the app to close, like a declined administrator prompt.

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
#ifdef TestDir
AppId={{3D6B1F0A-58C2-4E7D-9A14-0B7E2C95D861}
#else
; Never change AppId: it is how upgrades (including from Traffic Atlas) and the uninstaller find an existing installation.
AppId={{E7011657-E218-4AC3-99AB-3A69E16FE982}
#endif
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
#ifdef TestDir
DefaultDirName={#TestDir}\app
Uninstallable=no
#else
DefaultDirName={autopf}\{#AppName}
#endif
; Don't reuse "...\Traffic Atlas" from an older install: the app moves to a folder with its new name.
UsePreviousAppDir=no
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\src\ReadyNetworkWatch\Assets\app.ico
WizardStyle=modern
#ifdef TestDir
Compression=lzma2/fast
OutputDir={#TestDir}\setup
PrivilegesRequired=lowest
#else
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=Output
PrivilegesRequired=admin
#endif
OutputBaseFilename=ReadyNetworkWatch-Setup-{#AppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Close a running copy so its files can be replaced during an upgrade (an older Traffic Atlas is stopped in PrepareToInstall).
CloseApplications=force
RestartApplications=no
; The sign-in task and startup entry are per user, made for the account that runs the installer.
UsedUserAreasWarning=no

#ifndef TestDir
[Tasks]
Name: "startup"; Description: "Start {#AppName} when I sign in, with full capture (no permission prompt; also lets the Start menu shortcut open it with full capture)"; GroupDescription: "Startup:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
#endif

[InstallDelete]
; The dashboard is plain files: clear the old copy on upgrade so renamed or removed files don't linger.
Type: filesandordirs; Name: "{app}\wwwroot"
#ifndef TestDir
; Traffic Atlas, the same app under its old name: its program folder and shortcuts.
Type: filesandordirs; Name: "{autopf}\{#LegacyName}"; Check: LegacyDirIsNotApp
Type: files; Name: "{autoprograms}\{#LegacyName}.lnk"
Type: files; Name: "{autodesktop}\{#LegacyName}.lnk"
; Switching between the full app and the companion: [Icons] makes the right shortcut again.
Type: files; Name: "{autoprograms}\{#AppName}.lnk"
Type: files; Name: "{autodesktop}\{#AppName}.lnk"
Type: files; Name: "{autoprograms}\{#CompanionName}.lnk"
Type: files; Name: "{autodesktop}\{#CompanionName}.lnk"
#endif

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

#ifndef TestDir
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

#endif

[Run]
#ifndef TestDir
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
; Started by the updater of a version before 1.7.0 (/SILENT /RELAUNCH=1): start it again the same way, without asking.
; (Download and install in 1.7.0 and later passes /UPDATE=click instead: Setup opens the app again at its end.)
Filename: "{app}\{#AppExe}"; Flags: nowait runasoriginaluser; Tasks: startup; Check: RelaunchAfterUpdate
Filename: "{app}\{#AppExe}"; Flags: nowait; Tasks: not startup; Check: RelaunchAfterUpdate
#else
Filename: "{app}\{#AppExe}"; Flags: nowait runasoriginaluser; Check: RelaunchAfterUpdate
#endif

#ifndef TestDir
[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden waituntilterminated; RunOnceId: "StopApp"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""{#TaskName}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveStartupTask"
; Capture sessions outlive a stopped process: end the app's own (never the shared "NT Kernel Logger").
Filename: "{sys}\logman.exe"; Parameters: "stop ReadyNetworkWatch-Kernel -ets"; Flags: runhidden waituntilterminated; RunOnceId: "StopKernelSession"
Filename: "{sys}\logman.exe"; Parameters: "stop ReadyNetworkWatch-DNS -ets"; Flags: runhidden waituntilterminated; RunOnceId: "StopDnsSession"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#CompanionRule}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveCompanionRule"
#endif

[Code]
#include "UpdateFromApp.iss"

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
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1') and not UpdatingFromApp;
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
#ifdef TestQuit
  Log('This test installer ends here, before asking the app to close (/DTestQuit).');
  Result := False;
  exit;
#endif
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

// Download and install: Ready Network Watch closes first (see UpdateFromApp.iss).
// Traffic Atlas (the old name) runs from another folder, so closing applications for the files being replaced
// doesn't reach it: stop it, its capture sessions and its sign-in task here.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  CloseUpdatingApp;
#ifdef TestFail
  Result := 'This test installer stops here (/DTestFail).';
  exit;
#endif
#ifndef TestDir
  RunHidden(ExpandConstant('{sys}\taskkill.exe'), '/IM {#LegacyExe} /F');
  RunHidden(ExpandConstant('{sys}\logman.exe'), 'stop TrafficAtlas-Kernel -ets');
  RunHidden(ExpandConstant('{sys}\logman.exe'), 'stop TrafficAtlas-DNS -ets');
  RunHidden(ExpandConstant('{sys}\schtasks.exe'), '/Delete /F /TN "{#LegacyName}"');
#endif
  Result := '';
end;

// After Download and install (installed or not), open Ready Network Watch again. With the "full capture at sign-in"
// task, as the user who clicked: the app hands over to the task, as at sign-in. Without it, from here, as
// administrator like this Setup, as the installer's own "start it now" does.
procedure DeinitializeSetup;
var
  Code: Integer;
begin
  if not AppAskedToClose then exit;
#ifdef TestDir
  StartAppAfterUpdate(ExpandConstant('{app}\{#AppExe}'), True);
#else
  StartAppAfterUpdate(ExpandConstant('{app}\{#AppExe}'),
    Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN "{#TaskName}"', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0));
#endif
end;

function PowerShell(const Command: String; var ExitCode: Integer): Boolean;
begin
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + Command + '"', '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
end;

#ifndef TestDir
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
#endif
