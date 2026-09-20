; RestaurantPos installer. Needs Inno Setup 6.3 or newer.
;
; Don't compile this by hand: run build.ps1, which publishes the app into staging\app and passes
; AppVersion and StagingDir in. Compiling directly produces a 0.0.0 setup from whatever is staged.
;
; What a fresh install does:
;   1. Copies the app to {app}\app, PostgreSQL to {app}\pgsql, and the setup scripts to {app}\setup.
;   2. install-db.ps1: creates the data folder, runs initdb, registers the RestaurantPos-DB service,
;      creates the restaurantpos database and user, and writes config\appsettings.Production.json.
;   3. post-install.ps1: migrates and seeds (the owner account comes from the wizard), registers the
;      RestaurantPos service, opens the firewall, and starts everything.
;
; What an update does:
;   1. pre-update.ps1 (before any file is touched): stops the app, takes a pg_dump into
;      backups\pre-update, stops the database. If the backup fails, setup stops and nothing changes.
;   2. Replaces {app}\app and {app}\pgsql entirely, so no stale files survive.
;   3. Same post-install steps; the migration is where schema changes are applied.

#define AppName        "RestaurantPos"
#define AppPublisher   "Quetech Solutions (Private) Limited"
#define AppExeName     "RestaurantPos.Web.exe"
#define AppPort        "5080"
#define DbPort         "5433"

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#ifndef StagingDir
  #define StagingDir "staging"
#endif

