{ Included in the [Code] of ReadyNetworkWatch.iss.

  Download and install (Settings > Updates, or the companion's window; 1.7.0 and later) downloads and verifies the
  installer, then the window process (always the user's normal rights) runs it with
    /SILENT /SP- /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /LOG="..." /TYPE=full|companion /UPDATE=click /UPDATEPID=<its process ID>
  Ready Network Watch keeps running until Setup has its administrator rights: Setup then asks it to close (it sets the
  event Local\ReadyNetworkWatch.UpdateClose.<pid>, which the window process waits on; it closes the engine too) and
  gives it up to a minute before it changes anything. At the end Setup opens it again with --after-update, also when
  the update didn't go in, and the Updates card says once how it went.

  Versions before 1.7.0 run Setup with /SILENT /CLOSEAPPLICATIONS /RELAUNCH=1, which still works as before. }

const
  SYNCHRONIZE = $00100000;
  EVENT_MODIFY_STATE = $0002;

var
  AppAskedToClose: Boolean;

function OpenProcess(Access: DWORD; Inherit: BOOL; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function OpenEvent(Access: DWORD; Inherit: BOOL; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

{ Started by the app's Download and install. }
function UpdatingFromApp: Boolean;
begin
  Result := CompareText(Trim(ExpandConstant('{param:UPDATE|}')), 'click') = 0;
end;

{ Asks the app that started this update to close, and waits for it (up to a minute). Whatever is still running after
  that is closed the way it always was (CloseApplications=force). }
procedure CloseUpdatingApp;
var
  Pid: Integer;
  AppHandle, EventHandle: THandle;
begin
  if not UpdatingFromApp then exit;
  Pid := StrToIntDef(ExpandConstant('{param:UPDATEPID|0}'), 0);
  if Pid <= 0 then exit;
  AppAskedToClose := True;
  AppHandle := OpenProcess(SYNCHRONIZE, False, Pid);
  EventHandle := OpenEvent(EVENT_MODIFY_STATE, False, 'Local\ReadyNetworkWatch.UpdateClose.' + IntToStr(Pid));
  if EventHandle <> 0 then
  begin
    SetEvent(EventHandle);
    CloseHandle(EventHandle);
    Log('Asked the app (process ' + IntToStr(Pid) + ') to close for the update.');
  end
  else
    Log('The app (process ' + IntToStr(Pid) + ') was not waiting to be asked to close.');
  if AppHandle <> 0 then
  begin
    if WaitForSingleObject(AppHandle, 60000) = 0 then
      Log('The app has closed for the update.')
    else
      Log('The app did not close within a minute.');
    CloseHandle(AppHandle);
  end;
end;

{ Opens the app again after an update it started (installed or not): as the user who clicked Download and install,
  or as administrator like this Setup. }
procedure StartAppAfterUpdate(Exe: String; AsOriginalUser: Boolean);
var
  Code: Integer;
begin
  if not FileExists(Exe) then
  begin
    Log('Not opening the app again: ' + Exe + ' is not there.');
    exit;
  end;
  Log('Opening the app again: ' + Exe + ' --after-update');
  if AsOriginalUser then
    ExecAsOriginalUser(Exe, '--after-update', '', SW_SHOWNORMAL, ewNoWait, Code)
  else
    Exec(Exe, '--after-update', '', SW_SHOWNORMAL, ewNoWait, Code);
end;
