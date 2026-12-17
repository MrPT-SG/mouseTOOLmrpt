#define PackageVersion GetFileVersion("..\build\mouseTOOLmrpt.exe")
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
VersionInfoVersion={#PackageVersion}
VersionInfoProductName={#ProgramTitle}
VersionInfoDescription=mouseTOOLmrpt 鼠标电量评测版安装程序
DefaultDirName={localappdata}\Programs\mouseTOOLmrpt
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
MinVersion=10.0
ArchitecturesAllowed=x64compatible
OutputDir=..\dist
OutputBaseFilename=mouseTOOLmrpt-Setup-{#PackageVersion}
SetupIconFile=..\build\release\mouseTOOLmrpt.ico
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
SelectTasksLabel2=安装后可在开始菜单搜索「mouseTOOLmrpt」或「鼠标电量」。%n程序会根据部分 DPI 档位自动调整 Windows 指针速度。
FinishedLabel=启动后，单击任务栏通知区域的鼠标图标即可打开面板。若未看到图标，请展开隐藏的图标。%n%n你也可以从开始菜单搜索「mouseTOOLmrpt」或「鼠标电量」。
FinishedLabelNoIcons=启动后，单击任务栏通知区域的鼠标图标即可打开面板。

[Tasks]
Name: "startup"; Description: "登录 Windows 时自动启动 mouseTOOLmrpt"; GroupDescription: "启动方式"

[Files]
Source: "..\build\release\mouseTOOLmrpt.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\release\AvatarSetup.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\release\ClickSyncMouseTester.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\release\mouseTOOLmrpt.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\release\models.ini"; DestDir: "{app}"; Flags: ignoreversion; Check: InstallDefaultModels
Source: "..\build\release\avatar.ini"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\avatar_a9.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\avatar_default.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\avatar_m3pro.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\avatar_razer.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\avatar_v12l.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\avatar_v12m.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\avatar_x1.png"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "..\build\release\ClickSync-LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\release\ClickSync-MIT.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\release\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\release\ADAPTING.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#ProgramTitle}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Comment: "mouseTOOLmrpt 鼠标电量、DPI 和回报率"; IconFilename: "{app}\{#AppExe}"

[Registry]
Root: HKCU; Subkey: "{#RunSubkey}"; ValueName: "mouseTOOLmrpt"; ValueType: string; ValueData: """{app}\{#AppExe}"""; Tasks: startup; Flags: uninsdeletevalue
Root: HKCU; Subkey: "{#RunSubkey}"; ValueName: "mouseTOOLmrpt"; ValueType: none; Tasks: not startup; Flags: deletevalue; Check: IsOwnStartup

[Run]
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Description: "启动 mouseTOOLmrpt"; Flags: nowait postinstall skipifsilent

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
    (CompareText(Existing, ExpandConstant('"{app}\{#AppExe}"')) = 0);
end;
