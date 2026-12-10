#define InstallFolder "{localappdata}\Programs\" + PackageId
#define PayloadInventory "install-files.txt"
#define ChannelMarker "install-channel.txt"

[Setup]
AppId=UindosillDesktop
AppName={#PackageTitle}
AppVersion={#ProductVersion}
AppPublisher=Uindosill contributors
AppPublisherURL=https://github.com/jkkma/uindosill
DefaultDirName={#InstallFolder}
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupMutex=UindosillDesktopSetup
UninstallDisplayIcon={app}\{#MainExe}
SetupIconFile={#BrandIcon}
VersionInfoVersion={#NumericVersion}
VersionInfoProductName={#PackageTitle}
VersionInfoProductTextVersion={#ProductVersion}
Compression=lzma2/max
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
WizardStyle=modern

[Dirs]
; The pending inventory creates this directory before the normal [Files] processing.
Name: "{app}"; Flags: uninsalwaysuninstall

[Files]
Source: "{#PublishDir}\{#PayloadInventory}"; Flags: dontcopy
Source: "{#PublishDir}\*"; Excludes: "\{#PayloadInventory},\{#ChannelMarker}"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "{#PublishDir}\{#PayloadInventory}"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: RemoveObsoletePayload
Source: "{#PublishDir}\{#ChannelMarker}"; DestDir: "{app}"; Flags: ignoreversion

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Icons]
Name: "{userprograms}\{#PackageTitle}"; Filename: "{app}\{#MainExe}"
Name: "{userdesktop}\{#PackageTitle}"; Filename: "{app}\{#MainExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MainExe}"; WorkingDir: "{app}"; Flags: nowait; Check: RestartRequested
Filename: "{app}\{#MainExe}"; WorkingDir: "{app}"; Description: "Launch {#PackageTitle}"; Flags: nowait postinstall skipifsilent; Check: not RestartRequested

[UninstallDelete]
Type: files; Name: "{app}\install-files.pending"
Type: files; Name: "{app}\install-files.pending.tmp"

[Code]
const
  ReparsePoint = $400;
  DirectoryAttribute = $10;
  InvalidAttributes = $FFFFFFFF;

var
  IncomingFiles, OwnedFiles: TStringList;

function GetFileAttributes(const Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function MoveFileEx(const OldPath, NewPath: String; Flags: Cardinal): Boolean;
  external 'MoveFileExW@kernel32.dll stdcall';

function UnsafePath(const Path: String; ExpectDirectory: Boolean): Boolean;
var
  Attributes: Cardinal;
begin
  Attributes := GetFileAttributes(Path);
  Result := (Attributes <> InvalidAttributes) and
    (((Attributes and ReparsePoint) <> 0) or
    (((Attributes and DirectoryAttribute) <> 0) <> ExpectDirectory));
end;

function LegacyInstallExists: Boolean;
var
  LegacyPath: String;
begin
  LegacyPath := ExpandConstant('{localappdata}\UindosillDesktop');
  // A stale Add or Remove Programs entry can outlive both files and cannot run the uninstaller.
  Result := FileExists(LegacyPath + '\Update.exe') or
    FileExists(LegacyPath + '\current\{#MainExe}');
end;

function PayloadPathIsSafe(const Root, RelativePath: String): Boolean;
var
  Parts: TArrayOfString;
  Path, Part: String;
  Index: Integer;
begin
  Result := False;
  Path := Root;
  Parts := StringSplit(RelativePath, ['\'], stAll);
  for Index := 0 to GetArrayLength(Parts) - 1 do
  begin
    Part := Parts[Index];
    if (Part = '') or (Trim(Part) <> Part) or (Part[Length(Part)] = '.') or
       (Pos(':', Part) > 0) or (Pos('/', Part) > 0) or
       (Pos('*', Part) > 0) or (Pos('?', Part) > 0) then
      exit;
    Path := Path + '\' + Part;
    if UnsafePath(Path, Index < GetArrayLength(Parts) - 1) then
      exit;
  end;
  Result := True;
end;

procedure ReadInventory(const FileName, Root: String; Files: TStringList);
var
  Lines: TArrayOfString;
  Index: Integer;
begin
  if not LoadStringsFromFile(FileName, Lines) then
    RaiseException('Setup could not read ' + FileName);
  for Index := 0 to GetArrayLength(Lines) - 1 do
  begin
    if not PayloadPathIsSafe(Root, Lines[Index]) then
      RaiseException('Setup cannot use this application file path: ' + Lines[Index]);
    Files.Add(Lines[Index]);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Root, Inventory, Pending: String;
begin
  if LegacyInstallExists then
  begin
    Result := 'An older Uindosill installation is still present. Uninstall Uindosill in ' +
      'Windows Settings, choose to keep your data, then run this installer again.';
    exit;
  end;

  Root := ExpandConstant('{app}');
  if (CompareText(Root, ExpandConstant('{#InstallFolder}')) <> 0) or
     UnsafePath(ExtractFileDir(Root), True) or UnsafePath(Root, True) then
  begin
    Result := 'Uindosill must install into its standard folder: ' + ExpandConstant('{#InstallFolder}');
    exit;
  end;

  try
    IncomingFiles.Clear;
    OwnedFiles.Clear;
    Inventory := Root + '\{#PayloadInventory}';
    Pending := Root + '\install-files.pending';
    if UnsafePath(Inventory, False) or UnsafePath(Pending, False) or
       UnsafePath(Pending + '.tmp', False) then
      RaiseException('Setup cannot safely update the application file list in ' + Root);

    ExtractTemporaryFile('{#PayloadInventory}');
    ReadInventory(ExpandConstant('{tmp}\{#PayloadInventory}'), Root, IncomingFiles);
    if FileExists(Inventory) then
      ReadInventory(Inventory, Root, OwnedFiles);
    if FileExists(Pending) then
      ReadInventory(Pending, Root, OwnedFiles);
    Result := '';
  except
    Result := GetExceptionMessage;
  end;
end;

procedure SavePendingInventory;
var
  PendingFiles: TStringList;
  Lines: TArrayOfString;
  Index: Integer;
  Root, Pending: String;
begin
  // Record both payloads before writing any files. A retry can clean up after an interrupted
  // install, even when the next installer carries a different flavour.
  Root := ExpandConstant('{app}');
  Pending := Root + '\install-files.pending';
  PendingFiles := TStringList.Create;
  try
    PendingFiles.Sorted := True;
    PendingFiles.Duplicates := dupIgnore;
    PendingFiles.AddStrings(OwnedFiles);
    PendingFiles.AddStrings(IncomingFiles);
    SetArrayLength(Lines, PendingFiles.Count);
    for Index := 0 to PendingFiles.Count - 1 do
      Lines[Index] := PendingFiles[Index];
    if not ForceDirectories(Root) or
       not SaveStringsToUTF8File(Pending + '.tmp', Lines, False) or
       not MoveFileEx(Pending + '.tmp', Pending, 1) then
      RaiseException('Setup could not save the application file list in ' + Root);
  finally
    PendingFiles.Free;
  end;
end;

procedure RemoveObsoletePayload;
var
  Index: Integer;
  Root, Path, Parent: String;
begin
  Root := ExpandConstant('{app}');
  for Index := 0 to OwnedFiles.Count - 1 do
  begin
    if IncomingFiles.IndexOf(OwnedFiles[Index]) >= 0 then
      continue;
    if not PayloadPathIsSafe(Root, OwnedFiles[Index]) then
      RaiseException('Setup cannot safely remove this obsolete file: ' + OwnedFiles[Index]);
    Path := Root + '\' + OwnedFiles[Index];
    if FileExists(Path) and not DeleteFile(Path) then
      RaiseException('Close any applications using this file and run Setup again: ' + Path);
    Parent := ExtractFileDir(Path);
    while (CompareText(Parent, Root) <> 0) and RemoveDir(Parent) do
      Parent := ExtractFileDir(Parent);
  end;
end;

function InitializeSetup: Boolean;
begin
  IncomingFiles := TStringList.Create;
  IncomingFiles.Sorted := True;
  IncomingFiles.Duplicates := dupIgnore;
  OwnedFiles := TStringList.Create;
  OwnedFiles.Sorted := True;
  OwnedFiles.Duplicates := dupIgnore;
  Result := True;
end;

procedure DeinitializeSetup;
begin
  OwnedFiles.Free;
  IncomingFiles.Free;
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Step = ssInstall then
    SavePendingInventory;
  if Step = ssPostInstall then
    if not DeleteFile(ExpandConstant('{app}\install-files.pending')) then
      Log('Setup will recheck the pending inventory on the next install.');
end;

function RestartRequested: Boolean;
var
  Index: Integer;
begin
  Result := True;
  for Index := 1 to ParamCount do
    if CompareText(ParamStr(Index), '/RESTARTAPP') = 0 then
      exit;
  Result := False;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Root, App: String;
  ExitCode: Integer;
begin
  // The uninstall confirmation has already been accepted and the executable and metadata
  // are still in place. UninstallRun checks are evaluated during setup, so use the event to
  // decide from the actual uninstall mode.
  if (Step <> usUninstall) or UninstallSilent then
    exit;
  Root := ExpandConstant('{app}');
  App := Root + '\{#MainExe}';
  if FileExists(App) then
  begin
    if not Exec(App, '--uninstall-data', Root, SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) then
      Log('Could not offer Uindosill data cleanup: ' + SysErrorMessage(ExitCode))
    else if ExitCode <> 0 then
      Log('Uindosill data cleanup exited with code ' + IntToStr(ExitCode));
  end;
end;
