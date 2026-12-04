; Built by build.ps1, which passes /DAppVersion and /DPublishDir.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

[Setup]
AppId={{7E3B1F52-6C1A-4D0B-9A51-FA2D3C0E8B11}
AppName=FanDeck
AppVersion={#AppVersion}
AppPublisher=FanDeck
DefaultDirName={autopf}\FanDeck
DefaultGroupName=FanDeck
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=FanDeck-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\assets\logo.ico
UninstallDisplayIcon={app}\FanDeck.exe
CloseApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked
Name: "trayicon"; Description: "Show the FanDeck tray icon when I sign in"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{group}\FanDeck"; Filename: "{app}\FanDeck.exe"
Name: "{autodesktop}\FanDeck"; Filename: "{app}\FanDeck.exe"; Tasks: desktopicon

[Registry]
; Tray UI runs unelevated, so a plain Run key starts it with no UAC prompt.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "FanDeck"; ValueData: """{app}\FanDeck.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: trayicon

[Run]
Filename: "{app}\FanDeck.exe"; Description: "Open FanDeck"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "sc.exe"; Parameters: "stop FanDeck"; Flags: runhidden waituntilterminated; RunOnceId: "StopSvc"
Filename: "taskkill.exe"; Parameters: "/IM FanDeck.exe /F"; Flags: runhidden; RunOnceId: "KillApp"
Filename: "sc.exe"; Parameters: "delete FanDeck"; Flags: runhidden; RunOnceId: "DelSvc"
Filename: "schtasks.exe"; Parameters: "/Delete /TN FanDeck /F"; Flags: runhidden; RunOnceId: "DelTask"

[Code]
function Run(const Exe, Params: String): Integer;
var Code: Integer;
begin
  if not Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then Code := -1;
  Result := Code;
end;

{ sc.exe wants embedded quotes in binPath escaped as \" }
function Esc(S: String): String;
begin
  StringChangeEx(S, '"', '\"', True);
  Result := S;
end;

function ServiceExists: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\FanDeck');
end;

function PawnIOInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\PawnIO');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var i: Integer;
begin
  { Stopping the service hands the fans back to the BIOS before files are replaced. }
  if ServiceExists then
  begin
    Run('sc.exe', 'stop FanDeck');
    for i := 1 to 20 do
    begin
      if Run('powershell.exe', '-NoProfile -Command "if ((Get-Service FanDeck).Status -eq ''Stopped'') { exit 0 } else { exit 1 }"') = 0 then Break;
      Sleep(500);
    end;
  end;
  Run('taskkill.exe', '/IM FanDeck.exe /F');
  { v0.1 started an elevated copy through Task Scheduler; the service replaces it. }
  Run('schtasks.exe', '/Delete /TN FanDeck /F');
  Sleep(500);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var Bin: String; Code: Integer;
begin
  if CurStep <> ssPostInstall then Exit;

  if not PawnIOInstalled and not WizardSilent then
    if MsgBox('FanDeck needs the PawnIO driver to reach the motherboard fan chip, and it is not installed.' + #13#10#13#10 +
              'Install it now with winget?', mbConfirmation, MB_YESNO) = IDYES then
      Exec('winget.exe', 'install --id namazso.PawnIO -e --accept-package-agreements --accept-source-agreements',
           '', SW_SHOW, ewWaitUntilTerminated, Code);

  Bin := '"' + ExpandConstant('{app}\FanDeck.exe') + '" --service';
  if ServiceExists then
    Run('sc.exe', 'config FanDeck binPath= "' + Esc(Bin) + '" start= auto')
  else
    Run('sc.exe', 'create FanDeck binPath= "' + Esc(Bin) + '" start= auto DisplayName= "FanDeck Fan Control"');
  Run('sc.exe', 'description FanDeck "Controls case, CPU and GPU fans from boot, before sign-in. Fans return to the BIOS curve when stopped."');
  Run('sc.exe', 'failure FanDeck reset= 86400 actions= restart/5000/restart/5000/restart/30000');
  Run('sc.exe', 'start FanDeck');
end;
