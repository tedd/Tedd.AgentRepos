; The setup program. scripts/Publish.ps1 builds it.
; It installs for one user and needs no administrator rights, so an update at the end of the app asks nothing.
; The app starts it with /WAITFOR=<process id> and /OPENAFTER=<0 or 1>. See src/AgentRepos.App/Platforms/Windows/Updates.cs.
#ifndef Version
  #error Version is missing
#endif
#ifndef Payload
  #error Payload is missing
#endif

[Setup]
AppId={{7E0E6A3C-4C0B-4E55-9C5B-6D1B7A3F2C11}
AppName=AgentRepos
AppVersion={#Version}
AppVerName=AgentRepos {#Version}
AppPublisher=Tedd Hansen
AppPublisherURL=https://tedd.no/Tedd.AgentRepos/
AppSupportURL=https://github.com/tedd/Tedd.AgentRepos
VersionInfoVersion={#Version}
PrivilegesRequired=lowest
; Not {localappdata}\AgentRepos: that is the data folder.
DefaultDirName={localappdata}\Programs\AgentRepos
DisableDirPage=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
WizardStyle=modern
SetupIconFile={#Payload}\appicon.ico
UninstallDisplayIcon={app}\AgentRepos.exe
LicenseFile=..\LICENSE
Compression=lzma2/max
SolidCompression=yes
OutputBaseFilename=AgentRepos-Setup-win-x64
; An app that still runs is closed. It saves its state first.
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: desktopicon; Description: "Create a &desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "installed.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\AgentRepos"; Filename: "{app}\AgentRepos.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\AgentRepos"; Filename: "{app}\AgentRepos.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; The app writes this value when the user selects "Start with Windows".
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "AgentRepos"; Flags: dontcreatekey uninsdeletevalue

[Run]
Filename: "{app}\AgentRepos.exe"; Description: "Open AgentRepos"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\AgentRepos.exe"; WorkingDir: "{app}"; Flags: nowait; Check: OpenAfter

[UninstallRun]
Filename: "{app}\AgentRepos.exe"; Parameters: "--exit"; RunOnceId: "Exit"

[Code]
function OpenProcess(Access: DWORD; Inherit: BOOL; Id: DWORD): THandle; external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD; external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL; external 'CloseHandle@kernel32.dll stdcall';

function OpenAfter: Boolean;
begin
  Result := ExpandConstant('{param:OPENAFTER|0}') = '1';
end;

{ The app starts this program and then ends. Its files are free only after that. }
function InitializeSetup: Boolean;
var
  Id: Integer;
  Process: THandle;
begin
  Id := StrToIntDef(ExpandConstant('{param:WAITFOR|0}'), 0);
  if Id > 0 then
  begin
    Process := OpenProcess($00100000 { SYNCHRONIZE }, False, Id);
    if Process <> 0 then
    begin
      Log('Waiting for process ' + IntToStr(Id));
      WaitForSingleObject(Process, 60000);
      CloseHandle(Process);
    end;
  end;
  Result := True;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Data: String;
begin
  Data := ExpandConstant('{localappdata}\AgentRepos');
  if (Step = usPostUninstall) and not UninstallSilent and DirExists(Data) then
    if MsgBox('Delete the settings and the search index of AgentRepos too? The index contains the text of your chats.' + #13#10#13#10 + Data, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(Data, True, True, True);
end;
