[Setup]
AppId={{7BA08F54-2ACE-4FF3-9159-563D37EC437A}
AppName=Lumen Serial Terminal
AppVersion={#LumenVersion}
AppPublisher=Lumen contributors
AppPublisherURL=https://github.com/katzzy/Lumen
DefaultDirName={localappdata}\Programs\Lumen
DefaultGroupName=Lumen
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19045
UninstallDisplayIcon={app}\Lumen.exe
SetupIconFile=..\src\Lumen\Assets\Lumen.ico
LicenseFile={#PayloadDir}\LICENSE
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#LumenVersion}.0
VersionInfoProductVersion={#LumenVersion}.0
VersionInfoProductName=Lumen Serial Terminal

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "portable.flag"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Icons]
Name: "{group}\Lumen"; Filename: "{app}\Lumen.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Lumen"; Filename: "{app}\Lumen.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\Lumen.exe"; Description: "{cm:LaunchProgram,Lumen}"; Flags: nowait postinstall skipifsilent
