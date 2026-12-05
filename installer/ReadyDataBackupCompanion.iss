; Inno Setup script for Ready Data Backup Companion, the small app for the other PCs on the network.
; Built by tools\publish.ps1, which passes the version and the published folder:
;   ISCC.exe /DAppVersion=1.2.3 /DSourceDir=..\dist\ReadyDataBackupCompanion installer\ReadyDataBackupCompanion.iss
; Releases ship it inside ReadyDataBackup-Setup-<version>.exe (ReadyDataBackupSetup.iss), the installer for both apps,
; and on its own as ReadyDataBackupCompanion-Setup-<version>.exe, which companions before 1.1 update themselves with.
;
; Installs for all users into Program Files and:
;   - installs the .NET 10 Desktop Runtime if it is missing (downloaded from Microsoft);
;   - adds "Back up with Ready Data Backup" to File Explorer's right-click menu for files, folders, drives and the
;     background of a folder (on Windows 11 under "Show more options");
;   - starts the companion next to the clock when anyone signs in to Windows.
; Uninstalling stops sharing every folder, removes the backup account and firewall rule, and tells the backup server
; (backups already made stay on the server).

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\ReadyDataBackupCompanion"
#endif
#define AppName "Ready Data Backup Companion"
#define AppExe "ReadyDataBackupCompanion.exe"
#define VerbKey "ReadyDataBackupCompanion"
#define VerbText "Back up with Ready Data Backup"
#define RuntimeUrl "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe"
#define RuntimeFile "windowsdesktop-runtime-win-x64.exe"
#define ShellDll "ReadyDataBackupShell.dll"
#define MenuPackage "ReadyDataBackupCompanion.msix"
#define MenuPackageName "ReadyDataBackup.Companion"

