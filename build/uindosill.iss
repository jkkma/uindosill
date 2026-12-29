; Setup extracts the payload into a staging folder, then swaps it into place by renaming. The
; installed copy stays usable until every new file is on disk, and a failed swap restores it.
;
; install-files.txt      the files this version owns
; install-files.pending  every file an unfinished install may own; present only until it succeeds.
;                        An uninstall writes it too, for as long as it is moving files aside
; install-staging\       the new payload before the swap
; install-backup\        the previous payload during the swap, or the installed one during an uninstall
;
; Only files named by an inventory or by this version are moved or deleted, in every folder. A Setup that
; is stopped can also leave files like is-0A1B2C3D4E.tmp. Those stay, because the name does not prove
; that Setup wrote them.
;
; scripts/check-installer-recovery.ps1 compiles this same script with IsolatedRoot, which moves it
; to a scratch folder and leaves out the shortcuts and the Windows registration.

#ifndef AppMutexName
  #error AppMutexName is required. Build with scripts/package-windows.ps1.
#endif
#ifndef PayloadBytes
  #error PayloadBytes is required. Build with scripts/package-windows.ps1.
#endif

#ifdef IsolatedRoot
  #define InstallFolder IsolatedRoot + "\app"
  #define LegacyFolder IsolatedRoot + "\legacy"
  #define UpdateDownloads IsolatedRoot + "\temp"
#else
  #define InstallFolder "{localappdata}\Programs\" + PackageId
  #define LegacyFolder "{localappdata}\" + PackageId
  #define UpdateDownloads "{%TEMP}"
#endif
#ifndef BusyWaitSeconds
  #define BusyWaitSeconds 30
#endif

#define SetupMutexName PackageId + "Setup"
#define PayloadInventory "install-files.txt"
#define PendingInventory "install-files.pending"
#define ChannelMarker "install-channel.txt"
#define StagingFolder "install-staging"
#define BackupFolder "install-backup"

[Setup]
AppId={#PackageId}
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
SetupMutex={#SetupMutexName}
SetupLogging=yes
UninstallDisplayIcon={app}\{#MainExe}
SetupIconFile={#BrandIcon}
VersionInfoVersion={#NumericVersion}
VersionInfoProductName={#PackageTitle}
VersionInfoProductTextVersion={#ProductVersion}
Compression=lzma2/max
SolidCompression=yes
; Restart Manager only knows about files Setup writes directly. SwapPayload checks the installed ones.
CloseApplications=no
RestartApplications=no
WizardStyle=modern
#ifdef IsolatedRoot
CreateUninstallRegKey=no
#endif

[Dirs]
; The pending inventory creates this directory before the normal [Files] processing.
Name: "{app}"; Flags: uninsalwaysuninstall

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}\{#StagingFolder}"; Flags: ignoreversion recursesubdirs
; Looking up this folder swaps the payload in. Setup ignores a failure in BeforeInstall, but one here
; stops the installation and rolls it back.
Source: "{#PublishDir}\{#ChannelMarker}"; DestDir: "{code:SwapPayload}"; DestName: "swapped.txt"; Flags: ignoreversion deleteafterinstall

#ifndef IsolatedRoot
[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Icons]
Name: "{userprograms}\{#PackageTitle}"; Filename: "{app}\{#MainExe}"
Name: "{userdesktop}\{#PackageTitle}"; Filename: "{app}\{#MainExe}"; Tasks: desktopicon
#endif

[Run]
Filename: "{app}\{#MainExe}"; WorkingDir: "{app}"; Flags: nowait; Check: FinishAndRestart
Filename: "{app}\{#MainExe}"; WorkingDir: "{app}"; Description: "Launch {#PackageTitle}"; Flags: nowait postinstall skipifsilent; Check: not RestartRequested

[UninstallDelete]
Type: files; Name: "{app}\{#PendingInventory}"
Type: files; Name: "{app}\{#PendingInventory}.tmp"

[Code]
const
  ReadOnlyAttribute = $1;
  DirectoryAttribute = $10;
  ReparsePoint = $400;
  InvalidAttributes = $FFFFFFFF;
  InvalidHandle = $FFFFFFFF;
  DeleteAccess = $10000;
  WriteAndDeleteAccess = $40010000;
  ShareAll = 7;
  OpenExisting = 3;
  FileNotFound = 2;
  PathNotFound = 3;
  SharingViolation = 32;
  LockViolation = 33;
  ReplaceExisting = 1;
  WriteThrough = 8;
  WarningOnTop = $50030;
  SpareBytes = 67108864;

var
  // Payload files are listed relative to the installation folder. KnownFiles adds the files that
  // the inventories on disk name to the ones this version owns.
  // AddedFiles are the new files that replaced nothing. Undoing the swap deletes only those.
  IncomingFiles, KnownFiles, AddedFiles: TStringList;
  // Started: the pending inventory is written. Swapped: the new payload is in place.
  // Finished: the install succeeded and the previous payload is no longer needed.
  Started, Swapped, Finished, HadPending: Boolean;
  Failure: String;

function GetFileAttributes(const Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function SetFileAttributes(const Path: String; Attributes: Cardinal): Boolean;
  external 'SetFileAttributesW@kernel32.dll stdcall';
function MoveFileEx(const OldPath, NewPath: String; Flags: Cardinal): Boolean;
  external 'MoveFileExW@kernel32.dll stdcall';
function CreateFile(const Path: String; Access, Share, Security, Creation, Flags, Template: Cardinal): Cardinal;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseHandle(Handle: Cardinal): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function MessageBox(Window: Cardinal; const Text, Caption: String; Flags: Cardinal): Integer;
  external 'MessageBoxW@user32.dll stdcall';

function UnsafePath(const Path: String; ExpectDirectory: Boolean): Boolean;
var
  Attributes: Cardinal;
begin
  Attributes := GetFileAttributes(Path);
  Result := (Attributes <> InvalidAttributes) and
    (((Attributes and ReparsePoint) <> 0) or
    (((Attributes and DirectoryAttribute) <> 0) <> ExpectDirectory));
end;

function FilePresent(const Path: String): Boolean;
var
  Attributes: Cardinal;
begin
  Attributes := GetFileAttributes(Path);
  Result := (Attributes <> InvalidAttributes) and ((Attributes and DirectoryAttribute) = 0);
end;

{ ---- Payload lists ---- }

#define PayloadHandle
#define PayloadLine
#sub EmitPayloadLine
  #define PayloadLine FileRead(PayloadHandle)
  #if PayloadLine != ""
  Files.Add('{#PayloadLine}');
  #endif
#endsub

procedure AddPayload(Files: TStringList);
begin
#for {PayloadHandle = FileOpen(PublishDir + "\" + PayloadInventory); PayloadHandle && !FileEof(PayloadHandle); ""} EmitPayloadLine
#expr FileClose(PayloadHandle)
end;

function NewFileList: TStringList;
begin
  Result := TStringList.Create;
  Result.Sorted := True;
  Result.Duplicates := dupIgnore;
end;

// An inventory is read from disk, so a damaged one must not name anything outside the payload.
function IsPayloadName(const RelativePath: String): Boolean;
var
  Parts: TArrayOfString;
  Part: String;
  Index, Position: Integer;
begin
  Result := False;
  if RelativePath = '' then
    exit;
  for Position := 1 to Length(RelativePath) do
    if (Ord(RelativePath[Position]) < 32) or (Pos(RelativePath[Position], ':/*?"<>|') > 0) then
      exit;
  Parts := StringSplit(RelativePath, ['\'], stAll);
  for Index := 0 to GetArrayLength(Parts) - 1 do
  begin
    Part := Parts[Index];
    if (Part = '') or (Trim(Part) <> Part) or (Part[Length(Part)] = '.') then
      exit;
  end;
  Part := Lowercase(Parts[0]);
  Result := (Part <> '{#StagingFolder}') and (Part <> '{#BackupFolder}') and
    (Pos('{#PendingInventory}', Part) <> 1) and (Pos('unins', Part) <> 1);
end;

function PathIsSafe(const Root, RelativePath: String): Boolean;
var
  Parts: TArrayOfString;
  Path: String;
  Index: Integer;
begin
  Result := False;
  if not IsPayloadName(RelativePath) then
    exit;
  Path := Root;
  Parts := StringSplit(RelativePath, ['\'], stAll);
  for Index := 0 to GetArrayLength(Parts) - 1 do
  begin
    Path := Path + '\' + Parts[Index];
    if UnsafePath(Path, Index < GetArrayLength(Parts) - 1) then
      exit;
  end;
  Result := True;
end;

procedure ReadInventory(const Root, Name: String; Files: TStringList);
var
  Lines: TArrayOfString;
  Index, Ignored: Integer;
begin
  if not FilePresent(Root + '\' + Name) then
    exit;
  if not LoadStringsFromFile(Root + '\' + Name, Lines) then
  begin
    Log('Could not read ' + Name + '. Continuing with the files this version owns.');
    exit;
  end;
  Ignored := 0;
  for Index := 0 to GetArrayLength(Lines) - 1 do
    if PathIsSafe(Root, Lines[Index]) then
      Files.Add(Lines[Index])
    else
      Ignored := Ignored + 1;
  if (Ignored > 0) or (GetArrayLength(Lines) = 0) then
    Log(Name + ' is damaged or names unsafe paths. Entries ignored: ' + IntToStr(Ignored));
end;

// An interrupted swap can leave the previous inventory in the backup.
procedure ReadKnownFiles(const Root: String);
begin
  ReadInventory(Root, '{#PayloadInventory}', KnownFiles);
  ReadInventory(Root, '{#PendingInventory}', KnownFiles);
  if not UnsafePath(Root + '\{#BackupFolder}', True) then
    ReadInventory(Root + '\{#BackupFolder}', '{#PayloadInventory}', KnownFiles);
end;

{ ---- File operations ---- }

function MoveWithRetry(const OldPath, NewPath: String): Boolean;
var
  Attempt: Integer;
begin
  Result := False;
  if not ForceDirectories(ExtractFileDir(NewPath)) then
    exit;
  for Attempt := 1 to 10 do
  begin
    Result := MoveFileEx(OldPath, NewPath, ReplaceExisting or WriteThrough);
    if Result then
      exit;
    // Virus scanners can hold a new file open for a moment.
    Sleep(200);
  end;
end;

function DeleteWithRetry(const Path: String): Boolean;
var
  Attributes: Cardinal;
  Attempt, ErrorCode: Integer;
begin
  Result := True;
  for Attempt := 1 to 10 do
  begin
    Attributes := GetFileAttributes(Path);
    if Attributes = InvalidAttributes then
    begin
      // Any other error means that Windows would not describe the file, not that it is gone.
      ErrorCode := DLLGetLastError;
      if (ErrorCode = FileNotFound) or (ErrorCode = PathNotFound) then
        exit;
    end
    else
    begin
      if (Attributes and (ReadOnlyAttribute or ReparsePoint)) = ReadOnlyAttribute then
        SetFileAttributes(Path, Attributes and not ReadOnlyAttribute);
      if DeleteFile(Path) then
        exit;
    end;
    Sleep(200);
  end;
  Result := False;
end;

procedure RemoveEmptyParents(const Root, RelativePath: String);
var
  Parent: String;
begin
  if not PathIsSafe(Root, RelativePath) then
    exit;
  Parent := ExtractFileDir(Root + '\' + RelativePath);
  while (CompareText(Parent, Root) <> 0) and RemoveDir(Parent) do
    Parent := ExtractFileDir(Parent);
end;

// Removes the known files in a folder, then the folders that leaves empty. Anything else stays.
function RemoveKnownFiles(const Folder: String): Boolean;
var
  Index: Integer;
begin
  Result := True;
  if UnsafePath(Folder, True) or not DirExists(Folder) then
    exit;
  for Index := 0 to KnownFiles.Count - 1 do
    if PathIsSafe(Folder, KnownFiles[Index]) then
    begin
      if not DeleteWithRetry(Folder + '\' + KnownFiles[Index]) then
      begin
        Log('Could not remove ' + Folder + '\' + KnownFiles[Index]);
        Result := False;
      end;
      RemoveEmptyParents(Folder, KnownFiles[Index]);
    end;
  RemoveDir(Folder);
end;

{ ---- Running copies ---- }

// Windows refuses write access to a running program or loaded library, and delete access to a file
// that another program holds open without sharing it. Either would break the swap.
function FileInUse(const Path: String): Boolean;
var
  Handle: Cardinal;
  ErrorCode: Integer;
begin
  Result := False;
  Handle := CreateFile(Path, WriteAndDeleteAccess, ShareAll, 0, OpenExisting, 0, 0);
  if Handle = InvalidHandle then
  begin
    ErrorCode := DLLGetLastError;
    Result := (ErrorCode = SharingViolation) or (ErrorCode = LockViolation);
  end
  else
    CloseHandle(Handle);
end;

function FindFileInUse(const Root: String; var Name: String): Boolean;
var
  Index: Integer;
begin
  Result := True;
  for Index := 0 to KnownFiles.Count - 1 do
  begin
    Name := KnownFiles[Index];
    if FilePresent(Root + '\' + Name) and FileInUse(Root + '\' + Name) then
      exit;
  end;
  Result := False;
end;

// Empty when nothing is using the installation.
function BusyReason(const Root: String): String;
var
  Name: String;
begin
  Result := '';
  if CheckForMutexes('{#AppMutexName}') then
    Result := '{#PackageTitle} is still running. Close it and try again.'
  else if FindFileInUse(Root, Name) then
    Result := 'An installed file is still in use. Close {#PackageTitle} and anything using this file, ' +
      'then try again: ' + Root + '\' + Name;
end;

function WaitUntilIdle(const Root: String; Seconds: Integer): String;
var
  Attempt: Integer;
begin
  Result := BusyReason(Root);
  for Attempt := 1 to Seconds * 2 do
  begin
    if Result = '' then
      exit;
    Sleep(500);
    Result := BusyReason(Root);
  end;
end;

{ ---- The swap ---- }

function InBackup(const Root, RelativePath: String): Boolean;
begin
  Result := PathIsSafe(Root + '\{#BackupFolder}', RelativePath) and
    FilePresent(Root + '\{#BackupFolder}\' + RelativePath);
end;

// Puts the previous payload back. Safe to repeat, because each file is in exactly one place.
function RestoreBackup(const Root: String): Boolean;
var
  Index, Restored: Integer;
  RelativePath: String;
begin
  Result := True;
  if UnsafePath(Root + '\{#BackupFolder}', True) then
    exit;
  Restored := 0;
  for Index := 0 to KnownFiles.Count - 1 do
  begin
    RelativePath := KnownFiles[Index];
    if not InBackup(Root, RelativePath) then
      continue;
    if PathIsSafe(Root, RelativePath) and
       MoveWithRetry(Root + '\{#BackupFolder}\' + RelativePath, Root + '\' + RelativePath) then
      Restored := Restored + 1
    else
    begin
      Log('Could not restore ' + RelativePath);
      Result := False;
    end;
  end;
  if Restored > 0 then
    Log('Previous application files restored: ' + IntToStr(Restored));
  if Result then
    RemoveKnownFiles(Root + '\{#BackupFolder}');
end;

// Marks the backup as files to put back. Without it, the next Setup or uninstall deletes them as
// leftovers.
function WritePendingInventory(const Root: String): Boolean;
var
  Lines: TArrayOfString;
  Index: Integer;
  Pending: String;
begin
  Result := False;
  Pending := Root + '\{#PendingInventory}';
  if UnsafePath(Pending, False) or UnsafePath(Pending + '.tmp', False) then
    exit;
  SetArrayLength(Lines, KnownFiles.Count);
  for Index := 0 to KnownFiles.Count - 1 do
    Lines[Index] := KnownFiles[Index];
  Result := ForceDirectories(Root) and
    SaveStringsToUTF8File(Pending + '.tmp', Lines, False) and
    MoveFileEx(Pending + '.tmp', Pending, ReplaceExisting or WriteThrough);
end;

procedure SetAside(const Root, RelativePath: String);
begin
  if not FilePresent(Root + '\' + RelativePath) then
    exit;
  if not PathIsSafe(Root + '\{#BackupFolder}', RelativePath) then
    RaiseException('A folder or link is in the way: ' + Root + '\{#BackupFolder}\' + RelativePath);
  if not MoveWithRetry(Root + '\' + RelativePath, Root + '\{#BackupFolder}\' + RelativePath) then
    RaiseException('Windows could not move this application file: ' + Root + '\' + RelativePath);
end;

procedure PlaceFile(const Root, RelativePath: String);
var
  Replaces: Boolean;
begin
  if not PathIsSafe(Root, RelativePath) then
    RaiseException('Setup cannot use this application file path: ' + RelativePath);
  if not FilePresent(Root + '\{#StagingFolder}\' + RelativePath) then
    RaiseException('Setup did not extract this file: ' + RelativePath);
  Replaces := FilePresent(Root + '\' + RelativePath);
  SetAside(Root, RelativePath);
  if not Replaces then
    AddedFiles.Add(RelativePath);
  if not MoveWithRetry(Root + '\{#StagingFolder}\' + RelativePath, Root + '\' + RelativePath) then
    RaiseException('Setup could not install this file: ' + Root + '\' + RelativePath);
end;

function PlacedLast(const RelativePath: String): Boolean;
begin
  Result := (CompareText(RelativePath, '{#MainExe}') = 0) or
    (CompareText(RelativePath, '{#PayloadInventory}') = 0) or
    (CompareText(RelativePath, '{#ChannelMarker}') = 0);
end;

// Safe to repeat. A replaced file only ever comes back from the backup, over the new one, so a second
// attempt cannot delete a file that the first one restored.
function UndoSwap(const Root: String): Boolean;
var
  Index: Integer;
  Name: String;
begin
  Result := True;
  for Index := AddedFiles.Count - 1 downto 0 do
  begin
    Name := AddedFiles[Index];
    if DeleteWithRetry(Root + '\' + Name) then
    begin
      AddedFiles.Delete(Index);
      RemoveEmptyParents(Root, Name);
    end
    else
    begin
      Log('Could not remove ' + Name);
      Result := False;
    end;
  end;
  if not RestoreBackup(Root) then
    Result := False;
end;

function WaitForSwap(const Root: String): String;
begin
  // An app that started this update may still be closing. Interactive Setup has already checked.
  if WizardSilent then
    Result := WaitUntilIdle(Root, {#BusyWaitSeconds})
  else
    Result := WaitUntilIdle(Root, 2);
  while (Result <> '') and
    (SuppressibleMsgBox(Result, mbError, MB_RETRYCANCEL, IDCANCEL) = IDRETRY) do
    Result := WaitUntilIdle(Root, 0);
end;

procedure SwapFiles(const Root: String);
var
  Index: Integer;
begin
  if not RestoreBackup(Root) then
    RaiseException('Setup could not restore the files from an interrupted install in ' + Root);
  // The executable carries the version, so it changes after the files it needs. The channel marker
  // is last because it selects future updates.
  for Index := 0 to IncomingFiles.Count - 1 do
    if not PlacedLast(IncomingFiles[Index]) then
      PlaceFile(Root, IncomingFiles[Index]);
  PlaceFile(Root, '{#MainExe}');
  for Index := 0 to KnownFiles.Count - 1 do
    if (IncomingFiles.IndexOf(KnownFiles[Index]) < 0) and PathIsSafe(Root, KnownFiles[Index]) then
      SetAside(Root, KnownFiles[Index]);
  PlaceFile(Root, '{#PayloadInventory}');
  PlaceFile(Root, '{#ChannelMarker}');
end;

function SwapPayload(Param: String): String;
var
  Root: String;
begin
  Result := ExpandConstant('{tmp}');
  if Swapped or not Started then
    exit;
  Root := ExpandConstant('{app}');
  WizardForm.StatusLabel.Caption := 'Replacing the application files...';
  Failure := WaitForSwap(Root);
  if Failure = '' then
  try
    SwapFiles(Root);
    Swapped := True;
    Log('The new application files are in place.');
  except
    Failure := GetExceptionMessage;
    UndoSwap(Root);
    SuppressibleMsgBox(Failure, mbCriticalError, MB_OK, IDOK);
  end;
  if not Swapped then
  begin
    Log('The application files were not replaced: ' + Failure);
    Abort;
  end;
end;

{ ---- Setup ---- }

function LegacyInstallExists: Boolean;
var
  LegacyPath: String;
begin
  LegacyPath := ExpandConstant('{#LegacyFolder}');
  // Uninstalling the old version can leave either its updater or its Windows Settings entry behind.
  // Neither is an installation without the other.
  Result := FileExists(LegacyPath + '\current\{#MainExe}') or
    (FileExists(LegacyPath + '\Update.exe') and
    RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#PackageId}'));
end;

procedure RequireDiskSpace(const Root: String);
var
  Folder: String;
  Free, Total, Needed: Int64;
begin
  Folder := Root;
  while not DirExists(Folder) and (ExtractFileDir(Folder) <> Folder) do
    Folder := ExtractFileDir(Folder);
  if not GetSpaceOnDisk64(Folder, Free, Total) then
  begin
    Log('Could not read the free disk space for ' + Folder);
    exit;
  end;
  Needed := StrToInt64('{#PayloadBytes}') + SpareBytes;
  Log('Free disk space: ' + IntToStr(Free) + ' bytes. Needed: ' + IntToStr(Needed) + ' bytes.');
  if Free < Needed then
    RaiseException('Setup needs ' + IntToStr(Needed div 1048576) + ' MB of free disk space for ' + Root +
      ', and ' + IntToStr(Free div 1048576) + ' MB is available. Free some space and run Setup again.');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Root, Busy: String;
  Index: Integer;
begin
  if LegacyInstallExists then
  begin
    Failure := 'An older Uindosill installation is still present. Uninstall Uindosill in ' +
      'Windows Settings, choose to keep your data, then run this installer again.';
    Result := Failure;
    exit;
  end;

  Root := ExpandConstant('{app}');
  if (CompareText(Root, ExpandConstant('{#InstallFolder}')) <> 0) or
     UnsafePath(ExtractFileDir(Root), True) or UnsafePath(Root, True) then
  begin
    Failure := 'Uindosill must install into its standard folder: ' + ExpandConstant('{#InstallFolder}');
    Result := Failure;
    exit;
  end;

  try
    Failure := '';
    IncomingFiles.Clear;
    KnownFiles.Clear;
    AddPayload(IncomingFiles);
    if UnsafePath(Root + '\{#PendingInventory}', False) or
       UnsafePath(Root + '\{#PendingInventory}.tmp', False) or
       UnsafePath(Root + '\{#StagingFolder}', True) or UnsafePath(Root + '\{#BackupFolder}', True) then
      RaiseException('Setup cannot safely update the application files in ' + Root);
    for Index := 0 to IncomingFiles.Count - 1 do
      if not PathIsSafe(Root, IncomingFiles[Index]) or
         not PathIsSafe(Root + '\{#StagingFolder}', IncomingFiles[Index]) or
         not PathIsSafe(Root + '\{#BackupFolder}', IncomingFiles[Index]) then
        RaiseException('A folder or link in ' + Root + ' blocks this application file: ' + IncomingFiles[Index]);

    HadPending := FilePresent(Root + '\{#PendingInventory}');
    KnownFiles.AddStrings(IncomingFiles);
    ReadKnownFiles(Root);
    if not WizardSilent then
    begin
      Busy := BusyReason(Root);
      while Busy <> '' do
      begin
        if SuppressibleMsgBox(Busy, mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
          RaiseException('Close {#PackageTitle}, then run Setup again.');
        Busy := BusyReason(Root);
      end;
    end;

    // A backup beside a pending inventory is an interrupted swap, and SwapPayload restores it.
    // Without one, the install had finished and the backup is only left over. It has to go before
    // this install writes its own pending inventory, or a retry would restore those old files.
    if not HadPending and not RemoveKnownFiles(Root + '\{#BackupFolder}') then
      RaiseException('Files from an earlier update are still in use. Restart Windows, then run Setup again.');
    if not RemoveKnownFiles(Root + '\{#StagingFolder}') then
      RaiseException('Setup could not clear the files from an earlier attempt: ' + Root + '\{#StagingFolder}');
    RequireDiskSpace(Root);
  except
    Failure := GetExceptionMessage;
  end;
  Result := Failure;
end;

procedure SavePendingInventory;
var
  Root: String;
begin
  // Record both payloads first. A retry then knows every file this install may have added, even
  // when the next installer carries a different flavour.
  Root := ExpandConstant('{app}');
  if not WritePendingInventory(Root) then
  begin
    Failure := 'Setup could not save the application file list in ' + Root;
    RaiseException(Failure);
  end;
  Started := True;
end;

// Runs once Setup has finished its own work, and before it can open the application.
procedure FinishInstall;
var
  Index: Integer;
  Root: String;
begin
  if Finished or not Swapped then
    exit;
  Finished := True;
  Root := ExpandConstant('{app}');
  for Index := 0 to KnownFiles.Count - 1 do
    if IncomingFiles.IndexOf(KnownFiles[Index]) < 0 then
      RemoveEmptyParents(Root, KnownFiles[Index]);
  RemoveKnownFiles(Root + '\{#StagingFolder}');
  // Keep the backup if the pending inventory cannot go: together they describe a repeatable swap.
  if not DeleteWithRetry(Root + '\{#PendingInventory}') then
    Log('The pending inventory is still present. The next install will repeat this one.')
  else if not RemoveKnownFiles(Root + '\{#BackupFolder}') then
    Log('Some replaced files could not be removed. The next install or uninstall removes them.');
end;

procedure RecoverFromFailure(const Root: String);
var
  Restored: Boolean;
begin
  Restored := UndoSwap(Root);
  RemoveKnownFiles(Root + '\{#StagingFolder}');
  // An interrupted install that preceded this one still needs its inventory.
  DeleteWithRetry(Root + '\{#PendingInventory}.tmp');
  if Restored and not HadPending then
    DeleteWithRetry(Root + '\{#PendingInventory}');
  if Restored then
    Log('The previous application files are unchanged.')
  else
    Log('The previous application files could not be fully restored. Run Setup again to repair them.');
  RemoveDir(Root);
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

// Setup starts its [Run] entries before the ssPostInstall step, so the install has to finish here for
// the application to find it complete.
function FinishAndRestart: Boolean;
begin
  FinishInstall;
  Result := RestartRequested;
end;

function CallerReadsLog: Boolean;
var
  Index: Integer;
begin
  Result := True;
  for Index := 1 to ParamCount do
    if Pos('/LOG=', Uppercase(ParamStr(Index))) = 1 then
      exit;
  Result := False;
end;

// An in-app update has closed the application and suppressed Setup's own messages. Without this, a
// failed update looks like an application that vanished.
procedure ReportFailedUpdate(const Root: String);
var
  Message: String;
  Reopened: Boolean;
  ExitCode: Integer;
begin
  // UpdateAttemptStore.cs looks for these sentences in the log, so they are written before the
  // application can start.
  Message := '{#PackageTitle} was not updated.';
  if Failure <> '' then
    Message := Message + #13#10#13#10 + Failure;
  if FilePresent(Root + '\{#PendingInventory}') then
    Message := Message + #13#10#13#10 + 'The installed copy needs repair. Download the installer and run it again.'
  else if FilePresent(Root + '\{#MainExe}') then
    Message := Message + #13#10#13#10 + 'Your installed version is unchanged.';
  Log(Message);
  if CheckForMutexes('{#AppMutexName}') then
    exit;
  Reopened := FilePresent(Root + '\{#MainExe}') and
    Exec(Root + '\{#MainExe}', '', Root, SW_SHOWNORMAL, ewNoWait, ExitCode);
  if Reopened then
    Log('Reopened {#PackageTitle}.');
  // An application that names the log reads it and reports the failure itself.
  if not (Reopened and CallerReadsLog) then
    MessageBox(0, Message + #13#10#13#10 + 'Setup log: ' + ExpandConstant('{log}'),
      '{#PackageTitle} update', WarningOnTop);
end;

function InitializeSetup: Boolean;
begin
  IncomingFiles := NewFileList;
  KnownFiles := NewFileList;
  AddedFiles := NewFileList;
  Result := True;
end;

procedure DeinitializeSetup;
var
  Root: String;
begin
  Root := ExpandConstant('{#InstallFolder}');
  if not Finished then
  begin
    if Started then
      RecoverFromFailure(Root);
    if RestartRequested then
      ReportFailedUpdate(Root);
  end;
  AddedFiles.Free;
  KnownFiles.Free;
  IncomingFiles.Free;
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Step = ssInstall then
    SavePendingInventory;
  if Step = ssPostInstall then
    FinishInstall;
end;

{ ---- Uninstall ---- }

function FindProtectedFile(const Root: String; var Name: String): Boolean;
var
  Handle: Cardinal;
  Index: Integer;
begin
  Result := True;
  for Index := 0 to KnownFiles.Count - 1 do
  begin
    Name := KnownFiles[Index];
    if PathIsSafe(Root, Name) and FilePresent(Root + '\' + Name) then
    begin
      Handle := CreateFile(Root + '\' + Name, DeleteAccess, ShareAll, 0, OpenExisting, 0, 0);
      if Handle = InvalidHandle then
        exit;
      CloseHandle(Handle);
    end;
  end;
  Result := False;
end;

// Aborting here leaves the uninstaller, its Windows Settings entry and every file in place.
procedure RequireIdleForUninstall(const Root: String);
var
  Name, Reason: String;
begin
  repeat
    if CheckForMutexes('{#SetupMutexName}') then
      Reason := '{#PackageTitle} Setup is still running. Let it finish and try again.'
    else if UninstallSilent then
      Reason := WaitUntilIdle(Root, {#BusyWaitSeconds} div 3)
    else
      Reason := WaitUntilIdle(Root, 2);
    if (Reason = '') and FindProtectedFile(Root, Name) then
      Reason := 'Windows does not allow this file to be removed: ' + Root + '\' + Name;
    if Reason = '' then
      exit;
    Log('Uninstall stopped: ' + Reason);
  until SuppressibleMsgBox(Reason, mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY;
  Abort;
end;

procedure OfferDataCleanup(const Root: String);
var
  ExitCode: Integer;
begin
  if not FileExists(Root + '\{#MainExe}') then
    exit;
  if not Exec(Root + '\{#MainExe}', '--uninstall-data', Root, SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) then
    Log('Could not offer Uindosill data cleanup: ' + SysErrorMessage(ExitCode))
  else if ExitCode <> 0 then
    Log('Uindosill data cleanup exited with code ' + IntToStr(ExitCode));
end;

// Moves every file aside before it deletes any. If Windows refuses one, the rest go back, and the
// application and its uninstaller both still work.
procedure RemovePayload(const Root: String);
var
  Index: Integer;
  Ready: Boolean;
begin
  Failure := '';
  try
    if HadPending then
      Ready := RestoreBackup(Root)
    else
      Ready := RemoveKnownFiles(Root + '\{#BackupFolder}');
    if not Ready then
      RaiseException('Files from an earlier update are still in use. Restart Windows, then try again.');
    // RestoreBackup does not follow a link, so files moved through one would not come back.
    if UnsafePath(Root + '\{#BackupFolder}', True) then
      RaiseException('A folder or link is in the way: ' + Root + '\{#BackupFolder}');
    // Nothing moves without an inventory, because the next Setup would delete the backup as a leftover.
    // An earlier one still serves: a failed write does not touch it.
    if not WritePendingInventory(Root) and not HadPending then
      RaiseException('Windows could not save the list of files to remove: ' + Root + '\{#PendingInventory}. ' +
        'Free some disk space or remove what is in the way, then try again.');
    for Index := 0 to KnownFiles.Count - 1 do
      if PathIsSafe(Root, KnownFiles[Index]) then
        SetAside(Root, KnownFiles[Index]);
    // The backup goes only once nothing marks it as files to put back.
    if not DeleteWithRetry(Root + '\{#PendingInventory}') then
      RaiseException('Windows could not remove the list of files to put back: ' + Root + '\{#PendingInventory}');
  except
    Failure := GetExceptionMessage;
    if RestoreBackup(Root) and not HadPending then
      DeleteWithRetry(Root + '\{#PendingInventory}');
    DeleteWithRetry(Root + '\{#PendingInventory}.tmp');
  end;
  if Failure <> '' then
  begin
    Log('Uninstall stopped: ' + Failure);
    SuppressibleMsgBox(Failure, mbError, MB_OK, IDOK);
    Abort;
  end;

  // The uninstall log names the staged copies of these files, not the installed ones.
  RemoveKnownFiles(Root + '\{#StagingFolder}');
  if not RemoveKnownFiles(Root + '\{#BackupFolder}') then
    SuppressibleMsgBox('Some {#PackageTitle} files could not be removed. You can delete this folder: ' + Root,
      mbInformation, MB_OK, IDOK);
  // Every file has gone from here, so this only clears empty folders.
  RemoveKnownFiles(Root);
end;

// The updater keeps the installer it ran in its own temporary folder until a later launch.
procedure RemoveUpdateDownloads;
var
  Found: TFindRec;
  Folder: String;
begin
  Folder := ExpandConstant('{#UpdateDownloads}');
  if not FindFirst(Folder + '\{#PackageId}-update-*', Found) then
    exit;
  try
    repeat
      if (Found.Attributes and (DirectoryAttribute or ReparsePoint)) = DirectoryAttribute then
      begin
        DeleteFile(Folder + '\' + Found.Name + '\Setup.exe');
        RemoveDir(Folder + '\' + Found.Name);
      end;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Root: String;
begin
  Root := ExpandConstant('{app}');
  if Step = usAppMutexCheck then
  begin
    HadPending := FilePresent(Root + '\{#PendingInventory}');
    KnownFiles := NewFileList;
    AddPayload(KnownFiles);
    ReadKnownFiles(Root);
    RequireIdleForUninstall(Root);
  end;
  if Step = usUninstall then
  begin
    // The confirmation has been accepted, and the application can still ask about its data.
    if not UninstallSilent then
    begin
      OfferDataCleanup(Root);
      RequireIdleForUninstall(Root);
    end;
    RemovePayload(Root);
  end;
  if Step = usPostUninstall then
    RemoveUpdateDownloads;
end;
