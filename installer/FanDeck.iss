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
UninstallDisplayIcon={app}\FanDeck.exe
CloseApplications=force

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked
Name: "autostart"; Description: "Start FanDeck when I sign in (minimized to tray)"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{group}\FanDeck"; Filename: "{app}\FanDeck.exe"
Name: "{autodesktop}\FanDeck"; Filename: "{app}\FanDeck.exe"; Tasks: desktopicon

[Run]
; Elevated logon task: a Run-key entry would hit a UAC prompt on every sign-in.
Filename: "schtasks.exe"; Parameters: "/Create /TN FanDeck /TR ""\""{app}\FanDeck.exe\"" --minimized"" /SC ONLOGON /RL HIGHEST /F"; Flags: runhidden; Tasks: autostart
Filename: "{app}\FanDeck.exe"; Description: "Launch FanDeck"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM FanDeck.exe /F"; Flags: runhidden; RunOnceId: "KillApp"
Filename: "schtasks.exe"; Parameters: "/Delete /TN FanDeck /F"; Flags: runhidden; RunOnceId: "DelTask"

[Code]
function PawnIOInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\PawnIO');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  { Closing FanDeck hands the fans back to the BIOS before files are replaced. }
  Exec('taskkill.exe', '/IM FanDeck.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(800);
  Exec('taskkill.exe', '/IM FanDeck.exe /F', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and not PawnIOInstalled and not WizardSilent then
  begin
    if MsgBox('FanDeck needs the PawnIO driver to reach the motherboard fan chip, and it is not installed.' + #13#10#13#10 +
              'Install it now with winget?', mbConfirmation, MB_YESNO) = IDYES then
      Exec('winget.exe', 'install --id namazso.PawnIO -e --accept-package-agreements --accept-source-agreements',
           '', SW_SHOW, ewWaitUntilTerminated, Code);
  end;
end;
