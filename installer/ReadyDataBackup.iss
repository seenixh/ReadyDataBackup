; Inno Setup script for Ready Data Backup.
; Built by tools\publish.ps1, which passes the version and the published folder:
;   ISCC.exe /DAppVersion=1.2.3 /DSourceDir=..\dist\ReadyDataBackup installer\ReadyDataBackup.iss
;
; Releases ship it inside ReadyDataBackup-Setup-<version>.exe (ReadyDataBackupSetup.iss), the installer for both apps,
; which runs it silently.
;
; Installs for all users into Program Files (administrator rights are needed: backups run as SYSTEM from Task
; Scheduler, and the web dashboard is a Windows service). Then:
;   - optionally turns on the web dashboard with the port and password chosen on the "Web dashboard" page; when
;     silent, with the password in the READYDATABACKUP_WEB_PASSWORD environment variable and /WEBPORT=<port>
;     (the password goes to the app through an environment variable, never on a command line);
;   - installs and starts the "Ready Data Backup" service and re-points existing scheduled tasks at the new exe.
; Settings, history and logs live in C:\ProgramData\ReadyDataBackup. Updating keeps them; uninstalling asks.
; Backup drives and backed-up files are never touched.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\ReadyDataBackup"
#endif
#define AppName "Ready Data Backup"
#define AppExe "ReadyDataBackup.exe"
#define ServiceName "ReadyDataBackup"

