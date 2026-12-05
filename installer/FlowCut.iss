; Inno Setup script: wraps the published app folder into one FlowCut-Setup-<arch>.exe.
; Per-user install (no admin prompt) with Start menu and Desktop shortcuts.
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\FlowCut-" + Arch
#endif
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

[Setup]
AppId={{6F3C2A1E-9B7D-4E5F-A1C2-F10C07C0DE01}
AppName=FlowCut
AppVersion={#AppVersion}
AppPublisher=FlowCut
DefaultDirName={localappdata}\Programs\FlowCut
DefaultGroupName=FlowCut
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=FlowCut-Setup-{#Arch}
SetupIconFile=..\src\FlowCut.App\Assets\FlowCut.ico
UninstallDisplayIcon={app}\FlowCut.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
#if Arch == "ARM64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif

[Tasks]
Name: "desktopicon"; Description: "Create a Desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\FlowCut"; Filename: "{app}\FlowCut.exe"
Name: "{group}\Uninstall FlowCut"; Filename: "{uninstallexe}"
Name: "{userdesktop}\FlowCut"; Filename: "{app}\FlowCut.exe"; Tasks: desktopicon

[Registry]
; Double-clicking a .flow project opens it in FlowCut.
Root: HKCU; Subkey: "Software\Classes\.flow"; ValueType: string; ValueName: ""; ValueData: "FlowCut.Project"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\FlowCut.Project"; ValueType: string; ValueName: ""; ValueData: "FlowCut project"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\FlowCut.Project\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\FlowCut.exe,0"
Root: HKCU; Subkey: "Software\Classes\FlowCut.Project\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\FlowCut.exe"" ""%1"""

[Run]
; Register the bundled fonts for this user before FlowCut first opens.
Filename: "{app}\FlowCut.exe"; Parameters: "--install-fonts"; StatusMsg: "Installing fonts..."; Flags: runhidden waituntilterminated
Filename: "{app}\FlowCut.exe"; Description: "Open FlowCut"; Flags: nowait postinstall skipifsilent
