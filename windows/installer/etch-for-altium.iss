; etch for Altium: the Windows installer (Inno Setup 6).
;
; Build it with scripts/build-installer.ps1, never with ISCC by hand. The build script copies the wheel and the
; plugin zip into a private staging folder, checks the wheel's embedded plugin-zip digest and both GitHub
; attestations there, installs etch and its dependencies into a bundled Python, re-hashes the zip and only then
; runs ISCC on the checked payload.
;
; What it does on the workstation (no network access at install time):
;   1. copies etch (bundled Python + the etch wheel and its dependencies) to Program Files\etch, admin-only;
;   2. as the user who started setup (also when another admin account elevates it): the chosen MCP agent access
;      mode (etch mcp access <mode>) and the local etch config (etch setup --user-config-only);
;   3. runs `etch setup --plugin-zip <bundled zip> --no-start` elevated. etch setup keeps every protection it
;      has on the command line: the zip must match the digest built into this etch, the folders are protected
;      before anything is written, the zip is unpacked in a private folder, the runtime user is chosen as
;      etch setup chooses it (or /RUNTIMEUSER=), and no certificate is imported from a file;
;   4. as the user who started setup: etch mcp install (Claude Desktop / Claude Code), the agent skills and
;      `etch update auto on|off`: the per-user scheduled task that checks GitHub once a day for a newer etch and asks
;      before installing it (the installer itself makes no network request).
; If step 2 or 3 fails, setup rolls back and shows the reason. An upgrade copies the new Python and plugin next to
; the old ones and swaps them in only for step 2/3; a failure puts the old ones back, so the previous etch keeps working.
;
; Unattended: /ACCESS=full|restricted|read-only  /MCP=0|1  /SKILLS=0|1  /AUTOUPDATE=0|1  /RUNTIMEUSER=DOMAIN\user
; Uninstall:  /REMOVESETTINGS=1 also removes the settings (default: kept); /FORCEUNINSTALL=1 removes etch even
;             when `etch uninstall` fails (the plugin registration may stay in Altium). It always removes the MCP
;             entries that run {app}\python\python.exe and the unchanged agent skills of the account running it,
;             the update state of that account and the etch update tasks of every account.

#ifndef AppVersion
  #error Pass /DAppVersion=X.Y.Z (use scripts/build-installer.ps1)
#endif
#ifndef PayloadDir
  #error Pass /DPayloadDir=<checked payload folder> (use scripts/build-installer.ps1)
#endif

#define PluginZip "etch-plugin-" + AppVersion + ".zip"
; -I: isolated mode. No PYTHONPATH, no user site-packages, no current folder on sys.path, so nothing outside
; Program Files\etch is imported, above all not by the elevated `etch setup`.
#define EtchCli "-I -m etch_for_altium.etch_cli"
; The work root etch allows by default; the MCP entries name it as their root.
#define WorkRoot "C:\Etch"
; Arguments of every etch step (tests/test_etch_s7_installer.py reads these lines).
#define SetupArgs "setup --no-start --plugin-zip"
#define AccessArgs "mcp access"
#define UserConfigArgs "setup --user-config-only"
#define McpDesktopArgs "mcp install --client claude-desktop --yes --no-skills --root " + WorkRoot
#define McpCodeArgs 'mcp install --client claude-code --path ""%USERPROFILE%\.claude.json"" --yes --no-skills --root ' + WorkRoot
#define SkillsArgs 'skills install --dir ""%USERPROFILE%\.claude\skills""'
#define UninstallArgs "uninstall --remove-releases"
#define RemoveSettingsArg "--remove-settings"
; Uninstall, as the account that runs it: the client entries whose command is exactly {app}\python\python.exe
; (the code below appends --only-command) and the shipped skills that are still unchanged. Nothing else is touched.
#define McpRemoveDesktopArgs "mcp uninstall --client claude-desktop --yes --no-skills"
#define McpRemoveCodeArgs "mcp uninstall --client claude-code --yes --no-skills"
#define SkillsRemoveArgs "skills uninstall"
; Automatic updates (etch_update.py): the per-user task is created / deleted by etch itself, as the user.
#define AutoUpdateOnArgs "update auto on"
#define AutoUpdateOffArgs "update auto off"
#define AutoUpdateForgetArgs "update auto off --forget"
#define UpdateTaskPrefix "etch update check"