[Setup]
AppId={{1A608055-987C-45F6-9210-258E3B6BB426}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=seenixh
AppPublisherURL=https://github.com/seenixh/ReadyDataBackup
AppSupportURL=https://github.com/seenixh/ReadyDataBackup/issues
AppUpdatesURL=https://github.com/seenixh/ReadyDataBackup/releases
; "Not thoroughly tested, use at your own risk", shown before installing.
InfoBeforeFile=Warning.txt
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=ReadyDataBackup-Setup-{#AppVersion}
SetupIconFile=..\src\ReadyDataBackup\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
; Setup stops the service and closes the app itself (see PrepareToInstall), and refuses while a backup runs.
CloseApplications=no
RestartApplications=no
SetupLogging=yes
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoCompany=seenixh
VersionInfoDescription={#AppName} Setup

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Left behind by the old script-based install.
Type: files; Name: "{app}\install.ps1"

[Files]
; aspnetcorev2_inprocess.dll is the IIS hosting module; the dashboard runs on its own web server.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "aspnetcorev2_inprocess.dll"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; The app's own updater runs Setup silently with /RELAUNCH=1: open the app again afterwards.
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: RelaunchAfterUpdate

[UninstallRun]
; Removes the service, its firewall rule and every scheduled task. Settings and history are dealt with below.
Filename: "{app}\{#AppExe}"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveReadyDataBackupService"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AppExe}"; Flags: runhidden; RunOnceId: "StopReadyDataBackupApp"

[Code]
const
  PasswordEnvVar = 'READYDATABACKUP_WEB_PASSWORD';
  BusyExitCode = 3;

var
  WebPage: TWizardPage;
  WebEnable: TNewCheckBox;
  WebPort: TNewEdit;
  WebPassword, WebPassword2: TPasswordEdit;
  WebAlreadySetUp: Boolean;
  WebConfigured: Boolean;

function SetEnvironmentVariable(lpName: String; lpValue: String): BOOL;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

function DataDir: String;
begin
  Result := ExpandConstant('{commonappdata}\ReadyDataBackup');
end;

{ An earlier install already chose a web password: keep its web settings (they're changed in the app). }
function HasWebPassword: Boolean;
var
  S: AnsiString;
begin
  Result := LoadStringFromFile(DataDir + '\config.json', S) and (Pos('"PasswordHash"', String(S)) > 0);
end;

{ Runs a small PowerShell check. Mode "check": exit 3 if a backup or health check is running.
  Mode "stop": the same check, then stops the service and closes the desktop/tray app. }
function RunProcessCheck(Mode: String): Integer;
var
  Script: String;
  FileName: String;
begin
  Script :=
    'param([string]$Mode)' + #13#10 +
    '$procs = @(Get-CimInstance Win32_Process -Filter "Name=''{#AppExe}''")' + #13#10 +
    'if (@($procs | Where-Object { $_.CommandLine -match ''--run-job|--monitor'' }).Count -gt 0) { exit ' + IntToStr(BusyExitCode) + ' }' + #13#10 +
    'if ($Mode -eq ''stop'') {' + #13#10 +
    '  $svc = Get-Service -Name ''{#ServiceName}'' -ErrorAction SilentlyContinue' + #13#10 +
    '  if ($svc -and $svc.Status -ne ''Stopped'') {' + #13#10 +
    '    Stop-Service -Name ''{#ServiceName}'' -Force -ErrorAction SilentlyContinue' + #13#10 +
    '    try { $svc.WaitForStatus(''Stopped'', [TimeSpan]::FromSeconds(30)) } catch { }' + #13#10 +
    '  }' + #13#10 +
    '  Get-CimInstance Win32_Process -Filter "Name=''{#AppExe}''" | Where-Object { $_.CommandLine -notmatch ''--run-job|--monitor'' } |' + #13#10 +
    '    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }' + #13#10 +
    '  Start-Sleep -Milliseconds 800' + #13#10 +
    '}' + #13#10 +
    'exit 0' + #13#10;
  FileName := GenerateUniqueName(GetTempDir, '.ps1');
  if not SaveStringToFile(FileName, Script, False) then
  begin
    Result := 0;
    exit;
  end;
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + FileName + '" -Mode ' + Mode,
    '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := 0;
  DeleteFile(FileName);
end;

// ---- Web dashboard page ----------------------------------------------------------------------------

procedure WebEnableClick(Sender: TObject);
begin
  WebPort.Enabled := WebEnable.Checked;
  WebPassword.Enabled := WebEnable.Checked;
  WebPassword2.Enabled := WebEnable.Checked;
end;

function AddLabel(Caption: String; Top: Integer): TNewStaticText;
begin
  Result := TNewStaticText.Create(WebPage);
  Result.Parent := WebPage.Surface;
  Result.Top := Top;
  Result.Width := WebPage.SurfaceWidth;
  Result.WordWrap := True;
  Result.Caption := Caption;
end;

procedure InitializeWizard;
var
  Info, Lbl, Note: TNewStaticText;
  Y: Integer;
begin
  WebAlreadySetUp := HasWebPassword;
  WebPage := CreateCustomPage(wpSelectTasks, 'Web dashboard',
    'Check and manage your backups from a browser on your phone or another PC.');

  Info := AddLabel('Ready Data Backup can show a password-protected dashboard on your local network: backup health, ' +
    'logs and diagnostics, running and pausing backups, and editing jobs. Only devices on your local network ' +
    '(or a VPN such as Tailscale) can connect.', 0);
  Y := Info.Top + Info.Height + ScaleY(14);

  WebEnable := TNewCheckBox.Create(WebPage);
  WebEnable.Parent := WebPage.Surface;
  WebEnable.Top := Y;
  WebEnable.Width := WebPage.SurfaceWidth;
  WebEnable.Height := ScaleY(17);
  WebEnable.Caption := 'Turn on the web dashboard';
  WebEnable.Checked := True;
  WebEnable.OnClick := @WebEnableClick;
  Y := WebEnable.Top + WebEnable.Height + ScaleY(12);

  Lbl := AddLabel('Port:', Y);
  WebPort := TNewEdit.Create(WebPage);
  WebPort.Parent := WebPage.Surface;
  WebPort.Top := Lbl.Top + Lbl.Height + ScaleY(3);
  WebPort.Width := ScaleX(80);
  WebPort.Text := '8740';
  Y := WebPort.Top + WebPort.Height + ScaleY(10);

  Lbl := AddLabel('Password (at least 8 characters):', Y);
  WebPassword := TPasswordEdit.Create(WebPage);
  WebPassword.Parent := WebPage.Surface;
  WebPassword.Top := Lbl.Top + Lbl.Height + ScaleY(3);
  WebPassword.Width := ScaleX(240);
  Y := WebPassword.Top + WebPassword.Height + ScaleY(10);

  Lbl := AddLabel('Type the password again:', Y);
  WebPassword2 := TPasswordEdit.Create(WebPage);
  WebPassword2.Parent := WebPage.Surface;
  WebPassword2.Top := Lbl.Top + Lbl.Height + ScaleY(3);
  WebPassword2.Width := ScaleX(240);
  Y := WebPassword2.Top + WebPassword2.Height + ScaleY(14);

  Note := AddLabel('You can change all of this later in Ready Data Backup › Settings › Web access.', Y);
  Note.Font.Color := clGray;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (WebPage <> nil) and (PageID = WebPage.ID) and (WebAlreadySetUp or WizardSilent);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Port: Integer;
begin
  Result := True;
  // Silent Setup goes through the pages too, with nothing typed in: its password comes from the environment.
  if WizardSilent or (WebPage = nil) or (CurPageID <> WebPage.ID) or not WebEnable.Checked then exit;
  Port := StrToIntDef(Trim(WebPort.Text), 0);
  if (Port < 1) or (Port > 65535) then
  begin
    MsgBox('The port must be a number between 1 and 65535 (8740 is fine for most networks).', mbError, MB_OK);
    Result := False;
  end
  else if Length(WebPassword.Text) < 8 then
  begin
    MsgBox('Choose a password of at least 8 characters, or untick "Turn on the web dashboard".', mbError, MB_OK);
    Result := False;
  end
  else if WebPassword.Text <> WebPassword2.Text then
  begin
    MsgBox('The two passwords are different. Type them again.', mbError, MB_OK);
    Result := False;
  end;
end;

// ---- Install ---------------------------------------------------------------------------------------

function RelaunchAfterUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if RunProcessCheck('stop') = BusyExitCode then
    Result := 'A backup or health check is running right now. Let it finish (the app''s dashboard shows its progress), then run Setup again.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Exe, Password: String;
  Port, Code: Integer;
begin
  if CurStep <> ssPostInstall then exit;
  Exe := ExpandConstant('{app}\{#AppExe}');

  // The web dashboard of a new install: from the "Web dashboard" page, or when Setup runs silently (for example from
  // ReadyDataBackup-Setup, the installer for both apps) from the environment variable and /WEBPORT=.
  Password := '';
  Port := 8740;
  if WizardSilent then
  begin
    Password := GetEnv(PasswordEnvVar);
    Port := StrToIntDef(ExpandConstant('{param:WEBPORT|8740}'), 8740);
  end
  else if WebEnable.Checked then
  begin
    Password := WebPassword.Text;
    Port := StrToIntDef(Trim(WebPort.Text), 8740);
  end;
  WebConfigured := False;
  if (not WebAlreadySetUp) and (Password <> '') then
  begin
    WizardForm.StatusLabel.Caption := 'Turning on the web dashboard...';
    SetEnvironmentVariable(PasswordEnvVar, Password);
    try
      if Exec(Exe, '--configure-remote --enable --port ' + IntToStr(Port), '',
        SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
        WebConfigured := True
      else
        SuppressibleMsgBox('The web dashboard could not be turned on (code ' + IntToStr(Code) + '). ' +
          'Turn it on later in Ready Data Backup › Settings › Web access.', mbError, MB_OK, IDOK);
    finally
      SetEnvironmentVariable(PasswordEnvVar, '');
    end;
  end;

  WizardForm.StatusLabel.Caption := 'Installing the Ready Data Backup service...';
  if not Exec(Exe, '--install-service', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    SuppressibleMsgBox('The Ready Data Backup service could not be installed or started (code ' + IntToStr(Code) + '). ' +
      'Backups still run from Task Scheduler; only the web dashboard needs the service. ' +
      'Try Settings › Web access › Install service in the app; details are in its diagnostic log.', mbError, MB_OK, IDOK);
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Delta: Integer;
begin
  if (CurPageID = wpFinished) and WebConfigured then
  begin
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 +
      'Web dashboard: https://' + GetComputerNameString + ':' + IntToStr(StrToIntDef(Trim(WebPort.Text), 8740)) + '/' + #13#10 +
      'The browser will warn about the certificate until you install it on that device ' +
      '(the sign-in page explains how).';
    // The page was laid out for the shorter text: make room.
    Delta := WizardForm.AdjustLabelHeight(WizardForm.FinishedLabel);
    WizardForm.RunList.Top := WizardForm.RunList.Top + Delta;
  end;
end;

// ---- Uninstall -------------------------------------------------------------------------------------

function InitializeUninstall: Boolean;
begin
  Result := True;
  if RunProcessCheck('check') = BusyExitCode then
  begin
    SuppressibleMsgBox('A backup or health check is running right now. Let it finish, then uninstall again.', mbError, MB_OK, IDOK);
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and DirExists(DataDir) then
    if SuppressibleMsgBox('Also delete the Ready Data Backup settings, backup jobs, run history and logs?' + #13#10#13#10 +
      DataDir + #13#10#13#10 +
      'Choose No to keep them for a later reinstall. Your backup drives and backed-up files are not touched either way.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(DataDir, True, True, True);
end;
