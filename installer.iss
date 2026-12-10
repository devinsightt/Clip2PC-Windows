; Clip2PC: Fast Clipboard Sync — Inno Setup Script
; 1. Build app & signed sparse MSIX:
;    dotnet publish Clip2PC.csproj -c Release -o Clip2PC-Release
;    powershell -ExecutionPolicy Bypass -File .\scripts\build_sparse_msix.ps1
; 2. Compile installer:
;    "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" "installer.iss"

[Setup]
AppName=Clip2PC
AppVersion=1.0.0
AppPublisher=DevInsightt
DefaultDirName={autopf}\Clip2PC
DefaultGroupName=Clip2PC
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=Clip2PC-Release
OutputBaseFilename=Clip2PC_Setup
SetupIconFile=app_icon.ico
UninstallDisplayIcon={app}\Clip2PC.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
UsedUserAreasWarning=no

[Tasks]
Name: "directshare"; Description: "Enable Windows 11 Direct Share (installs local trust certificate & Share Target)"; GroupDescription: "System Integrations:"
Name: "firewall"; Description: "Allow Clip2PC through Windows Firewall (TCP 8888 / UDP 8889 on Local Subnet)"; GroupDescription: "System Integrations:"
Name: "autostart"; Description: "Start Clip2PC automatically with Windows (--minimized)"; GroupDescription: "System Integrations:"
Name: "contextmenu"; Description: "Add 'Send to Phone' and 'Send to PC' to right-click context menu"; GroupDescription: "System Integrations:"

[Files]
Source: "Clip2PC-Release\Clip2PC.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "Clip2PC-Release\Clip2PC.msix"; DestDir: "{app}"; Flags: ignoreversion
Source: "certs\Clip2PC.cer"; DestDir: "{app}"; Flags: ignoreversion
Source: "Assets\*"; DestDir: "{app}\Assets"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Clip2PC"; Filename: "{app}\Clip2PC.exe"
Name: "{group}\Uninstall Clip2PC"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Clip2PC"; Filename: "{app}\Clip2PC.exe"
Name: "{usersendto}\Send to Phone (Clip2PC)"; Filename: "{app}\Clip2PC.exe"; Tasks: contextmenu
Name: "{usersendto}\Send to PC (Clip2PC Windows)"; Filename: "{app}\Clip2PC.exe"; Parameters: "--send-pc"; Tasks: contextmenu

[Registry]
; Auto-Start on Windows Sign-in (user opted-in via 'autostart' task)
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Clip2PC"; ValueData: """{app}\Clip2PC.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

; Explorer right-click Context Menus (user opted-in via 'contextmenu' task)
Root: HKCU; Subkey: "Software\Classes\*\shell\Clip2PC"; ValueType: string; ValueName: ""; ValueData: "Send to Phone (Clip2PC)"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\Clip2PC"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Clip2PC.exe"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\Clip2PC\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Clip2PC.exe"" ""%1"""; Tasks: contextmenu

Root: HKCU; Subkey: "Software\Classes\*\shell\Clip2PC_PC"; ValueType: string; ValueName: ""; ValueData: "Send to PC (Clip2PC Windows)"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\Clip2PC_PC"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Clip2PC.exe"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\Clip2PC_PC\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Clip2PC.exe"" --send-pc ""%1"""; Tasks: contextmenu

[Run]
; 1) Trust self-signed signing certificate silently as Admin (no Developer Mode required)
Filename: "certutil.exe"; Parameters: "-addstore -f TrustedPeople ""{app}\Clip2PC.cer"""; Flags: runhidden; Tasks: directshare
Filename: "certutil.exe"; Parameters: "-addstore -f Root ""{app}\Clip2PC.cer"""; Flags: runhidden; Tasks: directshare

; 2) Register signed Sparse MSIX package in the interactive user's context
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command ""Add-AppxPackage -Path '{app}\Clip2PC.msix' -ExternalLocation '{app}'"""; Flags: runhidden runasoriginaluser; Tasks: directshare

; 3) Allow Clip2PC through Windows Firewall across local subnets (Wi-Fi & Mobile Hotspot Public profile)
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Clip2PC (TCP 8888)"""; Flags: runhidden; Tasks: firewall
Filename: "netsh.exe"; Parameters: "advfirewall firewall add rule name=""Clip2PC (TCP 8888)"" dir=in action=allow program=""{app}\Clip2PC.exe"" protocol=TCP localport=8888 remoteip=localsubnet profile=any"; Flags: runhidden; Tasks: firewall
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Clip2PC Discovery (UDP 8889)"""; Flags: runhidden; Tasks: firewall
Filename: "netsh.exe"; Parameters: "advfirewall firewall add rule name=""Clip2PC Discovery (UDP 8889)"" dir=in action=allow program=""{app}\Clip2PC.exe"" protocol=UDP localport=8889 remoteip=localsubnet profile=any"; Flags: runhidden; Tasks: firewall

; 4) Launch Clip2PC in the normal user session
Filename: "{app}\Clip2PC.exe"; Description: "Launch Clip2PC"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command ""Get-AppxPackage -AllUsers -Name Clip2PC | Remove-AppxPackage -AllUsers"""; Flags: runhidden; RunOnceId: "RemoveClip2PCAppx"
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Clip2PC (TCP 8888)"""; Flags: runhidden; RunOnceId: "RemoveClip2PCFirewallTCP"
Filename: "netsh.exe"; Parameters: "advfirewall firewall delete rule name=""Clip2PC Discovery (UDP 8889)"""; Flags: runhidden; RunOnceId: "RemoveClip2PCFirewallUDP"
