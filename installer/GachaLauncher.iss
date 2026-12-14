#define AppVersion "1.0.0"
#define AppName "Gacha Launcher"

[Setup]
AppId={{4DF38761-FF76-4DD2-9886-48C790879BDC}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Gacha Gaming
VersionInfoCompany=Gacha Gaming
VersionInfoDescription=Gacha Launcher Setup
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\Gacha Launcher
DefaultGroupName=Gacha Launcher
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=Gacha-Launcher-1.0.0-Setup
SetupIconFile=..\assets\rocket-app.ico
UninstallDisplayIcon={app}\GachaLauncher.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
UninstallDisplayName=Gacha Launcher
AllowNoIcons=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts"; Flags: unchecked

[Files]
Source: "..\dist\Gacha Launcher {#AppVersion}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Gacha Launcher"; Filename: "{app}\GachaLauncher.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Gacha Launcher"; Filename: "{app}\GachaLauncher.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\GachaLauncher.exe"; Description: "Open Gacha Launcher"; Flags: nowait postinstall skipifsilent runasoriginaluser unchecked

[Code]
function HostRunning: Boolean;
begin
  Result := CheckForMutexes('Local\GachaLauncher.Host.v1');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if HostRunning then
    Result := 'Close Gacha Launcher normally before installing. This lets it release its integrated launcher windows safely.';
end;

function InitializeUninstall: Boolean;
begin
  Result := not HostRunning;
  if not Result then
    MsgBox('Close Gacha Launcher normally before uninstalling, then run uninstall again. Your saved launcher profiles will be kept.', mbInformation, MB_OK);
end;