[Setup]
; Never change AppId. It is how a newer setup recognises an existing install and upgrades it
; instead of installing a second copy.
AppId={{344B3C71-595F-4B24-A7A8-6FDBF10E0A9E}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\Quetech\RestaurantPos
UsePreviousAppDir=yes
; Shows the folder page on a fresh install only; updates reuse the existing folder.
DisableDirPage=auto
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=output
OutputBaseFilename=RestaurantPos-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; The services are stopped by pre-update.ps1. Restart Manager would only add confusing prompts.
CloseApplications=no
RestartApplications=no
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\app\{#AppExeName}
SetupLogging=yes

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut for the counter screen"
Name: "startupicon"; Description: "Open RestaurantPos automatically when someone signs in to Windows"; Flags: unchecked
Name: "nosleep"; Description: "Stop this PC from sleeping (recommended: waiters lose the app while it sleeps)"

[InstallDelete]
; Updates replace these folders completely. Data never lives here, so this is always safe, and it
; is what stops a DLL or static file removed from the app lingering forever.
Type: filesandordirs; Name: "{app}\app"
Type: filesandordirs; Name: "{app}\pgsql"

[Files]
Source: "{#StagingDir}\app\*"; DestDir: "{app}\app"; Excludes: "appsettings.Development.json,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "vendor\pgsql\*"; DestDir: "{app}\pgsql"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "scripts\common.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "scripts\install-db.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "scripts\pre-update.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "scripts\post-install.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "scripts\uninstall.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "scripts\restore-dump.ps1"; DestDir: "{app}\setup"; Flags: ignoreversion
Source: "vendor\vc_redist.x64.exe"; Flags: dontcopy

[Icons]
Name: "{autoprograms}\RestaurantPos"; Filename: "{code:EdgePath}"; Parameters: "--app=http://localhost:{#AppPort}"; IconFilename: "{app}\app\{#AppExeName}"; Check: EdgeInstalled
Name: "{autodesktop}\RestaurantPos"; Filename: "{code:EdgePath}"; Parameters: "--app=http://localhost:{#AppPort}"; IconFilename: "{app}\app\{#AppExeName}"; Tasks: desktopicon; Check: EdgeInstalled
Name: "{commonstartup}\RestaurantPos"; Filename: "{code:EdgePath}"; Parameters: "--app=http://localhost:{#AppPort}"; IconFilename: "{app}\app\{#AppExeName}"; Tasks: startupicon; Check: EdgeInstalled

[Registry]
Root: HKLM64; Subkey: "Software\Quetech\RestaurantPos"; ValueType: string; ValueName: "DataDir"; ValueData: "{code:GetDataDir}"; Flags: uninsdeletekey
Root: HKLM64; Subkey: "Software\Quetech\RestaurantPos"; ValueType: string; ValueName: "Version"; ValueData: "{#AppVersion}"

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\setup\uninstall.ps1"" -AppDir ""{app}"" -DataDir ""{code:GetDataDir}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveServices"

[Run]
Filename: "{code:EdgePath}"; Parameters: "--app=http://localhost:{#AppPort}"; Description: "Open RestaurantPos now"; Flags: postinstall nowait skipifsilent runasoriginaluser; Check: CanOpenApp

[Code]
const
  ConfigRelPath = 'config\appsettings.Production.json';

var
  DataDirPage: TInputDirWizardPage;
  OwnerPage: TInputQueryWizardPage;
  DbPage: TInputQueryWizardPage;
  IsUpgrade: Boolean;
  FreshDatabase: Boolean;
  SetupSucceeded: Boolean;
  SetupProblem: String;
  UninstallDataDir: String;

{ Secrets reach the scripts and the app through the environment, never the command line:
  command lines are visible to every process on the machine and end up in setup logs. }
function SetEnvironmentVariable(lpName: String; lpValue: String): Boolean;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

{ ------------------------------------------------------------------ helpers }

function GetDataDir(Param: String): String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(DataDirPage.Values[0]));
end;

function EdgePath(Param: String): String;
begin
  Result := ExpandConstant('{commonpf32}\Microsoft\Edge\Application\msedge.exe');
end;

function EdgeInstalled: Boolean;
begin
  Result := FileExists(EdgePath(''));
end;

function CanOpenApp: Boolean;
begin
  Result := SetupSucceeded and EdgeInstalled;
end;

function ConfigExistsIn(Dir: String): Boolean;
begin
  Result := (Dir <> '') and FileExists(AddBackslash(Dir) + ConfigRelPath);
end;

function ClusterExistsIn(Dir: String): Boolean;
begin
  Result := (Dir <> '') and FileExists(AddBackslash(Dir) + 'pgdata\PG_VERSION');
end;

function RunScript(const Script, Args: String): Integer;
var
  Code: Integer;
begin
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Script + '" ' + Args,
      '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Result := Code;
end;

function ScriptArgs: String;
begin
  Result := '-AppDir "' + ExpandConstant('{app}') + '" -DataDir "' + GetDataDir('') + '"' +
            ' -AppPort {#AppPort} -DbPort {#DbPort}';
end;

function IsIn(C: Char; const S: String): Boolean;
begin
  Result := Pos(C, S) > 0;
end;

{ Mirrors ASP.NET Identity's default password rules, so a password accepted here is never
  rejected by the seeder halfway through the install. }
function OwnerPasswordProblem(const P: String): String;
var
  I: Integer;
  HasUpper, HasLower, HasDigit, HasSymbol: Boolean;
  C: Char;
begin
  HasUpper := False; HasLower := False; HasDigit := False; HasSymbol := False;

  for I := 1 to Length(P) do
  begin
    C := P[I];
    if (C >= 'A') and (C <= 'Z') then HasUpper := True
    else if (C >= 'a') and (C <= 'z') then HasLower := True
    else if (C >= '0') and (C <= '9') then HasDigit := True
    else if C <> ' ' then HasSymbol := True;
  end;

  if Length(P) < 8 then Result := 'at least 8 characters'
  else if not HasUpper then Result := 'an uppercase letter'
  else if not HasLower then Result := 'a lowercase letter'
  else if not HasDigit then Result := 'a digit'
  else if not HasSymbol then Result := 'a symbol such as ! @ # or $'
  else Result := '';
end;

function UserNameOk(const N: String): Boolean;
var
  I: Integer;
begin
  Result := Length(N) >= 3;
  for I := 1 to Length(N) do
    if not IsIn(N[I], 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@+') then
      Result := False;
end;

procedure Fail(const Msg: String);
begin
  SetupSucceeded := False;
  SetupProblem := Msg;
  Log('RestaurantPos setup problem: ' + Msg);
  if not WizardSilent then
    MsgBox(Msg, mbError, MB_OK);
end;

procedure SetSeedVariables(Clear: Boolean);
begin
  if Clear then
  begin
    SetEnvironmentVariable('Seed__Owner__UserName', '');
    SetEnvironmentVariable('Seed__Owner__Password', '');
    SetEnvironmentVariable('Seed__Restaurant__Name', '');
  end
  else
  begin
    SetEnvironmentVariable('Seed__Owner__UserName', Trim(OwnerPage.Values[1]));
    SetEnvironmentVariable('Seed__Owner__Password', OwnerPage.Values[2]);
    SetEnvironmentVariable('Seed__Restaurant__Name', Trim(OwnerPage.Values[0]));
  end;
end;

{ ------------------------------------------------------------------ wizard }

procedure InitializeWizard;
var
  Previous: String;
begin
  Previous := GetPreviousData('DataDir', '');
  IsUpgrade := ConfigExistsIn(Previous);

  DataDirPage := CreateInputDirPage(wpSelectDir,
    'Where should the restaurant''s data be kept?',
    'The database, menu images, logs and automatic backups live here.',
    'This folder is kept when RestaurantPos is updated or uninstalled. Keep it separate from the program folder.',
    False, '');
  DataDirPage.Add('');
  if Previous <> '' then
    DataDirPage.Values[0] := Previous
  else
    DataDirPage.Values[0] := ExpandConstant('{commonappdata}\Quetech\RestaurantPos');

  OwnerPage := CreateInputQueryPage(DataDirPage.ID,
    'Restaurant and owner account',
    'The owner signs in to RestaurantPos with these details.',
    'The password needs at least 8 characters with an uppercase letter, a lowercase letter, a digit and a symbol.');
  OwnerPage.Add('Restaurant name:', False);
  OwnerPage.Add('Owner username:', False);
  OwnerPage.Add('Owner password:', True);
  OwnerPage.Add('Confirm owner password:', True);
  OwnerPage.Values[0] := 'My Restaurant';
  OwnerPage.Values[1] := 'owner@localhost';

  DbPage := CreateInputQueryPage(OwnerPage.ID,
    'Database administrator password',
    'Password for the PostgreSQL "postgres" administrator account.',
    'RestaurantPos never uses this password; it gets its own account automatically. You will need it only for maintenance, so record it with Quetech''s records for this client.');
  DbPage.Add('Password:', True);
  DbPage.Add('Confirm password:', True);
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'DataDir', GetDataDir(''));
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;

  if PageID = DataDirPage.ID then
    Result := IsUpgrade
  else if (PageID = OwnerPage.ID) or (PageID = DbPage.ID) then
    { Existing data already has its owner account and database passwords. }
    Result := ConfigExistsIn(GetDataDir(''));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  DataDir, AppDir, Problem: String;
begin
  Result := True;
  Problem := '';

  if CurPageID = DataDirPage.ID then
  begin
    DataDir := Lowercase(AddBackslash(GetDataDir('')));
    AppDir := Lowercase(AddBackslash(WizardDirValue));

    if (Pos(AppDir, DataDir) = 1) or (Pos(DataDir, AppDir) = 1) then
      Problem := 'Keep the data folder separate from the program folder. The program folder is replaced on every update.'
    else if ClusterExistsIn(GetDataDir('')) and not ConfigExistsIn(GetDataDir('')) then
      Problem := 'This folder already holds a RestaurantPos database, but its settings file (' + ConfigRelPath +
                 ') is missing. Put that file back or choose an empty folder.'
    else if ConfigExistsIn(GetDataDir('')) then
      MsgBox('Existing RestaurantPos data was found in this folder. Setup will keep it and use it.', mbInformation, MB_OK);
  end
  else if CurPageID = OwnerPage.ID then
  begin
    if Trim(OwnerPage.Values[0]) = '' then
      Problem := 'Enter the restaurant name.'
    else if not UserNameOk(Trim(OwnerPage.Values[1])) then
      Problem := 'The username needs at least 3 characters and can only use letters, digits and - . _ @ +'
    else if OwnerPasswordProblem(OwnerPage.Values[2]) <> '' then
      Problem := 'The owner password needs ' + OwnerPasswordProblem(OwnerPage.Values[2]) + '.'
    else if OwnerPage.Values[2] <> OwnerPage.Values[3] then
      Problem := 'The two owner passwords do not match.';
  end
  else if CurPageID = DbPage.ID then
  begin
    if Length(DbPage.Values[0]) < 8 then
      Problem := 'Use at least 8 characters for the database administrator password.'
    else if DbPage.Values[0] <> DbPage.Values[1] then
      Problem := 'The two database passwords do not match.';
  end;

  if Problem <> '' then
  begin
    MsgBox(Problem, mbError, MB_OK);
    Result := False;
  end;
end;

{ ------------------------------------------------------------------ install }

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  FreshDatabase := not ConfigExistsIn(GetDataDir(''));

  if not IsUpgrade then
    Exit;

  { Run the new copy of the script: the installed one may be from an older version. }
  ExtractTemporaryFile('common.ps1');
  ExtractTemporaryFile('pre-update.ps1');

  Code := RunScript(ExpandConstant('{tmp}\pre-update.ps1'),
    '-AppDir "' + ExpandConstant('{app}') + '" -DataDir "' + GetDataDir('') + '" -NewVersion "{#AppVersion}"');

  if Code <> 0 then
    Result := 'Setup could not take a safety backup of the database, so nothing has been changed ' +
              'and RestaurantPos is running as before.' + #13#10#13#10 +
              'Details are in ' + GetDataDir('') + '\logs\installer.log';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  Args, LogPath, Rollback: String;
begin
  if CurStep <> ssPostInstall then
    Exit;

  SetupSucceeded := True;
  LogPath := GetDataDir('') + '\logs\installer.log';
  Args := ScriptArgs;

  WizardForm.StatusLabel.Caption := 'Installing the Microsoft Visual C++ runtime...';
  ExtractTemporaryFile('vc_redist.x64.exe');
  if not Exec(ExpandConstant('{tmp}\vc_redist.x64.exe'), '/install /quiet /norestart', '',
      SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;

  { 1638: a newer runtime is already installed. 3010: installed, reboot recommended. }
  if (Code <> 0) and (Code <> 1638) and (Code <> 3010) then
  begin
    Fail('The Microsoft Visual C++ runtime could not be installed (code ' + IntToStr(Code) +
         '). The database cannot start without it.');
    Exit;
  end;

  WizardForm.StatusLabel.Caption := 'Setting up the database...';
  if FreshDatabase then
    SetEnvironmentVariable('RP_DB_ADMIN_PASSWORD', DbPage.Values[0]);
  Code := RunScript(ExpandConstant('{app}\setup\install-db.ps1'), Args);
  SetEnvironmentVariable('RP_DB_ADMIN_PASSWORD', '');

  if Code <> 0 then
  begin
    Fail('The database could not be set up. Details are in ' + LogPath);
    Exit;
  end;

  WizardForm.StatusLabel.Caption := 'Updating the database and starting RestaurantPos...';
  if FreshDatabase then
    SetSeedVariables(False);
  if WizardIsTaskSelected('nosleep') then
    Args := Args + ' -NoSleep';
  Code := RunScript(ExpandConstant('{app}\setup\post-install.ps1'), Args);
  SetSeedVariables(True);

  Rollback := '';
  if IsUpgrade then
    Rollback := #13#10#13#10 + 'A backup taken just before this update is in ' +
                GetDataDir('') + '\backups\pre-update.';

  case Code of
    0: ;
    10: Fail('The database update failed, so RestaurantPos was not started. ' +
             'Details are in ' + LogPath + Rollback);
    11: Fail('RestaurantPos was installed but did not respond within 90 seconds. Restart the PC; ' +
             'if it still does not open, check ' + LogPath + ' and Event Viewer > Windows Logs > Application.');
  else
    Fail('Setup could not finish configuring RestaurantPos (code ' + IntToStr(Code) + '). ' +
         'Details are in ' + LogPath + Rollback);
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Addresses: AnsiString;
  Msg: String;
begin
  if CurPageID <> wpFinished then
    Exit;

  if SetupSucceeded then
  begin
    Msg := 'RestaurantPos is installed and running.' + #13#10#13#10;

    if LoadStringFromFile(GetDataDir('') + '\logs\lan-addresses.txt', Addresses) and
       (Trim(String(Addresses)) <> '') then
      Msg := Msg + 'Waiter phones and tablets on the same network open:' + #13#10 +
             Trim(String(Addresses)) + #13#10#13#10;

    Msg := Msg + 'On this PC, use the RestaurantPos shortcut.';

    if FreshDatabase then
      Msg := Msg + #13#10#13#10 + 'Owner username: ' + Trim(OwnerPage.Values[1]);
  end
  else
    Msg := 'Setup finished with a problem:' + #13#10#13#10 + SetupProblem;

  WizardForm.FinishedLabel.Caption := Msg;
end;

{ ------------------------------------------------------------------ uninstall }

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if not RegQueryStringValue(HKLM64, 'Software\Quetech\RestaurantPos', 'DataDir', UninstallDataDir) then
    UninstallDataDir := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent then
    Exit;
  if (UninstallDataDir = '') or not DirExists(UninstallDataDir) then
    Exit;

  if MsgBox('RestaurantPos has been removed. The restaurant''s data is still in:' + #13#10 +
            UninstallDataDir + #13#10#13#10 +
            'Keep it if you might reinstall: setup will find it and carry on where it left off.' + #13#10#13#10 +
            'Delete ALL restaurant data now?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    if MsgBox('This permanently deletes the database, menu images and every backup stored in that folder. ' +
              'It cannot be undone. Continue?', mbError, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(UninstallDataDir, True, True, True);
end;
