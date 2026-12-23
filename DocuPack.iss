[Setup]
AppName=DocuPack
AppVersion=1.0
DefaultDirName={localappdata}\Programs\DocuPack
DefaultGroupName=DocuPack
OutputDir=.\dist-installer
OutputBaseFilename=DocuPack-Setup-1.0
Compression=lzma2/fast
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible

[Files]
Source: "E:\Code\DocuPack\publish\DocuPack\*"; DestDir: "{app}"; Excludes: "app.key,.temp\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "E:\Code\DocuPack\publish\DocuPack\Libraries\*"; DestDir: "{app}\Libraries"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "E:\Code\DocuPack\publish\DocuPack\Models\*"; DestDir: "{app}\Models"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
; Records where DocuPack was installed so Install-DocuPackKey.ps1 finds it automatically
Root: HKCU; Subkey: "Software\DocuPack"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletekey

[Icons]
Name: "{group}\DocuPack"; Filename: "{app}\DocuPack.Web.exe"
Name: "{group}\Uninstall DocuPack"; Filename: "{uninstallexe}"

[Run]
; Remove any existing rule first to avoid duplicates on reinstall
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""DocuPack Web (Port 5150)"""; Flags: runhidden waituntilterminated
; Add inbound TCP rule for port 5150 on Private networks only
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""DocuPack Web (Port 5150)"" dir=in action=allow protocol=TCP localport=5150 profile=private"; Flags: runhidden waituntilterminated; StatusMsg: "Configuring Windows Firewall for local network access..."
Filename: "{app}\DocuPack.Web.exe"; Description: "Launch DocuPack"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""DocuPack Web (Port 5150)"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveDocuPackFirewallRule"