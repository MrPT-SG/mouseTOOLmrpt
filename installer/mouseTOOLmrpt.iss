#ifdef BetaBuild
  #define Payload "..\build\release-beta"
  #define Channel " Beta"
#else
  #define Payload "..\build\release"
  #define Channel ""
#endif
#define PackageVersion GetFileProductVersion(Payload + "\mouseTOOLmrpt.exe")
#define NumericVersion GetFileVersion(Payload + "\mouseTOOLmrpt.exe")
#define ProgramTitle "mouseTOOLmrpt 鼠标电量"
#define AppExe "mouseTOOLmrpt.exe"
#define RunSubkey "Software\Microsoft\Windows\CurrentVersion\Run"

[Setup]
AppId={{B7D6A3F1-6C2E-4E8A-9B7D-5A1F0C3E9D42}
AppName={#ProgramTitle}
AppVersion={#PackageVersion}
AppVerName={#ProgramTitle} {#PackageVersion}
AppPublisher=mouseTOOLmrpt
AppComments=无线鼠标电量、DPI 和回报率
VersionInfoVersion={#NumericVersion}
VersionInfoProductTextVersion={#PackageVersion}
VersionInfoProductName={#ProgramTitle}{#Channel}
VersionInfoDescription={#ProgramTitle}{#Channel} 安装程序
DefaultDirName={localappdata}\Programs\mouseTOOLmrpt
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
MinVersion=10.0
ArchitecturesAllowed=x64compatible
OutputDir=..\dist
OutputBaseFilename=mouseTOOLmrpt-Setup-{#PackageVersion}
SetupIconFile={#Payload}\mouseTOOLmrpt.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#ProgramTitle}
UninstallDisplayIcon={app}\{#AppExe}
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
UsePreviousTasks=yes

[Languages]
Name: "zhcn"; MessagesFile: "..\build\dependencies\ChineseSimplified.isl"

[Messages]
WizardSelectTasks=安装选项
SelectTasksDesc=选择是否在登录 Windows 时自动启动 mouseTOOLmrpt。
#ifdef BetaBuild
SelectTasksLabel2=此 Beta 版会更新已安装的正式版。请先从托盘退出旧版。%n安装后可搜索「mou」或「鼠标电量」打开面板。%n程序会根据部分 DPI 档位自动调整 Windows 指针速度。
#else
SelectTasksLabel2=安装后可搜索「mou」或「鼠标电量」打开面板。%n程序会根据部分 DPI 档位自动调整 Windows 指针速度。
#endif
FinishedLabel=在 Windows 搜索栏输入「mou」或「鼠标电量」，选择「mouseTOOLmrpt 鼠标电量」即可打开面板。%n%n登录时程序在后台运行。也可单击任务栏通知区域的鼠标图标打开面板。
FinishedLabelNoIcons=启动后，单击任务栏通知区域的鼠标图标即可打开面板。

[Tasks]
Name: "startup"; Description: "登录 Windows 时自动启动 mouseTOOLmrpt"; GroupDescription: "启动方式"

[Files]
Source: "{#Payload}\mouseTOOLmrpt.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\AvatarSetup.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\ClickSyncMouseTester.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\mouseTOOLmrpt.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\models.ini"; DestDir: "{app}"; Flags: ignoreversion; Check: InstallDefaultModels
Source: "{#Payload}\dpi-gain.ini"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar.ini"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar_a9.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar_default.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar_m3pro.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar_razer.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar_v12l.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar_v12m.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\avatar_x1.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#Payload}\ClickSync-LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\ClickSync-MIT.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\ADAPTING.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#ProgramTitle}"; Filename: "{app}\{#AppExe}"; Parameters: "--show"; WorkingDir: "{app}"; Comment: "mouseTOOLmrpt 鼠标电量、DPI 和回报率"; IconFilename: "{app}\{#AppExe}"

[Registry]
Root: HKCU; Subkey: "{#RunSubkey}"; ValueName: "mouseTOOLmrpt"; ValueType: string; ValueData: """{app}\{#AppExe}"" --startup"; Tasks: startup; Flags: uninsdeletevalue
Root: HKCU; Subkey: "{#RunSubkey}"; ValueName: "mouseTOOLmrpt"; ValueType: none; Tasks: not startup; Flags: deletevalue; Check: IsOwnStartup

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "--show"; WorkingDir: "{app}"; Description: "打开 mouseTOOLmrpt 面板"; Flags: nowait postinstall skipifsilent

[Code]
var
  UpgradeFromOldName: Boolean;

// 仅覆盖原版未改动的型号表（旧安装包和源码构建分别使用 LF / CRLF）。
function InstallDefaultModels: Boolean;
var
  Path, Digest: String;
begin
  Path := ExpandConstant('{app}\models.ini');
  Result := not FileExists(Path);
  if Result then Exit;
  try
    Digest := GetSHA256OfFile(Path);
    Result :=
      (CompareText(Digest, '8BF685E3AB1146F38948BBA02F1DFF63114E95BE3AD0DBC1B2125F3E504922E1') = 0) or
      (CompareText(Digest, 'C017DDCA624077B930484CB427C2BCD9379E230123F14CC4EA3C43A7BF8C3D36') = 0);
  except
    Result := False;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  OldPath: String;
begin
  Result := '';
  UpgradeFromOldName := RegQueryStringValue(HKCU,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B7D6A3F1-6C2E-4E8A-9B7D-5A1F0C3E9D42}_is1',
    'InstallLocation', OldPath) and
    (CompareText(AddBackslash(OldPath), ExpandConstant('{app}\')) = 0) and
    FileExists(ExpandConstant('{app}\MouseBattery.exe'));
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Existing: String;
begin
  if (CurStep = ssPostInstall) and UpgradeFromOldName then
  begin
    if RegQueryStringValue(HKCU, '{#RunSubkey}', 'MouseBattery', Existing) and
      (CompareText(Existing, ExpandConstant('"{app}\MouseBattery.exe"')) = 0) then
      RegDeleteValue(HKCU, '{#RunSubkey}', 'MouseBattery');
    DeleteFile(ExpandConstant('{userprograms}\MouseBattery 鼠标电量.lnk'));
    DeleteFile(ExpandConstant('{app}\MouseBattery.exe'));
    DeleteFile(ExpandConstant('{app}\MouseBattery.ico'));
  end;
end;

function IsOwnStartup: Boolean;
var
  Existing: String;
begin
  Result := RegQueryStringValue(HKCU, '{#RunSubkey}', 'mouseTOOLmrpt', Existing) and
    ((CompareText(Existing, ExpandConstant('"{app}\{#AppExe}"')) = 0) or
     (CompareText(Existing, ExpandConstant('"{app}\{#AppExe}" --startup')) = 0));
end;
