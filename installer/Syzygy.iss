; Build: ISCC.exe /DMyAppVersion=1.0.0 /DPublishDir=<dir with Syzygy.Client.exe> installer\Syzygy.iss
#ifndef MyAppVersion
  #define MyAppVersion "0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

[Setup]
AppId={{6F1B7C4E-3D52-4A8B-9E0A-5C7D2B91F3A4}
AppName=Syzygy
AppVersion={#MyAppVersion}
AppPublisher=Syzygy
DefaultDirName={localappdata}\Programs\Syzygy
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\Syzygy.Client\syzygy.ico
UninstallDisplayIcon={app}\Syzygy.Client.exe
OutputDir=Output
OutputBaseFilename=SyzygySetup
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked

[Files]
Source: "{#PublishDir}\Syzygy.Client.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Syzygy"; Filename: "{app}\Syzygy.Client.exe"
Name: "{autodesktop}\Syzygy"; Filename: "{app}\Syzygy.Client.exe"; Tasks: desktopicon

[Registry]
; The app writes this value itself (start at login); remove it on uninstall.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "Syzygy"; Flags: dontcreatekey uninsdeletevalue

[Run]
Filename: "{app}\Syzygy.Client.exe"; Description: "Launch Syzygy"; Flags: postinstall nowait skipifsilent

[UninstallRun]
; --quit blocks until the running app has exited.
Filename: "{app}\Syzygy.Client.exe"; Parameters: "--quit"; Flags: runhidden waituntilterminated; RunOnceId: "Quit"
Filename: "{app}\Syzygy.Client.exe"; Parameters: "--unregister --silent"; Flags: runhidden waituntilterminated; RunOnceId: "Unregister"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Exe: String;
  Code: Integer;
begin
  Result := '';
  Exe := ExpandConstant('{app}\Syzygy.Client.exe');
  if FileExists(Exe) then
  begin
    Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code); // returns once the app has exited
  end;
end;
