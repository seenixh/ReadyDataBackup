; Inno Setup script for ReadyDataBackup-Setup-<version>.exe, the one installer for both apps.
; Built by tools\publish.ps1 after the apps' own installers (ReadyDataBackup.iss, ReadyDataBackupCompanion.iss) have
; been built into dist\parts:
;   ISCC.exe /DAppVersion=1.2.3 /DPartsDir=..\dist\parts installer\ReadyDataBackupSetup.iss
;
; Asks what this PC is:
;   - the backup server: Ready Data Backup (the app, its Windows service and the web dashboard), or
;   - a PC that the server backs up: Ready Data Backup Companion,
; then runs that app's own installer without its wizard while showing its progress here. Each app keeps its own entry
; in Settings > Apps, so it is updated and uninstalled on its own. This Setup installs nothing else and has no
; uninstaller of its own.
;
; Unattended installs and updates (exit code 0 means installed; 7 means it stopped before changing anything, with the
; reason in the log):
;   ReadyDataBackup-Setup-1.2.3.exe /VERYSILENT /ROLE=companion
;   ReadyDataBackup-Setup-1.2.3.exe /VERYSILENT /ROLE=server [/WEBPORT=8740] [/RELAUNCH=1]
;     A new server's web dashboard is turned on when the READYDATABACKUP_WEB_PASSWORD environment variable holds its
;     password (at least 8 characters).
; Without /ROLE a silent run updates whichever of the two apps is installed.
;
; Download and install in either app (1.2.0 and later) runs this Setup with /SILENT /UPDATE=click /UPDATEPID=<pid>
; /ROLE=server|companion: it asks that app to close, updates it, and opens it again afterwards, also when the update
; didn't go in (UpdateFromApp.iss). Versions before 1.2.0 pass /VERYSILENT /ROLE=server /RELAUNCH=1 (or
; /ROLE=companion), which works as before.
;
; A test build (/DTestDir=<folder> /DPartsDir=<test parts>) installs nothing on the PC: it needs no administrator
; rights and "installs" the apps in <folder>\server and <folder>\companion with stand-in parts, to test updates from
; test copies of the apps.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PartsDir
  #define PartsDir "..\dist\parts"
#endif
#define AppName "Ready Data Backup"
#define ServerName "Ready Data Backup"
#define CompanionName "Ready Data Backup Companion"
#define ServerExe "ReadyDataBackup.exe"
#define CompanionExe "ReadyDataBackupCompanion.exe"
#define ServerSetup "ReadyDataBackupServer-Setup.exe"
#define CompanionSetup "ReadyDataBackupCompanion-Setup.exe"
; The AppIds in ReadyDataBackup.iss and ReadyDataBackupCompanion.iss: their entries in Settings > Apps.
#define ServerAppId "{1A608055-987C-45F6-9210-258E3B6BB426}"
#define CompanionAppId "{D9DDB43D-2FD3-4F68-8467-C8E4ECBA9822}"

