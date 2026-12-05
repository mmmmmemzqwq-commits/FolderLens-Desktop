; FolderLens: same published Windows x64 payload in the installer and portable ZIP.
#ifndef PayloadDir
  #error PayloadDir is required
#endif
#define VersionSemver "4.2.7-preview.6"
#define VersionNumeric "4.2.7.6"
#define ProfileFolder "FolderLens-Desktop-Pilot6-P2-02"

[Setup]
#ifdef FolderLensFixtureDir
AppId={{2D5529CA-F993-41C2-8360-2D727B8263DF}
AppName=FolderLens isolated installer fixture
DefaultDirName={#FolderLensFixtureDir}
CreateUninstallRegKey=no
UsePreviousAppDir=no
DisableDirPage=yes
UsePreviousPrivileges=no
#else
AppId={{CEA0BA75-2509-4C93-A52C-69AB1A83C289}
AppName=FolderLens
DefaultDirName={autopf}\FolderLens
PrivilegesRequiredOverridesAllowed=commandline dialog
UsePreviousAppDir=yes
DisableDirPage=no
AppendDefaultDirName=yes
UsePreviousPrivileges=no
UninstallDisplayName=FolderLens
UninstallDisplayIcon={app}\FolderLens.exe,0
#endif
AppVersion={#VersionSemver}
AppVerName=FolderLens {#VersionSemver}
AppPublisher=FolderLens
DefaultGroupName=FolderLens
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
AllowUNCPath=no
AllowNetworkDrive=no
RedirectionGuard=yes
WizardStyle=modern
SetupIconFile=..\src\FolderLens\Assets\FolderLens.ico
OutputBaseFilename=FolderLens-Desktop-Pilot6-P2-02-Setup
Compression=lzma2
SolidCompression=yes
Uninstallable=yes
CloseApplications=no
RestartApplications=no
VersionInfoVersion={#VersionNumeric}
VersionInfoProductVersion={#VersionNumeric}
VersionInfoProductTextVersion={#VersionSemver}
VersionInfoCompany=FolderLens
VersionInfoDescription=FolderLens Desktop Setup

[Messages]
; Inno displays these in the install-mode choice before requesting any elevation.
PrivilegesRequiredOverrideTitle=FolderLens 安装方式
PrivilegesRequiredOverrideInstruction=选择安装范围
PrivilegesRequiredOverrideText1=仅为当前用户安装（默认）：无需管理员权限。无法使用普通权限采集时，只能查看各软件的 TCP 连接数。%n%n为所有用户安装：默认装到 Program Files，需管理员批准。也可选受管理员保护的其他目录。实时网速需手动启用并确认，取决于 Windows 和安装环境。
PrivilegesRequiredOverrideText2=仅为当前用户安装（默认）：无需管理员权限。无法使用普通权限采集时，只能查看各软件的 TCP 连接数。%n%n为所有用户安装：默认装到 Program Files，需管理员批准。也可选受管理员保护的其他目录。实时网速需手动启用并确认，取决于 Windows 和安装环境。
PrivilegesRequiredOverrideAllUsers=为所有用户安装（推荐：如需软件实时网速）
PrivilegesRequiredOverrideAllUsersRecommended=为所有用户安装（推荐：如需软件实时网速）
PrivilegesRequiredOverrideCurrentUser=仅为当前用户安装
PrivilegesRequiredOverrideCurrentUserRecommended=仅为当前用户安装（默认）

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

#ifndef FolderLensFixtureDir
[Tasks]
Name: desktopicon; Description: "创建桌面快捷方式"; Flags: unchecked

[Icons]
Name: "{group}\FolderLens"; Filename: "{app}\FolderLens.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\FolderLens"; Filename: "{app}\FolderLens.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\FolderLens.exe"; Description: "安装完成后立即启动 FolderLens"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: CanRunFolderLens
#endif

[Code]
const
  UnavailableAttributes = $FFFFFFFF;
  ReparseAttribute = $400;
  DirectoryAttribute = $10;
  DriveFixed = 3;
  ProfilePrefix = 'FolderLens-Desktop-Pilot6';

type
  TAcePrefix = record
    Kind, Flags: Byte;
    Size: Word;
    Mask: Cardinal;
  end;
  TAclSize = record
    AceCount, BytesInUse, BytesFree: Cardinal;
  end;

var
  ReviewData: Boolean;
  ConfirmedMachineDirectory: String;

function ReadFileAttributes(FileName: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function GetDriveType(Root: String): Cardinal;
  external 'GetDriveTypeW@kernel32.dll stdcall';

function ReadDriveDevice(DeviceName, Destination: String; Capacity: Cardinal): Cardinal;
  external 'QueryDosDeviceW@kernel32.dll stdcall';

function ReadLongPath(Path, Destination: String; Capacity: Cardinal): Cardinal;
  external 'GetLongPathNameW@kernel32.dll stdcall';

function ReadFileSecurity(Path: String; Kind, Info: Cardinal;
  var Owner: Cardinal; var Group: Cardinal; var Dacl: Cardinal;
  var Sacl: Cardinal; var Descriptor: Cardinal): Cardinal;
  external 'GetNamedSecurityInfoW@advapi32.dll stdcall';

function ReadAclSize(Dacl: Cardinal; var Info: TAclSize; Size, InfoKind: Cardinal): Boolean;
  external 'GetAclInformation@advapi32.dll stdcall';

function ReadAclEntry(Dacl: Cardinal; Index: Cardinal; var Ace: Cardinal): Boolean;
  external 'GetAce@advapi32.dll stdcall';

procedure CopyAcePrefix(var Value: TAcePrefix; Source, Size: Cardinal);
  external 'RtlMoveMemory@kernel32.dll stdcall';

function SidToText(Sid: Cardinal; var Text: Cardinal): Boolean;
  external 'ConvertSidToStringSidW@advapi32.dll stdcall';

function CopyWideString(Buffer: String; Source: Cardinal; Capacity: Integer): Cardinal;
  external 'lstrcpynW@kernel32.dll stdcall';

function FreeLocal(Ptr: Cardinal): Cardinal;
  external 'LocalFree@kernel32.dll stdcall';

function MachineSid(Sid: Cardinal; AllowCreator: Boolean): Boolean;
var
  Raw: Cardinal;
  Text: String;
  N: Integer;
begin
  Result := False;
  if (Sid = 0) or not SidToText(Sid, Raw) then
    Exit;
  try
    SetLength(Text, 192);
    if CopyWideString(Text, Raw, Length(Text)) = 0 then
      Exit;
    N := Pos(#0, Text);
    if N <= 1 then
      Exit;
    Text := Copy(Text, 1, N - 1);
    Result := (Text = 'S-1-5-18') or (Text = 'S-1-5-32-544') or
      (Text = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464') or
      (AllowCreator and (Text = 'S-1-3-0'));
  finally
    FreeLocal(Raw);
  end;
end;

function MachineProtected(Path: String; AncestorOnly: Boolean): Boolean;
var
  Owner, Group, Dacl, Sacl, Descriptor, Ace: Cardinal;
  Info: TAclSize;
  Prefix: TAcePrefix;
  Mask: Cardinal;
  I: Integer;
begin
  Result := False;
  if ReadFileSecurity(Path, 1, 5, Owner, Group, Dacl, Sacl, Descriptor) <> 0 then
    Exit;
  try
    if not MachineSid(Owner, False) or (Dacl = 0) or not ReadAclSize(Dacl, Info, 12, 2) or
      (Info.AceCount > 256) then
      Exit;
    { Ancestors may permit creating unrelated siblings, but not replacing a child.
      The installation parent/leaf and existing payload must also disallow adding or
      writing content, including inherited grants. }
    if AncestorOnly then Mask := $000D0040 else Mask := $500D0156;
    for I := 0 to Integer(Info.AceCount) - 1 do begin
      if not ReadAclEntry(Dacl, I, Ace) then
        Exit;
      CopyAcePrefix(Prefix, Ace, 8);
      if Prefix.Kind > 1 then
        Exit; { Unrecognized special access rule: do not assume safety. }
      if (Prefix.Kind = 0) and ((Prefix.Mask and (Mask or $50000000)) <> 0) and
        (not AncestorOnly or ((Prefix.Flags and $08) = 0)) and
        not MachineSid(Ace + 8, True) then
        Exit;
    end;
    Result := True;
  finally
    FreeLocal(Descriptor);
  end;
end;

function RedirectionGuardAllowed(): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/NOREDIRECTIONGUARD') = 0 then
      Exit;
  Result := True;
end;

function SafeDirectoryChain(Path: String): Boolean;
var
  Attr: LongWord;
  Parent: String;
  ErrorCode: Integer;
begin
  Result := False;
  if (Length(Path) < 3) or (Length(Path) > 245) or (Path[2] <> ':') or (Path[3] <> '\') then
    Exit;
  if Length(Path) > 3 then begin
    Parent := ExtractFileDir(Path);
    if (Parent = Path) or not SafeDirectoryChain(Parent) then
      Exit;
  end;
  Attr := ReadFileAttributes(Path);
  if Attr = UnavailableAttributes then begin
    ErrorCode := DLLGetLastError();
    Result := (Length(Path) > 3) and ((ErrorCode = 2) or (ErrorCode = 3));
  end
  else
    Result := ((Attr and ReparseAttribute) = 0) and ((Attr and DirectoryAttribute) <> 0);
end;

function SafeExistingTree(Path: String; Depth: Integer; var Budget: Integer; RequireMachineAcl: Boolean): Boolean;
var
  FindRec: TFindRec;
  Attributes: LongWord;
  ErrorCode: Integer;
begin
  Result := False;
  if (Depth > 16) or (Budget <= 0) then
    Exit;
  Attributes := ReadFileAttributes(Path);
  if Attributes = UnavailableAttributes then begin
    ErrorCode := DLLGetLastError();
    Result := (ErrorCode = 2) or (ErrorCode = 3);
    Exit;
  end;
  if ((Attributes and ReparseAttribute) <> 0) or ((Attributes and DirectoryAttribute) = 0) then
    Exit;
  if RequireMachineAcl and not MachineProtected(Path, False) then
    Exit;
  if not FindFirst(AddBackslash(Path) + '*', FindRec) then
    Exit;
  try
    repeat
      if (FindRec.Name <> '.') and (FindRec.Name <> '..') then begin
        Budget := Budget - 1;
        if (Budget < 0) or ((FindRec.Attributes and ReparseAttribute) <> 0) then
          Exit;
        if (FindRec.Attributes and DirectoryAttribute) <> 0 then begin
          if not SafeExistingTree(AddBackslash(Path) + FindRec.Name, Depth + 1, Budget, RequireMachineAcl) then
            Exit;
        end
        else if RequireMachineAcl and not MachineProtected(AddBackslash(Path) + FindRec.Name, False) then
          Exit;
      end;
    until not FindNext(FindRec);
    Result := True;
  finally
    FindClose(FindRec);
  end;
end;

function SafeProgramDirectory(Path: String): Boolean;
var
  Budget: Integer;
begin
  Budget := 4096;
  Path := RemoveBackslashUnlessRoot(Path);
  Result := SafeDirectoryChain(Path) and SafeExistingTree(Path, 0, Budget, False);
end;

function SafeMachineInstallDirectory(Path: String): Boolean;
var
  Parent: String;
  Budget: Integer;
begin
  Result := False;
  Parent := Path;
  while (Length(Parent) > 3) and (ReadFileAttributes(Parent) = UnavailableAttributes) do
    Parent := ExtractFileDir(Parent);
  if not MachineProtected(Parent, False) then
    Exit;
  while Length(Parent) > 3 do begin
    Parent := ExtractFileDir(Parent);
    if not MachineProtected(Parent, True) then
      Exit;
  end;
  Budget := 4096;
  Result := SafeExistingTree(Path, 0, Budget, True);
end;

function PhysicalDrive(Drive: String): String;
var
  Buffer, Suffix: String;
  I: Integer;
begin
  Result := '';
  if (Length(Drive) <> 2) or (GetDriveType(Drive + '\') <> DriveFixed) then
    Exit;
  SetLength(Buffer, 1024);
  if ReadDriveDevice(Drive, Buffer, Length(Buffer)) = 0 then
    Exit;
  Buffer := Copy(Buffer, 1, Pos(#0, Buffer) - 1);
  { SUBST, network mappings and device aliases are not volume roots. }
  if not PathStartsWith(Buffer, '\Device\HarddiskVolume', True) then
    Exit;
  Suffix := Copy(Buffer, Length('\Device\HarddiskVolume') + 1, Length(Buffer));
  if Suffix = '' then
    Exit;
  for I := 1 to Length(Suffix) do
    if (Suffix[I] < '0') or (Suffix[I] > '9') then
      Exit;
  Result := Buffer;
end;

function CanonicalDirectory(Path: String): String;
var
  Existing, Suffix, Buffer, Device: String;
  N: Cardinal;
begin
  Result := '';
  Path := RemoveBackslashUnlessRoot(Path);
  Device := PhysicalDrive(Copy(Path, 1, 2));
  if Device = '' then
    Exit;
  Existing := Path;
  while (Length(Existing) > 3) and (ReadFileAttributes(Existing) = UnavailableAttributes) do
    Existing := ExtractFileDir(Existing);
  Suffix := Copy(Path, Length(Existing) + 1, Length(Path));
  SetLength(Buffer, 1024);
  N := ReadLongPath(Existing, Buffer, Length(Buffer));
  if (N < 3) or (N >= Length(Buffer)) then
    Exit;
  { Resolve 8.3 names, including the parent of a not-yet-existing leaf. Compare by volume
    device as well, so a second drive letter for the same volume is not an escape. }
  Result := Device + Copy(Buffer, 3, N - 2) + Suffix;
end;

function IsSameOrBelow(Path, Root: String): Boolean;
begin
  Result := (Root <> '') and ((CompareText(Path, Root) = 0) or
    PathStartsWith(Path, AddBackslash(Root), True));
end;

function IsDataDirectoryName(const Path: String): Boolean;
var
  Parts: TArrayOfString;
  I: Integer;
begin
  Result := True;
  Parts := StringSplit(Path, ['\'], stAll);
  for I := 0 to GetArrayLength(Parts) - 1 do
    if PathStartsWith(Parts[I], ProfilePrefix, True) or (CompareText(Parts[I], '{#ProfileFolder}') = 0) then
      Exit;
  Result := False;
end;

function IsEmptyOrProgramDirectory(Path: String): Boolean;
var
  Item: TFindRec;
  Attr: Cardinal;
begin
  Attr := ReadFileAttributes(Path);
  if Attr = UnavailableAttributes then begin
    Result := (DLLGetLastError() = 2) or (DLLGetLastError() = 3);
    Exit;
  end;
  Attr := ReadFileAttributes(AddBackslash(Path) + 'FolderLens.exe');
  if (Attr <> UnavailableAttributes) and ((Attr and (DirectoryAttribute or ReparseAttribute)) = 0) then begin
    Result := True;
    Exit;
  end;
  Result := False;
  if not FindFirst(AddBackslash(Path) + '*', Item) then
    Exit;
  try
    repeat
      if (Item.Name <> '.') and (Item.Name <> '..') then
        Exit;
    until not FindNext(Item);
    Result := True;
  finally
    FindClose(Item);
  end;
end;

function IsSensitiveInstallDirectory(Target: String): Boolean;
var
  Boundary, UserProfile: String;
  Folders, Components: TArrayOfString;
  I: Integer;
begin
  Result := True;
  { Apply the same path-component rules to non-system volumes and to long paths. }
  Components := StringSplit(Target, ['\'], stAll);
  for I := 0 to GetArrayLength(Components) - 1 do
    if (CompareText(Components[I], 'Downloads') = 0) or
      (CompareText(Components[I], 'Desktop') = 0) or
      (CompareText(Components[I], 'Temp') = 0) or
      (CompareText(Components[I], 'OneDrive') = 0) or
      PathStartsWith(Components[I], 'OneDrive - ', True) then
      Exit;
  Boundary := CanonicalDirectory(ExpandConstant('{sd}\Users'));
  if (Boundary <> '') and ((CompareText(Target, Boundary) = 0) or
    (IsAdmin and IsSameOrBelow(Target, Boundary))) then
    Exit;
  UserProfile := CanonicalDirectory(GetEnv('USERPROFILE'));
  if (UserProfile <> '') and ((CompareText(Target, UserProfile) = 0) or
    (IsAdmin and IsSameOrBelow(Target, UserProfile))) then
    Exit;
  Folders := [ExpandConstant('{userdesktop}'), ExpandConstant('{commondesktop}'),
    ExpandConstant('{userdocs}'), ExpandConstant('{commondocs}'), GetEnv('TEMP'),
    GetEnv('TMP'), GetEnv('OneDrive'), GetEnv('OneDriveConsumer'), GetEnv('OneDriveCommercial')];
  for I := 0 to GetArrayLength(Folders) - 1 do
    if (Length(RemoveBackslashUnlessRoot(Folders[I])) > 3) and
      IsSameOrBelow(Target, CanonicalDirectory(Folders[I])) then
      Exit;
  Result := False;
end;

function NeedsCustomMachineDirectoryConfirmation(Target: String): Boolean;
begin
  Result := IsAdmin and not IsSameOrBelow(Target, CanonicalDirectory(ExpandConstant('{commonpf64}')));
end;

function ValidateInstallDirectory(TargetDir: String; var CanonicalTarget: String): String;
var
  Target, Boundary, Component: String;
  Parts, Containers: TArrayOfString;
  I, Dot: Integer;
begin
  CanonicalTarget := '';
  TargetDir := RemoveBackslashUnlessRoot(TargetDir);
  Result := '请选择本地固定盘上的独立文件夹（长度不超过 220 个字符），不要选择盘符根目录。';
  if (Length(TargetDir) <= 3) or (Length(TargetDir) > 220) or
    (TargetDir[2] <> ':') or (TargetDir[3] <> '\') or PathHasInvalidCharacters(TargetDir, True) then
    Exit;
  if (TargetDir[1] < 'A') or ((TargetDir[1] > 'Z') and (TargetDir[1] < 'a')) or (TargetDir[1] > 'z') then
    Exit;
  if (PhysicalDrive(Copy(TargetDir, 1, 2)) = '') or (Pos(':', Copy(TargetDir, 3, Length(TargetDir))) <> 0) then
    Exit;
  Parts := StringSplit(Copy(TargetDir, 4, Length(TargetDir)), ['\'], stAll);
  for I := 0 to GetArrayLength(Parts) - 1 do begin
    if Parts[I] = '' then
      Exit;
    if (Parts[I][Length(Parts[I])] = '.') or (Parts[I][Length(Parts[I])] = ' ') then
      Exit;
    Component := LowerCase(Parts[I]);
    Dot := Pos('.', Component);
    if Dot > 0 then
      Component := Trim(Copy(Component, 1, Dot - 1));
    if (Component = 'con') or (Component = 'prn') or (Component = 'aux') or
      (Component = 'nul') or (Component = 'conin$') or (Component = 'conout$') then
      Exit;
    if (Length(Component) = 4) and
      ((Copy(Component, 1, 3) = 'com') or (Copy(Component, 1, 3) = 'lpt')) and
      (Pos(Component[4], '0123456789¹²³') <> 0) then
      Exit;
  end;

  Result := '程序目录包含链接、不可访问位置或过多文件。未安装 FolderLens。';
  if not SafeDirectoryChain(TargetDir) then
    Exit;
  Target := CanonicalDirectory(TargetDir);
  if Target = '' then
    Exit;
  Boundary := CanonicalDirectory(ExpandConstant('{win}'));
  if Boundary = '' then
    Exit;
  if IsSameOrBelow(Target, Boundary) then begin
    Result := '不可安装到 Windows 系统目录或其子目录。';
    Exit;
  end;
  if IsDataDirectoryName(Target) then begin
    Result := '不可覆盖 FolderLens 的配置或暂存目录，请选择独立程序文件夹。';
    Exit;
  end;
#ifndef FolderLensFixtureDir
  { The dedicated non-elevated fixture uses a disposable tree in Temp. }
  if IsSensitiveInstallDirectory(Target) then begin
    Result := '不可安装到桌面、下载、文档、临时目录或 OneDrive 等个人数据位置。请选择独立程序文件夹。';
    Exit;
  end;
#endif
  Containers := ['{pf}', '{pf32}', '{pf64}', '{commonappdata}', '{localappdata}',
    '{userappdata}', '{userdocs}', '{userdesktop}', '{tmp}', '{userpf}'];
  for I := 0 to GetArrayLength(Containers) - 1 do begin
    Boundary := CanonicalDirectory(ExpandConstant(Containers[I]));
    if (Boundary <> '') and (CompareText(Target, Boundary) = 0) then begin
      Result := '不能直接选择系统或个人目录。请在其下选择独立的 FolderLens 子文件夹。';
      Exit;
    end;
  end;
  if not SafeProgramDirectory(TargetDir) then
    Exit;
  if not IsEmptyOrProgramDirectory(TargetDir) then begin
    Result := '所选文件夹已有其他文件，请选择空文件夹或在路径末尾添加 \FolderLens。';
    Exit;
  end;
  if IsAdmin and not SafeMachineInstallDirectory(TargetDir) then begin
    Result := '此目录未通过管理员权限保护检查。请选择受管理员保护的独立程序目录，或退出后仅为当前用户安装。';
    Exit;
  end;
  CanonicalTarget := Target;
  Result := '';
end;

#ifndef FolderLensFixtureDir
function OpenPeerProcess(Access: Cardinal; Inherit: Boolean; PID: Cardinal): Cardinal;
  external 'OpenProcess@kernel32.dll stdcall';
function ThisProcess(): Cardinal;
  external 'GetCurrentProcess@kernel32.dll stdcall';
function OpenPeerToken(Process: Cardinal; Access: Cardinal; var Token: Cardinal): Boolean;
  external 'OpenProcessToken@advapi32.dll stdcall';
function ReadTokenFlag(Token: Cardinal; InfoKind: Cardinal; var Value: Cardinal; Length: Cardinal;
  var Needed: Cardinal): Boolean;
  external 'GetTokenInformation@advapi32.dll stdcall';
function CloseNativeHandle(Handle: Cardinal): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function LaunchWindowPID(Wnd: Cardinal; var PID: Cardinal): Cardinal;
  external 'GetWindowThreadProcessId@user32.dll stdcall';
function RawCommandLine(): Cardinal;
  external 'GetCommandLineW@kernel32.dll stdcall';
function SplitCommandLine(Text: Cardinal; var Count: Integer): Cardinal;
  external 'CommandLineToArgvW@shell32.dll stdcall';
procedure ReadArgPointer(var Value: Cardinal; Source, Size: Cardinal);
  external 'RtlMoveMemory@kernel32.dll stdcall';

function NonElevatedProcess(Process: Cardinal): Boolean;
var
  Token: Cardinal;
  Value, Needed: Cardinal;
begin
  Result := False;
  if OpenPeerToken(Process, $0008, Token) then begin
    try
      Result := ReadTokenFlag(Token, 20, Value, 4, Needed) and (Needed = 4) and (Value = 0);
    finally
      CloseNativeHandle(Token);
    end;
  end;
end;

function OriginalUserWindow(): Cardinal;
var
  Args, Arg: Cardinal;
  Count, I, N, Found: Integer;
  Buffer: String;
  Wnd: Int64;
begin
  Result := 0;
  { Genuine internal arguments are removed from the script-visible list by Inno.
    Never authorize from a marker embedded in another (public) parameter. }
  for I := 1 to ParamCount do
    if Pos('/SPAWNWND=', Uppercase(ParamStr(I))) <> 0 then
      Exit;
  Args := SplitCommandLine(RawCommandLine(), Count);
  if Args = 0 then
    Exit;
  try
    if (Count < 2) or (Count > 128) then
      Exit;
    Found := 0;
    Wnd := 0;
    for I := 1 to Count - 1 do begin
      N := 4; { the Inno Setup 6 compiler emits a Win32 bootstrap }
      ReadArgPointer(Arg, Args + I * N, N);
      SetLength(Buffer, 40);
      if CopyWideString(Buffer, Arg, Length(Buffer)) = 0 then
        Exit;
      N := Pos(#0, Buffer);
      if not PathStartsWith(Buffer, '/SPAWNWND=', True) then
        Continue;
      Found := Found + 1;
      if (N < 13) or (N > 20) or (Buffer[11] <> '$') then
        Exit;
      Wnd := StrToInt64Def(Copy(Buffer, 11, N - 11), 0);
    end;
    if (Found = 1) and (Wnd > 0) and (Wnd <= 4294967295) then
      Result := Cardinal(Wnd);
  finally
    FreeLocal(Args);
  end;
end;

function CanRunFolderLens(): Boolean;
var
  Wnd, Peer: Cardinal;
  PID: Cardinal;
begin
  Result := False;
  if WizardSilent then
    Exit;
  if not IsAdmin and NonElevatedProcess(ThisProcess()) then begin
    Result := True;
    Exit;
  end;
  { Inno 6.7 passes its original-user spawn window only when it respawns for UAC.
    Without a live, non-elevated broker, runasoriginaluser can inherit Setup's
    elevated token. A missing, unknown or elevated broker must suppress launch. }
  Wnd := OriginalUserWindow();
  if (Wnd = 0) or (LaunchWindowPID(Wnd, PID) = 0) then
    Exit;
  Peer := OpenPeerProcess($1000, False, PID);
  if Peer <> 0 then begin
    try
      Result := NonElevatedProcess(Peer);
    finally
      CloseNativeHandle(Peer);
    end;
  end;
end;

procedure InitializeWizard();
var
  Delta: Integer;
begin
  WizardForm.SelectDirBrowseLabel.Caption :=
    '为所有用户安装：可选其他盘上受管理员保护的目录。实时网速和 WinSxS 报告回读需要受保护的 Program Files 安装。';
  WizardForm.SelectDirBrowseLabel.WordWrap := True;
  Delta := WizardForm.AdjustLabelHeight(WizardForm.SelectDirBrowseLabel);
  WizardForm.DirEdit.Top := WizardForm.DirEdit.Top + Delta;
  WizardForm.DirBrowseButton.Top := WizardForm.DirBrowseButton.Top + Delta;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Error, Target: String;
  Response: Integer;
begin
  Result := True;
  if (CurPageID = wpSelectDir) and not WizardSilent then begin
    Error := ValidateInstallDirectory(WizardDirValue, Target);
    if CompareText(ConfirmedMachineDirectory, Target) <> 0 then
      ConfirmedMachineDirectory := '';
    if Error <> '' then begin
      Result := False;
      MsgBox(Error, mbError, MB_OK);
      Exit;
    end;
    if NeedsCustomMachineDirectoryConfirmation(Target) and (ConfirmedMachineDirectory = '') then begin
      Response := MsgBox(
        '所选目录不在默认 Program Files 下。常规功能仍可使用；实时网速和 WinSxS 报告回读需要受保护的 Program Files 安装。' + #13#10 + #13#10 +
        '是否继续安装到此位置？' + #13#10 + WizardDirValue,
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
      if Response <> IDYES then begin
        Result := False;
        Exit;
      end;
      ConfirmedMachineDirectory := Target;
    end;
  end;
end;
#endif

function InitializeSetup(): Boolean;
begin
  Result := RedirectionGuardAllowed();
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: String;
begin
  Result := ValidateInstallDirectory(ExpandConstant('{app}'), Target);
  if Result <> '' then
    Exit;
  if NeedsCustomMachineDirectoryConfirmation(Target) and
    (WizardSilent or (CompareText(ConfirmedMachineDirectory, Target) <> 0)) then
    Result := '请在交互安装中确认这个自定义目录。静默安装若使用管理员权限，只能选择受保护的 Program Files 目录。';
end;

function InitializeUninstall(): Boolean;
var
  Response: Integer;
begin
  Result := False;
  ReviewData := False;
  if not RedirectionGuardAllowed() or not SafeProgramDirectory(ExpandConstant('{app}')) then begin
    if not UninstallSilent then
      MsgBox('程序目录包含链接或无法安全核对；未卸载。配置和暂存仍保留。', mbInformation, MB_OK);
    Exit;
  end;
  Result := True;
  { Neither branch may remove configuration, staging or previous-version data. }
  if not UninstallSilent then begin
    Response := MsgBox(
      'FolderLens 将卸载程序和快捷方式；配置和暂存（含旧版本）不会自动删除。' + #13#10 + #13#10 +
      '是：卸载后打开数据目录，由我手动处理。' + #13#10 +
      '否：保留配置和暂存（推荐）。' + #13#10 +
      '取消：不卸载。',
      mbConfirmation, MB_YESNOCANCEL or MB_DEFBUTTON2);
    Result := Response <> IDCANCEL;
    ReviewData := Response = IDYES;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
#ifndef FolderLensFixtureDir
var
  ResultCode: Integer;
#endif
begin
#ifndef FolderLensFixtureDir
  if (CurUninstallStep = usPostUninstall) and ReviewData and not IsAdminInstallMode then begin
    { Open only the current user's known local data root, never follow the product
      subfolder or open other users' data while running a machine uninstall. }
    if not ShellExec('open', ExpandConstant('{localappdata}'), '', '', SW_SHOWNORMAL, ewNoWait, ResultCode) then
      MsgBox('请手动打开 %LOCALAPPDATA% 查看 {#ProfileFolder}。旧版本独立目录仍保留。', mbInformation, MB_OK);
  end;
  if (CurUninstallStep = usPostUninstall) and ReviewData and IsAdminInstallMode then
    MsgBox('各用户的配置与暂存均保留。请在自己的 Windows 会话打开 %LOCALAPPDATA% 查看 {#ProfileFolder}。', mbInformation, MB_OK);
#endif
end;
