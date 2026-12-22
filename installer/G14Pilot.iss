; Inno Setup script for G14 Pilot. Build with build.ps1 (or open this in the Inno Setup compiler after running dotnet publish).
#define AppName "G14 Pilot"
; build.ps1 passes the version in from G14Pilot.csproj, so it only lives in one place.
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#define AppExe "G14Pilot.exe"

[Setup]
AppId={{26D78BFE-0F1E-4D0D-A66A-EAA25155686C}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Lewis
DefaultDirName={autopf}\G14 Pilot
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Admin install: needed once, to register the scheduled task that runs the logger with the privileges the Ryzen power route needs.
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=G14Pilot-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayName={#AppName}

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut to the dashboard"; GroupDescription: "Options:"; Flags: unchecked

[Files]
Source: "..\publish\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "register-task.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\NOTICE.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\tools\*"; DestDir: "{app}\tools"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\G14 Pilot Dashboard"; Filename: "{app}\{#AppExe}"; Parameters: "--open"
Name: "{autodesktop}\G14 Pilot Dashboard"; Filename: "{app}\{#AppExe}"; Parameters: "--open"; Tasks: desktopicon

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\register-task.ps1"" -ExePath ""{app}\{#AppExe}"""; Flags: runhidden waituntilterminated; StatusMsg: "Setting up the background logger..."
Filename: "schtasks.exe"; Parameters: "/Run /TN ""G14 Pilot"""; Flags: runhidden waituntilterminated
Filename: "{app}\{#AppExe}"; Parameters: "--open"; Description: "Open the dashboard"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallDelete]
Type: filesandordirs; Name: "{app}\update"

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--quit"; Flags: runhidden skipifdoesntexist; RunOnceId: "StopG14Pilot"
Filename: "powershell.exe"; Parameters: "-NoProfile -Command ""Unregister-ScheduledTask -TaskName 'G14 Pilot' -Confirm:$false -ErrorAction SilentlyContinue"""; Flags: runhidden; RunOnceId: "RemoveG14PilotTask"

[Code]
// Stop a running copy (this restores any changed CPU settings) before files are replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  Exe: String;
begin
  Exe := ExpandConstant('{app}\{#AppExe}');
  if FileExists(Exe) then
  begin
    Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(1500);   // --quit already waits for the old copy to finish
  end;
  Result := '';
end;