[Setup]
#ifdef TestDir
AppId={{5C0F3B7E-2A61-4D8E-9B47-6E1D20C9A3F5}
#else
AppId={{EF654A18-417D-45E7-B910-93D0922E9965}
#endif
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=seenixh
AppPublisherURL=https://github.com/seenixh/ReadyDataBackup
AppSupportURL=https://github.com/seenixh/ReadyDataBackup/issues
AppUpdatesURL=https://github.com/seenixh/ReadyDataBackup/releases
; "Not thoroughly tested, use at your own risk", shown before installing.
InfoBeforeFile=Warning.txt
; The apps' own installers choose their folders and write their uninstallers.
CreateAppDir=no
Uninstallable=no
DisableProgramGroupPage=yes
DisableReadyPage=yes
#ifdef TestDir
PrivilegesRequired=lowest
OutputDir={#TestDir}\setup
Compression=lzma2/fast
#else
PrivilegesRequired=admin
OutputDir=..\dist
#endif
OutputBaseFilename=ReadyDataBackup-Setup-{#AppVersion}
SetupIconFile=..\src\ReadyDataBackup\Assets\app.ico
; The two installers inside are compressed already.
#ifndef TestDir
Compression=lzma2/max
#endif
SolidCompression=no
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
; The apps' installers close and restart their apps themselves.
CloseApplications=no
RestartApplications=no
SetupLogging=yes
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoCompany=seenixh
VersionInfoDescription={#AppName} Setup

[Files]
Source: "{#PartsDir}\{#ServerSetup}"; Flags: dontcopy nocompression
Source: "{#PartsDir}\{#CompanionSetup}"; Flags: dontcopy nocompression

[Run]
; The app needs administrator rights, like Setup has.
Filename: "{code:InstalledExe|server}"; Description: "Open {#ServerName}"; Flags: nowait postinstall skipifsilent runascurrentuser; Check: Installed('server')
Filename: "{code:InstalledExe|companion}"; Description: "Open {#CompanionName}"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: Installed('companion')
; After a silent install or update the companion goes back next to the clock, as the user who ran Setup. (Its own
; installer can't do that: it runs from this elevated Setup.) After Download and install it opens again instead
; (DeinitializeSetup).
Filename: "{code:InstalledExe|companion}"; Parameters: "--tray"; Flags: nowait runasoriginaluser; Check: StartCompanionInTray

[Code]
#include "UpdateFromApp.iss"

const
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\';
  PasswordEnvVar = 'READYDATABACKUP_WEB_PASSWORD';
  DefaultPort = 8740;

var
  RolePage: TWizardPage;
  ServerOption, CompanionOption: TNewRadioButton;
  WebPage: TWizardPage;
  WebEnable: TNewCheckBox;
  WebPort: TNewEdit;
  WebPassword, WebPassword2: TPasswordEdit;
  ProgressPage: TOutputProgressWizardPage;
  ServerChosen, CompanionChosen: Boolean;
  ServerInstalledNow, CompanionInstalledNow: Boolean;
  WebAlreadySetUp, WebConfiguredNow: Boolean;
  PartNotes: String;

function SetEnvironmentVariable(lpName: String; lpValue: String): BOOL;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

// ---- What is installed -----------------------------------------------------------------------------

function RoleKey(Role: String): String;
begin
  if Role = 'server' then
    Result := UninstallKey + '{#ServerAppId}_is1'
  else
    Result := UninstallKey + '{#CompanionAppId}_is1';
end;

function InstalledExe(Role: String): String; forward;

function RoleInstalled(Role: String): Boolean;
begin
#ifdef TestDir
  Result := FileExists(InstalledExe(Role));
#else
  Result := RegKeyExists(HKLM64, RoleKey(Role));
#endif
end;

function RoleVersion(Role: String): String;
begin
  if not RegQueryStringValue(HKLM64, RoleKey(Role), 'DisplayVersion', Result) then Result := '';
end;

function InstalledExe(Role: String): String;
var
  Dir: String;
begin
#ifdef TestDir
  if Role = 'server' then
    Result := '{#TestDir}\server\{#ServerExe}'
  else
    Result := '{#TestDir}\companion\{#CompanionExe}';
  exit;
#endif
  if not RegQueryStringValue(HKLM64, RoleKey(Role), 'InstallLocation', Dir) or (Dir = '') then
    if Role = 'server' then
      Dir := ExpandConstant('{commonpf64}\{#ServerName}')
    else
      Dir := ExpandConstant('{commonpf64}\{#CompanionName}');
  if Role = 'server' then
    Result := AddBackslash(Dir) + '{#ServerExe}'
  else
    Result := AddBackslash(Dir) + '{#CompanionExe}';
end;

{ Installed in this run (for the Finished page and [Run]). }
function Installed(Role: String): Boolean;
begin
  if Role = 'server' then
    Result := ServerInstalledNow
  else
    Result := CompanionInstalledNow;
end;

function StartCompanionInTray: Boolean;
begin
  Result := WizardSilent and CompanionInstalledNow and not UpdatingFromApp;
end;

{ An earlier install already chose a web password: keep its web settings (they're changed in the app). }
function HasWebPassword: Boolean;
var
  S: AnsiString;
begin
  Result := LoadStringFromFile(ExpandConstant('{commonappdata}\ReadyDataBackup\config.json'), S) and
    (Pos('"PasswordHash"', String(S)) > 0);
end;

function RoleParam: String;
begin
  Result := Lowercase(Trim(ExpandConstant('{param:ROLE|}')));
end;

// ---- Which app: the first page after the warning ---------------------------------------------------

function AddText(Page: TWizardPage; Caption: String; Left, Top: Integer): TNewStaticText;
begin
  Result := TNewStaticText.Create(Page);
  Result.Parent := Page.Surface;
  Result.Left := Left;
  Result.Top := Top;
  Result.Width := Page.SurfaceWidth - Left;
  Result.WordWrap := True;
  Result.Caption := Caption;
end;

function AddOption(Caption, Description: String; var Top: Integer): TNewRadioButton;
var
  Text: TNewStaticText;
begin
  Result := TNewRadioButton.Create(RolePage);
  Result.Parent := RolePage.Surface;
  Result.Top := Top;
  Result.Width := RolePage.SurfaceWidth;
  Result.Height := ScaleY(18);
  Result.Caption := Caption;
  Result.Font.Style := [fsBold];
  Text := AddText(RolePage, Description, ScaleX(18), Result.Top + Result.Height + ScaleY(2));
  Top := Text.Top + Text.Height + ScaleY(16);
end;

function InstalledNote(Role: String): String;
begin
  Result := '';
  if RoleInstalled(Role) then
    if RoleVersion(Role) <> '' then
      Result := ' Version ' + RoleVersion(Role) + ' is installed on this PC; Setup updates it.'
    else
      Result := ' It is installed on this PC; Setup updates it.';
end;

function WebPageSkipped: Boolean; forward;

{ Next is "Install" on the last page before installing (there is no Ready page). }
procedure UpdateNextButton;
begin
  if (RolePage <> nil) and (WizardForm.CurPageID = RolePage.ID) then
  begin
    WizardForm.NextButton.Enabled := ServerOption.Checked or CompanionOption.Checked;
    if (ServerOption.Checked or CompanionOption.Checked) and WebPageSkipped then
      WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall)
    else
      WizardForm.NextButton.Caption := SetupMessage(msgButtonNext);
  end
  else if (WebPage <> nil) and (WizardForm.CurPageID = WebPage.ID) then
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

procedure OptionClick(Sender: TObject);
begin
  UpdateNextButton;
end;

procedure CreateRolePage;
var
  Note: TNewStaticText;
  Y: Integer;
begin
  RolePage := CreateCustomPage(wpInfoBefore, 'What is this PC?',
    'Ready Data Backup has an app for the PC that keeps the backups, and a small one for the other PCs.');
  Y := 0;
  ServerOption := AddOption('The backup server',
    '{#ServerName}: backs up this PC''s drives to backup drives on a schedule, and the folders that the other PCs ' +
    'choose. It runs a Windows service with a web dashboard for your phone or another PC. Install it on one PC.' +
    InstalledNote('server'), Y);
  CompanionOption := AddOption('Another PC that the server backs up',
    '{#CompanionName}: a small app next to the clock. Right-click a folder, file or app in File Explorer to have ' +
    'the server back it up over the network. It adds Microsoft''s .NET 10 Desktop Runtime if the PC needs it.' +
    InstalledNote('companion'), Y);
  Note := AddText(RolePage, 'Install the companion on each PC you want backed up, after the server.', 0, Y);
  Note.Font.Color := clGray;
  ServerOption.OnClick := @OptionClick;
  CompanionOption.OnClick := @OptionClick;

  if RoleParam = 'server' then ServerOption.Checked := True
  else if RoleParam = 'companion' then CompanionOption.Checked := True
  else if RoleInstalled('server') then ServerOption.Checked := True
  else if RoleInstalled('companion') then CompanionOption.Checked := True;
end;

// ---- Web dashboard (a new server only) -------------------------------------------------------------

procedure WebEnableClick(Sender: TObject);
begin
  WebPort.Enabled := WebEnable.Checked;
  WebPassword.Enabled := WebEnable.Checked;
  WebPassword2.Enabled := WebEnable.Checked;
end;

procedure CreateWebPage;
var
  Info, Lbl: TNewStaticText;
  Y: Integer;
begin
  WebPage := CreateCustomPage(RolePage.ID, 'Web dashboard',
    'Check and manage your backups from a browser on your phone or another PC.');
  Info := AddText(WebPage, 'Ready Data Backup can show a password-protected dashboard on your local network: backup ' +
    'health, logs and diagnostics, running and pausing backups, and editing jobs. Only devices on your local network ' +
    '(or a VPN such as Tailscale) can connect. The other PCs'' companions need it too.', 0, 0);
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

  Lbl := AddText(WebPage, 'Port:', 0, Y);
  WebPort := TNewEdit.Create(WebPage);
  WebPort.Parent := WebPage.Surface;
  WebPort.Top := Lbl.Top + Lbl.Height + ScaleY(3);
  WebPort.Width := ScaleX(80);
  WebPort.Text := IntToStr(DefaultPort);
  Y := WebPort.Top + WebPort.Height + ScaleY(10);

  Lbl := AddText(WebPage, 'Password (at least 8 characters):', 0, Y);
  WebPassword := TPasswordEdit.Create(WebPage);
  WebPassword.Parent := WebPage.Surface;
  WebPassword.Top := Lbl.Top + Lbl.Height + ScaleY(3);
  WebPassword.Width := ScaleX(240);
  Y := WebPassword.Top + WebPassword.Height + ScaleY(10);

  Lbl := AddText(WebPage, 'Type the password again:', 0, Y);
  WebPassword2 := TPasswordEdit.Create(WebPage);
  WebPassword2.Parent := WebPage.Surface;
  WebPassword2.Top := Lbl.Top + Lbl.Height + ScaleY(3);
  WebPassword2.Width := ScaleX(240);
  Y := WebPassword2.Top + WebPassword2.Height + ScaleY(14);

  Lbl := AddText(WebPage, 'You can change all of this later in Ready Data Backup › Settings › Web access.', 0, Y);
  Lbl.Font.Color := clGray;
end;

function WebPortNumber: Integer;
begin
  Result := StrToIntDef(Trim(WebPort.Text), DefaultPort);
end;

// ---- Wizard ----------------------------------------------------------------------------------------

procedure InitializeWizard;
begin
  WebAlreadySetUp := HasWebPassword;
  CreateRolePage;
  CreateWebPage;
  ProgressPage := CreateOutputProgressPage('Installing', 'Please wait while Setup installs the app you chose.');
end;

function WebPageSkipped: Boolean;
begin
  Result := WizardSilent or WebAlreadySetUp or not ServerOption.Checked;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = WebPage.ID) and WebPageSkipped;
end;

{ Inno Setup lays out the Finished page before this script changes its text: make room for the longer text. }
procedure SetFinishedText(Text: String);
var
  Delta: Integer;
begin
  WizardForm.FinishedLabel.Caption := Text;
  Delta := WizardForm.AdjustLabelHeight(WizardForm.FinishedLabel);
  WizardForm.RunList.Top := WizardForm.RunList.Top + Delta;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Text: String;
begin
  if (CurPageID = RolePage.ID) or (CurPageID = WebPage.ID) then
    UpdateNextButton
  else if CurPageID = wpFinished then
  begin
    Text := '';
    if ServerInstalledNow then
    begin
      Text := '{#ServerName} is installed.';
      if WebConfiguredNow then
        Text := Text + #13#10#13#10 + 'Web dashboard: https://' + GetComputerNameString + ':' + IntToStr(WebPortNumber) + '/' + #13#10 +
          'The browser will warn about the certificate until you install it on that device (the sign-in page explains how).';
    end;
    if CompanionInstalledNow then
    begin
      if Text <> '' then Text := Text + #13#10#13#10;
      Text := Text + '{#CompanionName} is installed.' + #13#10#13#10 +
        'Next: connect this PC to the backup server. On the server, open Ready Data Backup › Settings › Companion PCs › ' +
        'Pair a PC, then enter the server''s name and the code it shows in the companion.' + #13#10#13#10 +
        'To choose what is backed up, right-click a folder, file or app in File Explorer and choose ' +
        '"Back up with Ready Data Backup".';
    end;
    if PartNotes <> '' then Text := Text + #13#10#13#10 + PartNotes;
    if Text <> '' then SetFinishedText(Text);
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Port: Integer;
begin
  Result := True;
  // Silent Setup goes through the pages too, with nothing typed in.
  if WizardSilent or (CurPageID <> WebPage.ID) or not WebEnable.Checked then exit;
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

// ---- Install: run the chosen app's own installer ---------------------------------------------------

{ /VERYSILENT and /SILENT both make WizardSilent true. }
function VerySilent: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/VERYSILENT') = 0 then Result := True;
end;

function PartLogName(Role: String): String;
var
  OwnLog: String;
begin
  OwnLog := ExpandConstant('{log}');
  if OwnLog = '' then
    Result := AddBackslash(GetTempDir) + 'ReadyDataBackup Setup (' + Role + ').log'
  else
    Result := ChangeFileExt(OwnLog, '') + ' (' + Role + ')' + ExtractFileExt(OwnLog);
end;

{ The installers' own messages that /SUPPRESSMSGBOXES answered (for example "the web dashboard could not be turned
  on"), and the reason when one stopped before installing. Inno Setup logs them as
  "Defaulting to OK for suppressed message box (OK):" and "PrepareToInstall failed: ..." followed by the text. }
function MessagesInLog(FileName: String; StopReason: Boolean): String;
var
  Lines: TArrayOfString;
  I, P: Integer;
  Line, Marker: String;
  Collect: Boolean;
begin
  Result := '';
  if not LoadStringsFromFile(FileName, Lines) then exit;
  Collect := False;
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Lines[I];
    // Log lines start with a time stamp: "2026-12-05 10:11:12.345   text".
    if (Length(Line) > 26) and (Line[5] = '-') and (Line[14] = ':') then
    begin
      Line := Trim(Copy(Line, 24, MaxInt));
      Collect := False;
      if StopReason then Marker := 'PrepareToInstall failed:' else Marker := 'suppressed message box';
      P := Pos(Marker, Line);
      if P > 0 then
      begin
        Line := Trim(Copy(Line, P + Length(Marker), MaxInt));
        if (not StopReason) and (Pos(':', Line) > 0) and (Pos('(', Line) = 1) then
          Line := Trim(Copy(Line, Pos(':', Line) + 1, MaxInt));
        Collect := True;
        if Line <> '' then
        begin
          if Result <> '' then Result := Result + #13#10;
          Result := Result + Line;
        end;
      end;
    end
    else if Collect and (Trim(Line) <> '') then
    begin
      if Result <> '' then Result := Result + #13#10;
      Result := Result + Trim(Line);
    end;
  end;
end;

function RunPart(Role: String): String;
var
  FileName, Name, Params, PartLog, Password, Reason: String;
  Code: Integer;
begin
  Result := '';
  if Role = 'server' then
  begin
    FileName := '{#ServerSetup}';
    Name := '{#ServerName}';
  end
  else
  begin
    FileName := '{#CompanionSetup}';
    Name := '{#CompanionName}';
  end;
  PartLog := PartLogName(Role);

  if VerySilent or not WizardSilent then Params := '/VERYSILENT' else Params := '/SILENT';
  Params := Params + ' /SUPPRESSMSGBOXES /NORESTART /SP- /LOG="' + PartLog + '"';
  Password := '';
  if Role = 'server' then
  begin
    // An older app's update: the server's installer opens it again. (After Download and install this Setup does.)
    if (ExpandConstant('{param:RELAUNCH|0}') = '1') and not UpdatingFromApp then Params := Params + ' /RELAUNCH=1';
    if not WebAlreadySetUp then
    begin
      if not WizardSilent then
      begin
        if WebEnable.Checked then
        begin
          Password := WebPassword.Text;
          Params := Params + ' /WEBPORT=' + IntToStr(WebPortNumber);
        end;
      end
      else
      begin
        Password := GetEnv(PasswordEnvVar);
        if ExpandConstant('{param:WEBPORT|}') <> '' then Params := Params + ' /WEBPORT=' + ExpandConstant('{param:WEBPORT|}');
      end;
    end;
  end
  else
    // This Setup starts the companion afterwards, as the user who ran it.
    Params := Params + ' /NOSTART=1';

  if not WizardSilent then
    ProgressPage.SetText('Installing ' + Name + '...', 'This can take a few minutes.');
  ExtractTemporaryFile(FileName);
  Log('Running ' + FileName + ' ' + Params);
  // The password reaches the server's installer through its environment, never on a command line.
  if Password <> '' then SetEnvironmentVariable(PasswordEnvVar, Password);
  try
    if not Exec(ExpandConstant('{tmp}\') + FileName, Params, '', SW_SHOW, ewWaitUntilTerminated, Code) then
    begin
      Result := Name + ' could not be installed: its installer did not start (' + SysErrorMessage(Code) + ').';
      exit;
    end;
  finally
    if Password <> '' then SetEnvironmentVariable(PasswordEnvVar, '');
  end;
  Log(FileName + ' finished with exit code ' + IntToStr(Code) + '. Its log: ' + PartLog);

  if Code = 0 then
  begin
    if Role = 'server' then
    begin
      ServerInstalledNow := True;
      WebConfiguredNow := (not WebAlreadySetUp) and (Password <> '') and HasWebPassword;
    end
    else
      CompanionInstalledNow := True;
    Reason := MessagesInLog(PartLog, False);
    if Reason <> '' then
    begin
      Log('Messages from ' + Name + ' Setup: ' + Reason);
      if PartNotes <> '' then PartNotes := PartNotes + #13#10;
      PartNotes := PartNotes + Reason;
    end;
    exit;
  end;

  Reason := '';
  if (Code = 7) or (Code = 8) then Reason := MessagesInLog(PartLog, True);
  if Reason = '' then
    case Code of
      2, 5: Reason := 'Its installer was canceled.';
      7, 8: Reason := 'Its installer stopped before installing.';
    else
      Reason := 'Its installer stopped with code ' + IntToStr(Code) + '.';
    end;
  Result := Name + ' was not installed or updated.' + #13#10#13#10 + Reason + #13#10#13#10 + 'Details: ' + PartLog;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  // Download and install: the app closes now (Setup has its administrator rights), and opens again at the end.
  CloseUpdatingApp;
  ServerChosen := False;
  CompanionChosen := False;
  if not WizardSilent then
  begin
    ServerChosen := ServerOption.Checked;
    CompanionChosen := CompanionOption.Checked;
  end
  else if RoleParam = 'server' then ServerChosen := True
  else if RoleParam = 'companion' then CompanionChosen := True
  else if RoleParam = '' then
  begin
    // An update: whichever app is installed.
    ServerChosen := RoleInstalled('server');
    CompanionChosen := RoleInstalled('companion');
    if not ServerChosen and not CompanionChosen then
      Result := 'Neither app is installed yet. Choose one with /ROLE=server (the backup server) or /ROLE=companion (another PC).';
  end
  else
    Result := 'Unknown /ROLE "' + RoleParam + '". Use /ROLE=server (the backup server) or /ROLE=companion (another PC).';
  if Result <> '' then exit;

  if not WizardSilent then
  begin
    ProgressPage.Show;
    ProgressPage.ProgressBar.Style := npbstMarquee;
  end;
  try
    if ServerChosen then Result := RunPart('server');
    if (Result = '') and CompanionChosen then Result := RunPart('companion');
  finally
    if not WizardSilent then ProgressPage.Hide;
  end;
end;

{ After Download and install: open the app that started it again, updated or not (it says how it went). }
procedure DeinitializeSetup;
begin
  if not UpdatingFromApp then exit;
  if (RoleParam = 'server') or ((RoleParam = '') and ServerChosen) then
    StartAppAfterUpdate(InstalledExe('server'), False)
  else if (RoleParam = 'companion') or ((RoleParam = '') and CompanionChosen) then
    StartAppAfterUpdate(InstalledExe('companion'), True);
end;
