; Tarkov Vision Windows Installer (Inno Setup 6)
#define MyAppName "Tarkov Vision"
#define MyAppVersion "1.0.4"
#define MyAppPublisher "ColdVision"
#define MyAppURL "https://github.com/ColdVision/Tarkov-Vision"
#define MyAppExeName "TarkovVision.exe"
#ifndef PublishDir
#define PublishDir "..\dist\publish"
#endif

[Setup]
AppId={{8F54B8D2-4A9E-4E91-9B12-7E91A504C9B1}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=TarkovVision-Setup-{#MyAppVersion}
SetupIconFile=..\Assets\TarkovVision.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ShowLanguageDialog=auto
UsePreviousLanguage=no
LanguageDetectionMethod=uilanguage
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
english.DesktopIcon=Create a &desktop shortcut
russian.DesktopIcon=Создать &ярлык на рабочем столе
english.AutoStart=Start Tarkov Vision &automatically with Windows (minimized to tray)
russian.AutoStart=Добавить Tarkov Vision в &автозапуск с Windows (свёрнутым в трей)
english.LaunchAfter=Launch Tarkov Vision
russian.LaunchAfter=Запустить Tarkov Vision

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "{cm:AutoStart}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TarkovVision"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchAfter}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--hdr-cleanup"; Flags: runhidden; RunOnceId: "CleanupHdrBank"
