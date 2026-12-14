; Installer for R36 Filtre (Inno Setup). Built by build.ps1 -> dist\R36 Filtre Kurulum.exe
; Packages the files build.ps1 stages in build\pkg. Per-user install, no administrator rights.
[Setup]
AppId={{6B1B4E0A-52C7-4E0B-9C5E-R36FILTRE0001}
AppName=R36 Filtre
AppVersion=1.0.1
DefaultDirName={localappdata}\Programs\R36 Filtre
PrivilegesRequired=lowest
DisableDirPage=yes
DisableProgramGroupPage=yes
; The app holds this mutex; setup and uninstall ask the user to close it first.
AppMutex=R36FiltreApp
OutputDir=dist
OutputBaseFilename=R36 Filtre Kurulum
Compression=lzma2
SolidCompression=yes
UninstallDisplayName=R36 Filtre
SetupIconFile=src\r36.ico
UninstallDisplayIcon={app}\outputs\R36 Filtre.exe

[Languages]
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"

[Tasks]
; Off unless the user ticks it: starting with Windows is their choice (the app's settings can turn it on later too).
Name: "autostart"; Description: "Windows açılınca otomatik başlat (arka planda)"; Flags: unchecked

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "R36 Filtre"; ValueData: """{app}\outputs\R36 Filtre.exe"" --tray"; Tasks: autostart; Flags: uninsdeletevalue

[InstallDelete]
; Left over from the earlier test builds, which ran the filter in Python and PowerShell.
Type: filesandordirs; Name: "{app}\work\r36_live"
Type: files; Name: "{app}\work\*.ps1"

[Files]
Source: "build\pkg\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{userdesktop}\R36 Filtre"; Filename: "{app}\outputs\R36 Filtre.exe"
Name: "{userprograms}\R36 Filtre"; Filename: "{app}\outputs\R36 Filtre.exe"

[Run]
Filename: "{app}\outputs\R36 Filtre.exe"; Description: "R36 Filtre'yi aç"; Flags: nowait postinstall

[UninstallDelete]
Type: filesandordirs; Name: "{app}\work"

[UninstallRun]
; The app's own settings screen can add this entry too.
Filename: "reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v ""R36 Filtre"" /f"; Flags: runhidden; RunOnceId: "autostart"
; Removes the VB-CABLE driver too if our install button installed it; the app decides that now, at
; uninstall time, and only then Windows asks for administrator rights.
Filename: "{app}\outputs\R36 Filtre.exe"; Parameters: "--uninstall"; Flags: waituntilterminated; RunOnceId: "cable"