[Setup]
AppId={{6F0C9B52-3E1A-4C7D-9A8E-2B5D7E41C9A3}
AppName=etch for Altium
AppVersion={#AppVersion}
AppVerName=etch for Altium {#AppVersion}
AppPublisher=etch contributors
AppPublisherURL=https://github.com/xuio/etch-for-altium
AppSupportURL=https://github.com/xuio/etch-for-altium/issues
AppUpdatesURL=https://github.com/xuio/etch-for-altium/releases
; Per-machine, admin-only folder: the elevated etch setup runs only code from here.
PrivilegesRequired=admin
DefaultDirName={commonpf64}\etch
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputBaseFilename=etch-for-altium-setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ChangesEnvironment=yes
SetupLogging=yes
CloseApplications=no
LicenseFile=..\..\LICENSE
UninstallDisplayName=etch for Altium {#AppVersion}
UninstallDisplayIcon={app}\python\python.exe
VersionInfoVersion={#AppVersion}

[Messages]
FinishedLabel=etch is installed. Start Altium Designer (the etch plugin loads with it), then run "etch doctor" in a new terminal. Restart Claude Desktop or Claude Code to load the etch MCP server.

[Dirs]
Name: "{app}\logs"

[InstallDelete]
; Only stale staging folders of an interrupted earlier run. The current python\ and plugin\ are never deleted here:
; the new ones are staged in *.new and swapped in by ConfigureEtch, which restores the old ones if a step fails.
Type: filesandordirs; Name: "{app}\python.new"
Type: filesandordirs; Name: "{app}\plugin.new"

[UninstallDelete]
; The swapped-in folders are not in the uninstall log under their final names.
Type: filesandordirs; Name: "{app}\python"
Type: filesandordirs; Name: "{app}\plugin"
Type: filesandordirs; Name: "{app}\python.old"
Type: filesandordirs; Name: "{app}\plugin.old"
Type: filesandordirs; Name: "{app}\python.new"
Type: filesandordirs; Name: "{app}\plugin.new"
; etch setup writes its log here (not in the uninstall log), and Python leaves __pycache__ folders behind.
Type: filesandordirs; Name: "{app}\logs"
Type: dirifempty; Name: "{app}"

[Files]
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
#if FileExists(AddBackslash(SourcePath) + "..\..\NOTICE")
Source: "..\..\NOTICE"; DestDir: "{app}"; Flags: ignoreversion
#endif
Source: "etch.cmd"; DestDir: "{app}\bin"; Flags: ignoreversion
Source: "etch-mcp.cmd"; DestDir: "{app}\bin"; Flags: ignoreversion
Source: "{#PayloadDir}\installer-inputs.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadDir}\python\*"; DestDir: "{app}\python.new"; Flags: ignoreversion recursesubdirs createallsubdirs
; Last file: once it is in place, the staged folders are swapped in, the access mode is written and etch setup runs
; (a failure restores the old folders and rolls setup back).
Source: "{#PayloadDir}\plugin\{#PluginZip}"; DestDir: "{app}\plugin.new"; Flags: ignoreversion; AfterInstall: ConfigureEtch

[Registry]
Root: HKLM; Subkey: "SYSTEM\CurrentControlSet\Control\Session Manager\Environment"; ValueType: expandsz; ValueName: "Path"; ValueData: "{olddata};{app}\bin"; Check: NeedsAddPath(ExpandConstant('{app}\bin'))

[Run]
; As the user who started setup (their %APPDATA% and %USERPROFILE%), hidden; /d skips cmd AutoRun commands.
Filename: "{cmd}"; Parameters: "/d /c if exist ""%APPDATA%\Claude"" ""{app}\python\python.exe"" {#EtchCli} {#McpDesktopArgs}"; StatusMsg: "Setting up the etch MCP server for Claude Desktop..."; Flags: runasoriginaluser runhidden waituntilterminated; Check: WantMcp
Filename: "{cmd}"; Parameters: "/d /c if exist ""%USERPROFILE%\.claude.json"" ""{app}\python\python.exe"" {#EtchCli} {#McpCodeArgs}"; StatusMsg: "Setting up the etch MCP server for Claude Code..."; Flags: runasoriginaluser runhidden waituntilterminated; Check: WantMcp
Filename: "{cmd}"; Parameters: "/d /c """"{app}\python\python.exe"" {#EtchCli} {#SkillsArgs}"""; StatusMsg: "Installing the etch agent skills..."; Flags: runasoriginaluser runhidden waituntilterminated; Check: WantSkills
; `update auto on` runs from [Code] (TurnOnAutoUpdate), so a failure is logged and shown on the finish page.
Filename: "{cmd}"; Parameters: "/d /c """"{app}\python\python.exe"" {#EtchCli} {#AutoUpdateOffArgs}"""; StatusMsg: "Turning off the daily etch update check..."; Flags: runasoriginaluser runhidden waituntilterminated; Check: NoAutoUpdate

[Code]
var
  OptionsPage: TWizardPage;
  McpBox, SkillsBox, AutoUpdateBox: TNewCheckBox;
  AutoUpdateWarning: String;
  FullRadio, RestrictedRadio, ReadOnlyRadio: TNewRadioButton;

function IsValidAccess(const Mode: String): Boolean;
begin
  Result := (Mode = 'full') or (Mode = 'restricted') or (Mode = 'read-only');
end;

// /RUNTIMEUSER= goes into an elevated cmd /c line: only DOMAIN\user made of [A-Za-z0-9._$ -] (no %, ", ^, &, |).
function IsValidRuntimeUser(const Value: String): Boolean;
var I, Slash: Integer;
  C: Char;
begin
  Result := False;
  Slash := Pos('\', Value);
  if (Slash < 2) or (Slash = Length(Value)) or (Pos('\', Copy(Value, Slash + 1, Length(Value))) > 0) then Exit;
  for I := 1 to Length(Value) do begin
    C := Value[I];
    if not (((C >= 'A') and (C <= 'Z')) or ((C >= 'a') and (C <= 'z')) or ((C >= '0') and (C <= '9')) or
            (C = '.') or (C = '_') or (C = '$') or (C = ' ') or (C = '-') or (C = '\')) then Exit;
  end;
  Result := True;
end;

function AccessParam(): String;
begin
  Result := Lowercase(Trim(ExpandConstant('{param:ACCESS|}')));
end;

function RuntimeUserParam(): String;
begin
  Result := Trim(ExpandConstant('{param:RUNTIMEUSER|}'));
end;

// Default of a checkbox: the command line, else the choice of the previous install, else on.
function FlagDefault(const Name, PreviousKey: String): Boolean;
var Value: String;
begin
  Value := ExpandConstant('{param:' + Name + '|' + GetPreviousData(PreviousKey, '1') + '}');
  Result := Value <> '0';
end;

function IsAppRunning(const FileName: String): Boolean;
var Locator, Service, Found: Variant;
begin
  Result := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('', 'root\CIMV2', '', '');
    Found := Service.ExecQuery(Format('SELECT Name FROM Win32_Process WHERE Name="%s"', [FileName]));
    Result := Found.Count > 0;
  except
    Log('Could not query running processes: ' + GetExceptionMessage);
  end;
end;

function InitializeSetup(): Boolean;
var RuntimeUser: String;
begin
  Result := True;
  if (AccessParam() <> '') and not IsValidAccess(AccessParam()) then begin
    SuppressibleMsgBox('/ACCESS= must be full, restricted or read-only.', mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;
  RuntimeUser := RuntimeUserParam();
  if (RuntimeUser <> '') and not IsValidRuntimeUser(RuntimeUser) then begin
    SuppressibleMsgBox('/RUNTIMEUSER= must be DOMAIN\user (letters, digits, . _ $ - and spaces only).', mbError, MB_OK, IDOK);
    Result := False;
  end;
end;

function AddHelp(const Text: String; Top: Integer): Integer;
var Help: TNewStaticText;
begin
  Help := TNewStaticText.Create(OptionsPage);
  Help.Parent := OptionsPage.Surface;
  Help.Left := ScaleX(18);
  Help.Top := Top;
  Help.Width := OptionsPage.SurfaceWidth - ScaleX(18);
  Help.WordWrap := True;
  Help.AutoSize := True;
  Help.Caption := Text;
  Result := Help.Top + Help.Height + ScaleY(8);
end;

function AddRadio(const Caption: String; Top: Integer): TNewRadioButton;
begin
  Result := TNewRadioButton.Create(OptionsPage);
  Result.Parent := OptionsPage.Surface;
  Result.Top := Top;
  Result.Width := OptionsPage.SurfaceWidth;
  Result.Caption := Caption;
end;

function AddCheck(const Caption: String; Top: Integer): TNewCheckBox;
begin
  Result := TNewCheckBox.Create(OptionsPage);
  Result.Parent := OptionsPage.Surface;
  Result.Top := Top;
  Result.Width := OptionsPage.SurfaceWidth;
  Result.Caption := Caption;
end;

procedure InitializeWizard();
var Top: Integer; Heading: TNewStaticText; Mode: String;
begin
  OptionsPage := CreateCustomPage(wpLicense, 'AI agent options', 'What etch sets up for your AI agents, and what they may do.');
  Top := 0;
  McpBox := AddCheck('Set up etch''s MCP server for Claude Desktop / Claude Code', Top);
  McpBox.Checked := FlagDefault('MCP', 'Mcp');
  Top := AddHelp('Runs "etch mcp install" for the clients found on this PC. Restart the client afterwards.', McpBox.Top + McpBox.Height + ScaleY(2));
  SkillsBox := AddCheck('Install the etch agent skills', Top);
  SkillsBox.Checked := FlagDefault('SKILLS', 'Skills');
  Top := AddHelp('Copies the four etch skills (core, library, 3D model alignment, review) into your Claude Code skills folder.', SkillsBox.Top + SkillsBox.Height + ScaleY(2));
  AutoUpdateBox := AddCheck('Check for etch updates automatically', Top);
  AutoUpdateBox.Checked := FlagDefault('AUTOUPDATE', 'AutoUpdate');
  Top := AddHelp('Once a day etch asks GitHub whether a newer release exists and asks you before installing it; the installer is checked against its signature first. (etch update auto on|off)', AutoUpdateBox.Top + AutoUpdateBox.Height + ScaleY(2));

  Heading := TNewStaticText.Create(OptionsPage);
  Heading.Parent := OptionsPage.Surface;
  Heading.Top := Top + ScaleY(4);
  Heading.Caption := 'What AI agents may do:';
  Heading.Font.Style := [fsBold];
  Top := Heading.Top + Heading.Height + ScaleY(6);

  FullRadio := AddRadio('Full: let AI agents run every etch action, including approvals and releases', Top);
  Top := AddHelp('Approvals then guard against mistakes and stale plans, not against a prompt-injected agent. (etch mcp access full)', FullRadio.Top + FullRadio.Height + ScaleY(2));
  RestrictedRadio := AddRadio('Restricted: a person approves and releases', Top);
  Top := AddHelp('Recommended when agents read untrusted content such as vendor libraries or datasheets. (etch mcp access restricted)', RestrictedRadio.Top + RestrictedRadio.Height + ScaleY(2));
  ReadOnlyRadio := AddRadio('Read-only: agents can only read, inspect, check and render', Top);
  Top := AddHelp('Every action that changes a file, the design or Altium is refused. (etch mcp access read-only)', ReadOnlyRadio.Top + ReadOnlyRadio.Height + ScaleY(2));

  // Preselected: the command line, else the previous install's choice, else Full.
  Mode := AccessParam();
  if Mode = '' then Mode := GetPreviousData('AgentAccess', 'full');
  if Mode = 'read-only' then ReadOnlyRadio.Checked := True
  else if Mode = 'restricted' then RestrictedRadio.Checked := True
  else FullRadio.Checked := True;
end;

function AccessMode(): String;
begin
  if ReadOnlyRadio.Checked then Result := 'read-only'
  else if RestrictedRadio.Checked then Result := 'restricted'
  else Result := 'full';
end;

function WantMcp(): Boolean;
begin
  Result := McpBox.Checked;
end;

function WantSkills(): Boolean;
begin
  Result := SkillsBox.Checked;
end;

function WantAutoUpdate(): Boolean;
begin
  Result := AutoUpdateBox.Checked;
end;

function NoAutoUpdate(): Boolean;
begin
  Result := not AutoUpdateBox.Checked;
end;

// A silent upgrade without /ACCESS= keeps the mode the user has now (it may have been changed with the CLI).
function ShouldWriteAccess(): Boolean;
begin
  Result := not (WizardSilent and (AccessParam() = '') and (GetPreviousData('AgentAccess', '') <> ''));
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'AgentAccess', AccessMode());
  if McpBox.Checked then SetPreviousData(PreviousDataKey, 'Mcp', '1') else SetPreviousData(PreviousDataKey, 'Mcp', '0');
  if SkillsBox.Checked then SetPreviousData(PreviousDataKey, 'Skills', '1') else SetPreviousData(PreviousDataKey, 'Skills', '0');
  if AutoUpdateBox.Checked then SetPreviousData(PreviousDataKey, 'AutoUpdate', '1') else SetPreviousData(PreviousDataKey, 'AutoUpdate', '0');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  // /DIR= cannot move etch out of Program Files: the elevated etch setup runs only code from an admin-only folder.
  if CompareText(RemoveBackslashUnlessRoot(WizardDirValue), ExpandConstant('{commonpf64}\etch')) <> 0 then begin
    Result := 'etch installs only into ' + ExpandConstant('{commonpf64}\etch') + ' (an admin-only folder).';
    Exit;
  end;
  if IsAppRunning('X2.EXE') then
    Result := 'Altium Designer is running. Close it (File > Exit), then click Back and Next to continue.';
end;

function PythonExe(): String;
begin
  Result := ExpandConstant('{app}\python\python.exe');
end;

function LogTail(const Path: String): String;
var Lines: TArrayOfString; First, I: Integer;
begin
  Result := '';
  if not LoadStringsFromFile(Path, Lines) then Exit;
  First := GetArrayLength(Lines) - 12;
  if First < 0 then First := 0;
  for I := First to GetArrayLength(Lines) - 1 do Result := Result + Lines[I] + #13#10;
end;

procedure RunEtchSteps();
var ResultCode, I: Integer; Params, LogFile, Tail: String; Lines: TArrayOfString;
begin
  if ShouldWriteAccess() then begin
    WizardForm.StatusLabel.Caption := 'Setting what AI agents may do: ' + AccessMode() + '...';
    Params := '{#EtchCli} {#AccessArgs} ' + AccessMode();
    Log('As the original user: python ' + Params);
    if not ExecAsOriginalUser(PythonExe(), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
      RaiseException('Could not set the MCP agent access mode to ' + AccessMode() + ' (exit code ' + IntToStr(ResultCode) + '). Nothing was installed.');
  end else
    Log('Silent upgrade without /ACCESS=: the MCP agent access mode is left as it is.');

  // The local etch config goes into the profile of the user who started setup, not of the (possibly different)
  // admin account that elevated it.
  Params := '{#EtchCli} {#UserConfigArgs}';
  Log('As the original user: python ' + Params);
  if not ExecAsOriginalUser(PythonExe(), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    RaiseException('Could not write the etch config for the user who started setup (exit code ' + IntToStr(ResultCode) + '). Nothing was installed.');

  WizardForm.StatusLabel.Caption := 'Registering the etch plugin with Altium (etch setup)...';
  LogFile := ExpandConstant('{app}\logs\etch-setup.log');
  Params := '{#EtchCli} {#SetupArgs} "' + ExpandConstant('{app}\plugin\{#PluginZip}') + '"';
  if RuntimeUserParam() <> '' then Params := Params + ' --runtime-user "' + RuntimeUserParam() + '"';
  Log('Elevated: python ' + Params);
  if not Exec(ExpandConstant('{cmd}'), '/d /c ""' + PythonExe() + '" ' + Params + ' > "' + LogFile + '" 2>&1"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then begin
    Tail := LogTail(LogFile);
    if LoadStringsFromFile(LogFile, Lines) then
      for I := 0 to GetArrayLength(Lines) - 1 do Log('etch setup: ' + Lines[I]);
    RaiseException('etch setup failed (exit code ' + IntToStr(ResultCode) + '). Setup is rolled back.' + #13#10#13#10 + Tail + #13#10 +
      'If it names the runtime user, run the installer again with /RUNTIMEUSER=DOMAIN\user.');
  end;
end;

// Upgrade safety. The new Python and plugin zip are copied into {app}\python.new / plugin.new. SwapDir moves the
// current folder to *.old and the new one into place; MovedOld / MovedNew record what happened, so RestoreDir undoes
// exactly that. *.old is removed only after every step succeeded.
procedure SwapDir(const Name: String; var MovedOld, MovedNew: Boolean);
var Dir: String;
begin
  Dir := ExpandConstant('{app}\') + Name;
  if DirExists(Dir + '.old') and not DelTree(Dir + '.old', True, True, True) then
    RaiseException('Could not remove the leftover ' + Dir + '.old from an earlier upgrade. Nothing was changed.');
  if DirExists(Dir) then begin
    if not RenameFile(Dir, Dir + '.old') then
      RaiseException('Could not move ' + Dir + ' aside (is an etch process still running?). Nothing was changed.');
    MovedOld := True;
  end;
  if not RenameFile(Dir + '.new', Dir) then
    RaiseException('Could not move the new ' + Name + ' folder into place.');
  MovedNew := True;
end;

procedure RestoreDir(const Name: String; MovedOld, MovedNew: Boolean);
var Dir: String;
begin
  Dir := ExpandConstant('{app}\') + Name;
  if MovedNew and not DelTree(Dir, True, True, True) then Log('Could not remove the new ' + Dir);
  if MovedOld then begin
    if RenameFile(Dir + '.old', Dir) then Log('Restored the previous ' + Dir)
    else Log('Could not restore ' + Dir + ' from ' + Dir + '.old: reinstall etch.');
  end;
end;

procedure ConfigureEtch();
var PythonOld, PythonNew, PluginOld, PluginNew: Boolean;
begin
  PythonOld := False; PythonNew := False; PluginOld := False; PluginNew := False;
  try
    SwapDir('python', PythonOld, PythonNew);
    SwapDir('plugin', PluginOld, PluginNew);
    RunEtchSteps();
  except
    RestoreDir('plugin', PluginOld, PluginNew);
    RestoreDir('python', PythonOld, PythonNew);
    RaiseException(GetExceptionMessage);
  end;
  if DirExists(ExpandConstant('{app}\python.old')) and not DelTree(ExpandConstant('{app}\python.old'), True, True, True) then
    Log('Could not remove the previous Python (python.old); the next upgrade removes it.');
  if DirExists(ExpandConstant('{app}\plugin.old')) and not DelTree(ExpandConstant('{app}\plugin.old'), True, True, True) then
    Log('Could not remove the previous plugin (plugin.old); the next upgrade removes it.');
end;

// `etch update auto on` as the user who started setup. A failure does not roll the install back (etch works without
// the task), but it must not pass silently: setup logs it, the finish page shows it, and `etch doctor` warns.
procedure TurnOnAutoUpdate();
var ResultCode: Integer; Params: String;
begin
  WizardForm.StatusLabel.Caption := 'Turning on the daily etch update check...';
  Params := '{#EtchCli} {#AutoUpdateOnArgs}';
  Log('As the original user: python ' + Params);
  if ExecAsOriginalUser(PythonExe(), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
    Exit;
  AutoUpdateWarning := 'Warning: the daily etch update check could not be turned on (exit code ' + IntToStr(ResultCode) +
    '). Run "etch update auto on" in a terminal; "etch doctor" shows the state.';
  Log(AutoUpdateWarning);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WantAutoUpdate() then TurnOnAutoUpdate();
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and (AutoUpdateWarning <> '') then
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 + AutoUpdateWarning;
end;

function NeedsAddPath(const Dir: String): Boolean;
var Path: String;
begin
  if not RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'Path', Path) then begin
    Result := True;
    Exit;
  end;
  Result := Pos(';' + Uppercase(Dir) + ';', ';' + Uppercase(Path) + ';') = 0;
end;

procedure RemoveFromPath(const Dir: String);
var Path: String; P: Integer;
begin
  if not RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'Path', Path) then Exit;
  P := Pos(';' + Uppercase(Dir) + ';', ';' + Uppercase(Path) + ';');
  if P = 0 then Exit;
  if P = 1 then Delete(Path, 1, Length(Dir) + 1) else Delete(Path, P - 1, Length(Dir) + 1);
  RegWriteExpandStringValue(HKLM, 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'Path', Path);
end;

// etch's own uninstall runs first, while the bundled Python is still there. If it fails, nothing is removed.
function InitializeUninstall(): Boolean;
var RemoveSettings: Boolean; Params: String; ResultCode: Integer;
begin
  Result := True;
  if IsAppRunning('X2.EXE') then begin
    SuppressibleMsgBox('Altium Designer is running. Close it (File > Exit), then uninstall etch again.', mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;
  RemoveSettings := ExpandConstant('{param:REMOVESETTINGS|0}') = '1';
  if not UninstallSilent then
    RemoveSettings := MsgBox('Also remove the etch settings?' + #13#10#13#10 +
      'Yes: also delete the plugin settings (%ProgramData%\Etch\Plugin) and your etch config folder.' + #13#10 +
      'No (recommended for a reinstall): keep them.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  Params := '{#EtchCli} {#UninstallArgs}';
  if RemoveSettings then Params := Params + ' {#RemoveSettingsArg}';
  Log('Elevated: python ' + Params);
  if Exec(ExpandConstant('{app}\python\python.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then Exit;
  if ExpandConstant('{param:FORCEUNINSTALL|0}') = '1' then Exit;
  Result := (not UninstallSilent) and (MsgBox('etch could not remove its plugin from Altium (exit code ' + IntToStr(ResultCode) + ').' + #13#10 +
    'Run "etch uninstall" in an administrator terminal to see why.' + #13#10#13#10 +
    'Remove etch anyway? The plugin registration may stay in Altium.', mbError, MB_YESNO or MB_DEFBUTTON2) = IDYES);
end;

procedure RunUninstallStep(const Params: String);
var ResultCode: Integer;
begin
  Log('python ' + Params);
  if not Exec(PythonExe(), Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    Log('  failed (exit code ' + IntToStr(ResultCode) + '); left as it is');
end;

// The MCP entries would point at the deleted Python and the skills would stay. Only entries whose command is exactly
// this Python, and only skill folders that still hold the shipped SKILL.md alone, are removed; a failure never stops
// the uninstall. These are the files of the account that runs the uninstaller (usually the one that installed).
procedure RemoveClientEntries();
var OnlyCommand: String;
begin
  if not FileExists(PythonExe()) then Exit;
  OnlyCommand := ' --only-command "' + PythonExe() + '"';
  RunUninstallStep('{#EtchCli} {#McpRemoveDesktopArgs} --path "' + ExpandConstant('{userappdata}\Claude\claude_desktop_config.json') + '"' + OnlyCommand);
  RunUninstallStep('{#EtchCli} {#McpRemoveCodeArgs} --path "' + ExpandConstant('{%USERPROFILE}\.claude.json') + '"' + OnlyCommand);
  RunUninstallStep('{#EtchCli} {#SkillsRemoveArgs} --dir "' + ExpandConstant('{%USERPROFILE}\.claude\skills') + '"');
  // This account's update task, state and downloads (etch update auto off --forget).
  RunUninstallStep('{#EtchCli} {#AutoUpdateForgetArgs}');
end;

// The daily update tasks of EVERY account (each user's `etch update auto on` created one in the root folder, named
// "etch update check (<user>)"). Through the Task Scheduler COM API, elevated; a failure never stops the uninstall.
procedure RemoveUpdateTasks();
var Service, Folder, Tasks: Variant; Names: TArrayOfString; I, Count: Integer; Name: String;
begin
  try
    Service := CreateOleObject('Schedule.Service');
    Service.Connect();
    Folder := Service.GetFolder('\');
    Tasks := Folder.GetTasks(1);
    Count := 0;
    SetArrayLength(Names, Tasks.Count);
    for I := 1 to Tasks.Count do begin
      Name := Tasks.Item(I).Name;
      if Pos('{#UpdateTaskPrefix}', Name) = 1 then begin
        Names[Count] := Name;
        Count := Count + 1;
      end;
    end;
    for I := 0 to Count - 1 do begin
      Folder.DeleteTask(Names[I], 0);
      Log('Removed the scheduled task ' + Names[I]);
    end;
  except
    Log('Could not remove the etch update tasks: ' + GetExceptionMessage);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then begin
    RemoveClientEntries();
    RemoveUpdateTasks();
  end;
  if CurUninstallStep = usPostUninstall then RemoveFromPath(ExpandConstant('{app}\bin'));
end;
