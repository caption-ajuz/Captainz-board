#ifndef AppVersion
  #define AppVersion "1.1.6"
#endif

#ifndef PublishDir
  #define PublishDir "CaptnzBoard\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish"
#endif

[Setup]
AppId={{8F6C2B51-9E3A-4D7C-A9F0-4C6B8D2A1E01}
AppName=Captnz Board
AppVersion={#AppVersion}
AppVerName=Captnz Board {#AppVersion}
AppPublisher=Captnz
DefaultDirName={localappdata}\Programs\Captnz Board
DefaultGroupName=Captnz Board
DisableProgramGroupPage=yes
DisableWelcomePage=yes
PrivilegesRequired=lowest
OutputDir=dist
OutputBaseFilename=Captnz.Board_{#AppVersion}_x64-setup
SetupIconFile=CaptnzBoard\Assets\icon.ico
UninstallDisplayIcon={app}\CaptnzBoard.exe
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PublishDir}\wwwroot\*"; DestDir: "{app}\wwwroot"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist

[Icons]
Name: "{group}\Captnz Board"; Filename: "{app}\CaptnzBoard.exe"
Name: "{group}\Uninstall Captnz Board"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Captnz Board"; Filename: "{app}\CaptnzBoard.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\CaptnzBoard.exe"; Description: "{cm:LaunchProgram,Captnz Board}"; Flags: nowait postinstall skipifsilent
