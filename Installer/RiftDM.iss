; RiftDM Windows GUI Installer (Inno Setup 6.6+ / 7.x)
; Dynamic Windows Light/Dark theme + Compact Modern Layout + Smart Extension Setup
; Compiles via: iscc /DMyAppVersion=1.0.0 Installer\RiftDM.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#define MyAppName "RiftDM"
#define MyAppSlogan "The next-generation Windows download manager."
#define MyAppPublisher "RiftDM Contributors"
#define MyAppExeName "RiftDM.exe"

[Setup]
AppId={{8F4E9C2A-3D7B-4A1E-9B6F-2C8E5D1A7F30}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=..\LICENSE
OutputDir=..\installer-out
OutputBaseFilename=RiftDM-Setup-{#MyAppVersion}-x64
SetupIconFile=..\Assets\riftdm.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/ultra64
SolidCompression=yes

; Dynamic Light/Dark Windows 11 Theme + Compact Window Size
WizardStyle=modern dynamic
WizardSizePercent=100,100
WizardResizable=no
DisableWelcomePage=no
DisableProgramGroupPage=yes
WizardImageFile=wizard-sidebar-light.png
WizardImageFileDynamicDark=wizard-sidebar-dark.png
WizardSmallImageFile=wizard-small.png
WizardSmallImageFileDynamicDark=wizard-small.png
WizardImageStretch=yes
WizardKeepAspectRatio=yes

PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex=Local\RiftDM_SingleInstance_Mutex_v1
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel1=Welcome to {#MyAppName}
WelcomeLabel2={#MyAppSlogan}%n%nThis wizard installs [name/ver] along with pre-bundled media helpers and browser integration.%n%nClick Next to continue.
FinishedHeadingLabel={#MyAppName} is ready
FinishedLabelNoIcons={#MyAppName} has been installed on your computer.%n%n{#MyAppSlogan}
FinishedLabel={#MyAppName} has been installed on your computer.%n%n{#MyAppSlogan}

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Launch {#MyAppName} when Windows starts (minimized to tray)"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
; Bundle EVERY file from publish\ including RiftDM.exe, all Avalonia native DLLs
; (libSkiaSharp.dll, libHarfBuzzSharp.dll, av_libglesv2.dll), LICENSE, THIRD-PARTY-LICENSES.txt,
; Extension\*, and Tools\* so the installed app matches the verified portable build 1:1.
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autoprograms}\{#MyAppName}\Set up Browser Extension"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--install-extension"; WorkingDir: "{app}"
Name: "{autoprograms}\{#MyAppName}\Browser Extension Folder"; Filename: "{app}\Extension"
Name: "{autoprograms}\{#MyAppName}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register-host"; WorkingDir: "{app}"; Flags: runhidden waituntilterminated; StatusMsg: "Registering browser native messaging integration..."
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; Parameters: "--install-extension"; WorkingDir: "{app}"; Description: "Set up Browser Extension (Chrome, Edge & Brave)"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--quit"; RunOnceId: "QuitRiftDM"; Flags: runhidden waituntilterminated
Filename: "{app}\{#MyAppExeName}"; Parameters: "--unregister-host"; RunOnceId: "UnregisterRiftDMHost"; Flags: runhidden waituntilterminated

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExistingExe: String;
  ResultCode: Integer;
begin
  Result := '';
  ExistingExe := ExpandConstant('{app}\{#MyAppExeName}');
  if FileExists(ExistingExe) then
  begin
    Exec(ExistingExe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
