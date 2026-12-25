; Inno Setup script for Aurora Receiver (per-user install, no admin rights needed).
; Build:  ISCC.exe /DAppVersion=1.1.0 installer\AuroraReceiver.iss
; Expects the self-contained app in dist\app (see build.ps1).

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

[Setup]
AppId={{7C6E2B0B-4F3E-4C8F-9B57-3A0F5D2E9A11}
AppName=Aurora Receiver
AppVersion={#AppVersion}
AppVerName=Aurora Receiver {#AppVersion}
AppPublisher=aeVLIX (made by AI - Anthropic's Claude)
AppPublisherURL=https://github.com/aeVLIX/AuroraReceiver
AppSupportURL=https://github.com/aeVLIX/AuroraReceiver/issues
AppComments=Made by AI (Anthropic's Claude). Use at your own risk.
DefaultDirName={localappdata}\Programs\Aurora Receiver
DefaultGroupName=Aurora Receiver
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
LicenseFile=..\LICENSE
InfoBeforeFile=AI-NOTICE.txt
SetupIconFile=..\src\AuroraReceiver\Assets\app.ico
UninstallDisplayIcon={app}\AuroraReceiver.exe
UninstallDisplayName=Aurora Receiver
OutputDir=..\dist
OutputBaseFilename=AuroraReceiver-{#AppVersion}-Setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
AppMutex=AuroraReceiver.Instance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
InfoBeforeLabel=Aurora Receiver was made by AI. Please read this before continuing.

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "autostart"; Description: "&Start with Windows (quietly, in the tray)"; GroupDescription: "Background:"

[Files]
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "AI-NOTICE.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Aurora Receiver"; Filename: "{app}\AuroraReceiver.exe"; Comment: "Use this PC as a Bluetooth speaker (made by AI)"
Name: "{autodesktop}\Aurora Receiver"; Filename: "{app}\AuroraReceiver.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AuroraReceiver"; ValueData: """{app}\AuroraReceiver.exe"" --tray"; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\AuroraReceiver.exe"; Description: "Open Aurora Receiver now"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  // The app can also add itself to startup from its Settings: always remove that entry.
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AuroraReceiver');
end;
