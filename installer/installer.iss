; WorkLog 工作日志 — Inno Setup 安装脚本
; 编译：ISCC.exe installer.iss（Inno Setup 6）
; 产物：installer\output\WorkLogSetup-0.2.0.exe

#define MyAppName "WorkLog 工作日志"
#define MyAppVersion "0.2.0"
#define MyAppPublisher "RicardoMars"
#define MyAppExeName "WorkLog.exe"
#define MyAppIcon "..\WorkLog\Assets\app.ico"

[Setup]
AppId={{8F4E2C1A-5D6B-4A0E-9C3D-1B2A7E5F6D90}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
; 用户级安装（免管理员）：PrivilegesRequired=lowest + {userpf} 固定装到 %LOCALAPPDATA%\Programs\WorkLog
PrivilegesRequired=lowest
DefaultDirName={userpf}\WorkLog
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputBaseFilename=WorkLogSetup-{#MyAppVersion}
OutputDir=output
SetupIconFile={#MyAppIcon}
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; 自包含 x64 产物，仅支持 64 位系统安装
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
; 关闭运行中的实例（Windows 10+ 的 exe 锁导致替换失败）
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 自包含单文件发布产物（publish 目录，见 README 构建方法）
Source: "..\WorkLog\bin\Release\net8.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"
Source: "..\WorkLog\Assets\app.ico"; DestDir: "{app}\Assets"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 卸载时可选清理用户数据目录（%APPDATA%\WorkLog\），默认不删用户数据。
; 如需连同数据一并删除，取消下面一行的注释：
; Type: filesandordirs; Name: "{userappdata}\WorkLog"

[Code]
// 卸载前关闭运行中的实例，避免文件占用导致卸载失败
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    Exec(ExpandConstant('{cmd}'), '/c taskkill /f /im WorkLog.exe >nul 2>&1', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
