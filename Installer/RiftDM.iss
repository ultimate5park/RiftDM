; RiftDM Windows GUI Installer (Inno Setup 6.6+ / 7.x)
; Dynamic Windows Light/Dark theme + Compact Modern Layout + Auto-Close + Clean Uninstall Options
; Compiles via: iscc /DMyAppVersion=1.0.140.0 Installer\RiftDM.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.0.140.0"
#endif
#ifndef MyAppChannel
  #define MyAppChannel ""
#endif
#if MyAppChannel != ""
  #define MyAppDisplayVersion MyAppVersion + " " + MyAppChannel
  #define MyAppFileSuffix "-" + MyAppChannel
#else
  #define MyAppDisplayVersion MyAppVersion
  #define MyAppFileSuffix ""
#endif

#define MyAppName "RiftDM"
#define MyAppSlogan "The next-generation Windows download manager."
#define MyAppPublisher "RiftDM Contributors"
#define MyAppExeName "RiftDM.exe"
#define MyAppMutex "Local\RiftDM_SingleInstance_Mutex_v1"

[Setup]
AppId={{8F4E9C2A-3D7B-4A1E-9B6F-2C8E5D1A7F30}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppDisplayVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=..\LICENSE
OutputDir=..\installer-out
OutputBaseFilename=RiftDM-Setup-{#MyAppVersion}{#MyAppFileSuffix}-x64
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
AppMutex={#MyAppMutex}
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
Name: "{autoprograms}\{#MyAppName}\Browser Extension Folder"; Filename: "{app}\Extension"
Name: "{autoprograms}\{#MyAppName}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register-host"; WorkingDir: "{app}"; Flags: runhidden waituntilterminated; StatusMsg: "Registering browser native messaging integration..."
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--unregister-host"; RunOnceId: "UnregisterRiftDMHost"; Flags: runhidden waituntilterminated

[UninstallDelete]
Type: filesandordirs; Name: "{app}\Extension"
Type: filesandordirs; Name: "{app}\Tools"
Type: dirifempty; Name: "{app}"

[Code]
var
  ClearUserDataChecked: Boolean;

function HasUninstallArg(const Flag: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), Flag) = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function FindInstalledRiftExe(): String;
var
  InstallDir: String;
  SubKey: String;
begin
  Result := '';
  SubKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8F4E9C2A-3D7B-4A1E-9B6F-2C8E5D1A7F30}_is1';

  if RegQueryStringValue(HKEY_CURRENT_USER, SubKey, 'InstallLocation', InstallDir) and (InstallDir <> '') then
  begin
    if FileExists(AddBackslash(InstallDir) + '{#MyAppExeName}') then
    begin
      Result := AddBackslash(InstallDir) + '{#MyAppExeName}';
      Exit;
    end;
  end;

  if RegQueryStringValue(HKEY_LOCAL_MACHINE, SubKey, 'InstallLocation', InstallDir) and (InstallDir <> '') then
  begin
    if FileExists(AddBackslash(InstallDir) + '{#MyAppExeName}') then
    begin
      Result := AddBackslash(InstallDir) + '{#MyAppExeName}';
      Exit;
    end;
  end;
end;

procedure CloseRunningRiftDM(const ExePath: String);
var
  ResultCode: Integer;
  Attempts: Integer;
begin
  if not CheckForMutexes('{#MyAppMutex}') then
    Exit;

  { 1. Gracefully signal RiftDM via IPC (--quit) so active downloads pause & save before exit }
  if (ExePath <> '') and FileExists(ExePath) then
  begin
    Exec(ExePath, '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;

  { 2. Wait briefly for the process and mutex to finish releasing }
  Attempts := 0;
  while CheckForMutexes('{#MyAppMutex}') and (Attempts < 15) do
  begin
    Sleep(150);
    Attempts := Attempts + 1;
  end;

  { 3. Fallback: force-close only if RiftDM is unresponsive and still holding the mutex }
  if CheckForMutexes('{#MyAppMutex}') then
  begin
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#MyAppExeName} /F /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Attempts := 0;
    while CheckForMutexes('{#MyAppMutex}') and (Attempts < 15) do
    begin
      Sleep(150);
      Attempts := Attempts + 1;
    end;
  end;

  { Brief grace delay so Windows releases file locks on RiftDM.exe and Avalonia native DLLs }
  Sleep(250);
end;

function InitializeSetup(): Boolean;
begin
  { Automatically close any running RiftDM instance before Setup checks AppMutex }
  CloseRunningRiftDM(FindInstalledRiftExe());
  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  CloseRunningRiftDM(ExpandConstant('{app}\{#MyAppExeName}'));
end;

procedure InitializeUninstallProgressForm();
var
  OptionsPage: TNewNotebookPage;
  IntroLabel: TNewStaticText;
  ClearDataCheck: TNewCheckBox;
  NoteLabel: TNewStaticText;
  UninstallBtn: TNewButton;
  OrigPageName: String;
  OrigPageDesc: String;
  OrigCancelEnabled: Boolean;
  OrigCancelModalResult: Integer;
begin
  ClearUserDataChecked := HasUninstallArg('/PURGE');
  if UninstallSilent then
    Exit;

  OptionsPage := TNewNotebookPage.Create(UninstallProgressForm);
  OptionsPage.Notebook := UninstallProgressForm.InnerNotebook;
  OptionsPage.Parent := UninstallProgressForm.InnerNotebook;
  OptionsPage.Align := alClient;

  IntroLabel := TNewStaticText.Create(UninstallProgressForm);
  IntroLabel.Parent := OptionsPage;
  IntroLabel.Left := UninstallProgressForm.StatusLabel.Left;
  IntroLabel.Top := UninstallProgressForm.StatusLabel.Top;
  IntroLabel.Width := UninstallProgressForm.InnerNotebook.ClientWidth - IntroLabel.Left * 2;
  IntroLabel.AutoSize := False;
  IntroLabel.WordWrap := True;
  IntroLabel.Height := ScaleY(36);
  IntroLabel.Caption := 'RiftDM and its browser integration (Chrome, Edge, Brave, Vivaldi, and Opera) will be removed from this computer.';

  ClearDataCheck := TNewCheckBox.Create(UninstallProgressForm);
  ClearDataCheck.Parent := OptionsPage;
  ClearDataCheck.Left := IntroLabel.Left;
  ClearDataCheck.Top := IntroLabel.Top + IntroLabel.Height + ScaleY(14);
  ClearDataCheck.Width := IntroLabel.Width;
  ClearDataCheck.Height := ScaleY(24);
  ClearDataCheck.Caption := 'Delete RiftDM user data (settings, download history, queues, and logs)';
  ClearDataCheck.Checked := ClearUserDataChecked;

  NoteLabel := TNewStaticText.Create(UninstallProgressForm);
  NoteLabel.Parent := OptionsPage;
  NoteLabel.Left := ClearDataCheck.Left + ScaleX(18);
  NoteLabel.Top := ClearDataCheck.Top + ClearDataCheck.Height + ScaleY(4);
  NoteLabel.Width := IntroLabel.Width - ScaleX(18);
  NoteLabel.AutoSize := False;
  NoteLabel.WordWrap := True;
  NoteLabel.Height := ScaleY(36);
  NoteLabel.Caption := 'Removes %APPDATA%\RiftDM so no leftovers remain. Your downloaded files in your Downloads folder will never be deleted.';

  UninstallBtn := TNewButton.Create(UninstallProgressForm);
  UninstallBtn.Parent := UninstallProgressForm;
  UninstallBtn.Width := UninstallProgressForm.CancelButton.Width + ScaleX(12);
  UninstallBtn.Height := UninstallProgressForm.CancelButton.Height;
  UninstallBtn.Left := UninstallProgressForm.CancelButton.Left - UninstallBtn.Width - ScaleX(8);
  UninstallBtn.Top := UninstallProgressForm.CancelButton.Top;
  UninstallBtn.Caption := 'Uninstall';
  UninstallBtn.ModalResult := mrOK;
  UninstallBtn.Default := True;
  UninstallBtn.TabOrder := UninstallProgressForm.CancelButton.TabOrder;

  OrigPageName := UninstallProgressForm.PageNameLabel.Caption;
  OrigPageDesc := UninstallProgressForm.PageDescriptionLabel.Caption;
  OrigCancelEnabled := UninstallProgressForm.CancelButton.Enabled;
  OrigCancelModalResult := UninstallProgressForm.CancelButton.ModalResult;

  UninstallProgressForm.PageNameLabel.Caption := 'Uninstall Options';
  UninstallProgressForm.PageDescriptionLabel.Caption := 'Choose cleanup options before removing {#MyAppName}.';
  UninstallProgressForm.InnerNotebook.ActivePage := OptionsPage;
  UninstallProgressForm.CancelButton.Enabled := True;
  UninstallProgressForm.CancelButton.ModalResult := mrCancel;

  if UninstallProgressForm.ShowModal = mrCancel then
    Abort;

  ClearUserDataChecked := ClearDataCheck.Checked;

  UninstallBtn.Visible := False;
  UninstallProgressForm.CancelButton.Enabled := OrigCancelEnabled;
  UninstallProgressForm.CancelButton.ModalResult := OrigCancelModalResult;
  UninstallProgressForm.PageNameLabel.Caption := OrigPageName;
  UninstallProgressForm.PageDescriptionLabel.Caption := OrigPageDesc;
  UninstallProgressForm.InnerNotebook.ActivePage := UninstallProgressForm.InstallingPage;
end;

procedure CleanupBrowserIntegrationFailsafe();
begin
  { Ensure all HKCU NativeMessagingHosts keys and Startup entries are always removed }
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Google\Chrome\NativeMessagingHosts\com.riftdm.host');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Microsoft\Edge\NativeMessagingHosts\com.riftdm.host');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.riftdm.host');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Chromium\NativeMessagingHosts\com.riftdm.host');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Vivaldi\NativeMessagingHosts\com.riftdm.host');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Opera Software\NativeMessagingHosts\com.riftdm.host');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#MyAppName}');
  DeleteFile(ExpandConstant('{userappdata}\RiftDM\com.riftdm.host.json'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RoamingDir: String;
  LocalDir: String;
begin
  if CurUninstallStep = usAppMutexCheck then
  begin
    { Close RiftDM cleanly right before Inno Setup runs its AppMutex check }
    CloseRunningRiftDM(ExpandConstant('{app}\{#MyAppExeName}'));
  end
  else if CurUninstallStep = usUninstall then
  begin
    { Guard against RiftDM being re-launched while the Uninstall Options dialog was open }
    CloseRunningRiftDM(ExpandConstant('{app}\{#MyAppExeName}'));
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    CleanupBrowserIntegrationFailsafe();

    if ClearUserDataChecked then
    begin
      RoamingDir := ExpandConstant('{userappdata}\RiftDM');
      if DirExists(RoamingDir) then
        DelTree(RoamingDir, True, True, True);

      LocalDir := ExpandConstant('{localappdata}\RiftDM');
      if DirExists(LocalDir) then
        DelTree(LocalDir, True, True, True);
    end
    else
    begin
      { Remove empty AppData\RiftDM directory if com.riftdm.host.json was the only file }
      RemoveDir(ExpandConstant('{userappdata}\RiftDM'));
    end;
  end;
end;