[Setup]
AppId={{D9DDB43D-2FD3-4F68-8467-C8E4ECBA9822}
AppPublisherURL=https://github.com/seenixh/ReadyDataBackup
AppSupportURL=https://github.com/seenixh/ReadyDataBackup/issues
AppUpdatesURL=https://github.com/seenixh/ReadyDataBackup/releases
; "Not thoroughly tested, use at your own risk", shown before installing.
InfoBeforeFile=Warning.txt
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=seenixh
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=ReadyDataBackupCompanion-Setup-{#AppVersion}
SetupIconFile=..\src\ReadyDataBackup.Companion\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
; Setup closes the running companion itself (PrepareToInstall) and starts it again at the end.
CloseApplications=no
RestartApplications=no
; Tells File Explorer about the new right-click entries.
ChangesAssociations=yes
SetupLogging=yes
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoCompany=seenixh
VersionInfoDescription={#AppName} Setup

[Dirs]
; Pairing and last status: every user of this PC uses the same link to the backup server.
Name: "{commonappdata}\ReadyDataBackupCompanion\client"; Permissions: users-modify

[InstallDelete]
; Menu handlers renamed by an earlier update because File Explorer still had them loaded (see PrepareToInstall).
Type: files; Name: "{app}\ReadyDataBackupShell.*.old"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "{#ShellDll}"; Flags: ignoreversion recursesubdirs createallsubdirs
; The Windows 11 menu handler: File Explorer may have it loaded, so it may only go away at the next restart.
; Its package is registered right after it is copied, before [Run] starts the companion (which checks for it).
Source: "{#SourceDir}\{#ShellDll}"; DestDir: "{app}"; Flags: ignoreversion uninsrestartdelete skipifsourcedoesntexist; AfterInstall: RegisterMenuPackage

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"

[Registry]
; Start next to the clock at sign-in (every user).
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#VerbKey}"; ValueData: """{app}\{#AppExe}"" --tray"; Flags: uninsdeletevalue

; Right-click on files (including program files and shortcuts)
Root: HKLM; Subkey: "Software\Classes\*\shell\{#VerbKey}"; ValueType: string; ValueName: ""; ValueData: "{#VerbText}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\*\shell\{#VerbKey}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#AppExe}"",0"
Root: HKLM; Subkey: "Software\Classes\*\shell\{#VerbKey}\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --add ""%1"""
; ... on folders
Root: HKLM; Subkey: "Software\Classes\Directory\shell\{#VerbKey}"; ValueType: string; ValueName: ""; ValueData: "{#VerbText}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\shell\{#VerbKey}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#AppExe}"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\shell\{#VerbKey}\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --add ""%1"""
; ... on the empty space inside a folder (backs up that folder)
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\{#VerbKey}"; ValueType: string; ValueName: ""; ValueData: "Back up this folder with Ready Data Backup"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\{#VerbKey}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#AppExe}"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\{#VerbKey}\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --add ""%V"""
; ... on drives (a data drive such as D:)
Root: HKLM; Subkey: "Software\Classes\Drive\shell\{#VerbKey}"; ValueType: string; ValueName: ""; ValueData: "{#VerbText}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Drive\shell\{#VerbKey}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#AppExe}"",0"
Root: HKLM; Subkey: "Software\Classes\Drive\shell\{#VerbKey}\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --add ""%1"""

[Run]
Filename: "{app}\{#AppExe}"; Description: "Open {#AppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser
; After a silent update the companion goes back next to the clock. ReadyDataBackup-Setup (the installer for both apps)
; passes /NOSTART=1 and starts it itself: from there this Setup runs elevated and would start it as administrator.
Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Flags: nowait runasoriginaluser; Check: StartInTray

[UninstallRun]
; Remove the Windows 11 menu entry (the identity package) for every user.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Get-AppxPackage -AllUsers -Name {#MenuPackageName} | Remove-AppxPackage -AllUsers"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveMenuPackage"
; Close every user's copy, then stop sharing, remove the backup account and firewall rule, and tell the server.
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AppExe}"; Flags: runhidden waituntilterminated; RunOnceId: "StopCompanion"
Filename: "{app}\{#AppExe}"; Parameters: "--cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "CompanionCleanup"

[UninstallDelete]
Type: filesandordirs; Name: "{commonappdata}\ReadyDataBackupCompanion"

[Code]
var
  DownloadPage: TDownloadWizardPage;

// The .NET 10 Desktop Runtime (x64) is installed when its shared folder has a 10.x version.
function RuntimeInstalled: Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then Result := True;
      until Result or not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('Getting the .NET Desktop Runtime',
    'Ready Data Backup Companion needs Microsoft''s .NET 10 Desktop Runtime, which is being downloaded and installed.', nil);
end;

function InstallRuntime: String;
var
  Code: Integer;
begin
  Result := '';
  try
    if WizardSilent then
      DownloadTemporaryFile('{#RuntimeUrl}', '{#RuntimeFile}', '', nil)
    else
    begin
      DownloadPage.Clear;
      DownloadPage.Add('{#RuntimeUrl}', '{#RuntimeFile}', '');
      DownloadPage.Show;
      try
        DownloadPage.Download;
        DownloadPage.SetText('Installing the .NET Desktop Runtime...', 'This takes a minute.');
        DownloadPage.ProgressBar.Style := npbstMarquee;
      except
        DownloadPage.Hide;
        RaiseException(GetExceptionMessage);
      end;
    end;
  except
    Result := 'The .NET 10 Desktop Runtime could not be downloaded (' + GetExceptionMessage + ').' + #13#10#13#10 +
      'Install ".NET Desktop Runtime 10" (x64) from https://dotnet.microsoft.com/download/dotnet/10.0, then run this setup again.';
    exit;
  end;
  try
    if not Exec(ExpandConstant('{tmp}\{#RuntimeFile}'), '/install /quiet /norestart', '', SW_SHOW, ewWaitUntilTerminated, Code) then
      Result := 'The .NET 10 Desktop Runtime installer could not be started.'
    // 3010 / 1641: installed, restart pending. 1638: a newer version is already there.
    else if (Code <> 0) and (Code <> 3010) and (Code <> 1641) and (Code <> 1638) then
      Result := 'The .NET 10 Desktop Runtime could not be installed (code ' + IntToStr(Code) + '). ' +
        'Install ".NET Desktop Runtime 10" (x64) from https://dotnet.microsoft.com/download/dotnet/10.0, then run this setup again.';
  finally
    if not WizardSilent then DownloadPage.Hide;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  OldDll: String;
begin
  Result := '';
  if not RuntimeInstalled then
  begin
    Result := InstallRuntime;
    if Result <> '' then exit;
  end;
  // Replace the running copy (every signed-in user's); it is started again at the end.
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, Code);
  // File Explorer keeps the menu handler loaded. A loaded DLL can't be replaced but can be renamed; the old copy is
  // deleted by the next update ([InstallDelete]).
  OldDll := ExpandConstant('{app}\{#ShellDll}');
  if FileExists(OldDll) and not DeleteFile(OldDll) then
    RenameFile(OldDll, ExpandConstant('{app}\ReadyDataBackupShell.') + GetDateTimeString('yyyymmddhhnnss', #0, #0) + '.old');
end;

function StartInTray: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:NOSTART|0}') <> '1');
end;

function IsWindows11: Boolean;
var
  Version: TWindowsVersion;
begin
  GetWindowsVersionEx(Version);
  Result := (Version.Major > 10) or ((Version.Major = 10) and (Version.Build >= 22000));
end;

// Windows 11 shows "Back up with Ready Data Backup" in its short right-click menu only for commands declared by an
// app package. The companion's package is unsigned, which Windows 11 accepts from an administrator (-AllowUnsigned).
// If this fails, the classic entry under "Show more options" still works.
procedure RegisterMenuPackage;
var
  Code: Integer;
  Msix, Command: String;
  Reason: AnsiString;
begin
  Msix := ExpandConstant('{app}\{#MenuPackage}');
  if not IsWindows11 or not FileExists(Msix) or not FileExists(ExpandConstant('{app}\{#ShellDll}')) then exit;
  WizardForm.StatusLabel.Caption := 'Adding "{#VerbText}" to the right-click menu...';
  // An earlier registration (same version, other folder) would otherwise be kept as it is: remove it first.
  Command := 'try { Get-AppxPackage -Name ''{#MenuPackageName}'' | Remove-AppxPackage -ErrorAction SilentlyContinue } catch { }; ' +
    'try { Add-AppxPackage -Path ''' + Msix + ''' -ExternalLocation ''' + ExpandConstant('{app}') + ''' -AllowUnsigned ' +
    '-ForceApplicationShutdown -ForceUpdateFromAnyVersion -ErrorAction Stop; exit 0 } catch { $_.Exception.Message | Out-File -Encoding utf8 ''' +
    ExpandConstant('{tmp}\menu-package.txt') + '''; exit 1 }';
  if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), '-NoProfile -ExecutionPolicy Bypass -Command "' + Command + '"',
    '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
    Log('Windows 11 menu package registered.')
  else
  begin
    Log('Windows 11 menu package not registered (code ' + IntToStr(Code) + '); the classic menu entry is still there.');
    if LoadStringFromFile(ExpandConstant('{tmp}\menu-package.txt'), Reason) then Log('Windows said: ' + Reason);
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Delta: Integer;
begin
  if CurPageID = wpFinished then
  begin
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 +
      'Next: connect this PC to the backup server. On the server, open Ready Data Backup › Settings › Companion PCs › Pair a PC, ' +
      'then enter the server''s name and the code it shows in the companion.' + #13#10#13#10 +
      'To choose what is backed up, right-click a folder, file or app in File Explorer and choose "{#VerbText}".';
    // The page was laid out for the shorter text: make room.
    Delta := WizardForm.AdjustLabelHeight(WizardForm.FinishedLabel);
    WizardForm.RunList.Top := WizardForm.RunList.Top + Delta;
  end;
end;
