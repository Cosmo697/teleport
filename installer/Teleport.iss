; Teleport Windows Installer (Inno Setup 6)
; Per-user install with no UAC elevation required.
; Compile with: ISCC.exe /DMyAppVersion=0.1.0 installer\Teleport.iss

#ifndef MyAppVersion
  #define MyAppVersion "0.4.0"
#endif

#define MyAppName "Teleport"
#define MyAppPublisher "Teleport Project"
#define MyAppExeName "Teleport.App.exe"
#define PublishDir "..\dist\win-x64\Teleport"

[Setup]
AppId={{8E9F4A52-7D31-4B8F-9C2E-6F1B5A0D3C77}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=Teleport-{#MyAppVersion}-win-x64-setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
SetupIconFile=..\desktop\Teleport.App\Assets\teleport.ico
UninstallDisplayIcon={app}\{#MyAppExeName}

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional icons:"; Flags: unchecked
Name: "autostart"; Description: "Launch {#MyAppName} in the system tray when Windows starts"; GroupDescription: "Startup:"
Name: "contextmenu"; Description: "Add ""Send with {#MyAppName}"" to Windows Explorer right-click menu"; GroupDescription: "Integration:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Register teleport:// URI handler (HKCU, no elevation needed)
Root: HKCU; Subkey: "Software\Classes\teleport"; ValueType: string; ValueName: ""; ValueData: "URL:Teleport Pair Protocol"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\teleport"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\teleport\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKCU; Subkey: "Software\Classes\teleport\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""

; Optional startup-in-tray registration
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Teleport"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Tasks: autostart; Flags: uninsdeletevalue

; Optional Windows Explorer "Send with Teleport" shell menu (HKCU, no elevation needed)
Root: HKCU; Subkey: "Software\Classes\*\shell\TeleportSend"; ValueType: string; ValueName: ""; ValueData: "Send with Teleport"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\TeleportSend"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Send with Teleport"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\TeleportSend"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\TeleportSend\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --send ""%1"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\Directory\shell\TeleportSend"; ValueType: string; ValueName: ""; ValueData: "Send with Teleport"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\TeleportSend"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Send with Teleport"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\TeleportSend"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\TeleportSend\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --send ""%1"""; Tasks: contextmenu

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
