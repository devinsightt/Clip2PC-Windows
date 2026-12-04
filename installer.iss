; Clip2PC: Fast Clipboard Sync — Inno Setup Script
; Compile with: "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" "D:\Clip2PC-Windows\installer.iss"

[Setup]
AppName=Clip2PC
AppVersion=1.0.0
AppPublisher=DevInsightt
DefaultDirName={autopf}\Clip2PC
DefaultGroupName=Clip2PC
PrivilegesRequired=admin
OutputDir=D:\Clip2PC-Windows\Clip2PC-Release
OutputBaseFilename=Clip2PC_Setup_v1.0.0
SetupIconFile=app_icon.ico
UninstallDisplayIcon={app}\Clip2PC.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Files]
Source: "D:\Clip2PC-Windows\Clip2PC-Release\Clip2PC.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\Clip2PC-Windows\Clip2PC-Release\AppxManifest.xml"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\Clip2PC-Windows\Assets\*"; DestDir: "{app}\Assets"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Clip2PC"; Filename: "{app}\Clip2PC.exe"
Name: "{group}\Uninstall Clip2PC"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Clip2PC"; Filename: "{app}\Clip2PC.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Clip2PC"; ValueData: """{app}\Clip2PC.exe"" --minimized"; Flags: uninsdeletevalue

[Run]
Filename: "powershell.exe"; Parameters: "-ExecutionPolicy Bypass -WindowStyle Hidden -Command ""Add-AppxPackage -Register '{app}\AppxManifest.xml' -ExternalLocation '{app}'"""; Flags: runhidden
Filename: "{app}\Clip2PC.exe"; Description: "Launch Clip2PC"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "powershell.exe"; Parameters: "-ExecutionPolicy Bypass -WindowStyle Hidden -Command ""Get-AppxPackage *Clip2PC* | Remove-AppxPackage"""; Flags: runhidden; RunOnceId: "RemoveClip2PCAppx"
