#ifndef AppVersion
  #define AppVersion "2.1.5"
#endif

#ifndef PublishDir
  #error "PublishDir is not defined."
#endif

#ifndef OutputDir
  #define OutputDir SourcePath
#endif

[Setup]
; 单个闭括号：{{ 转义成字面 {，末尾单 } 收尾，得到 {GUID}。写成 }} 会多出一个字面 }，
; 让卸载注册键变成 {GUID}}_is1；AppId 一旦随首个安装包发布就不可再改，故务必保持规范形式。
AppId={{75CFF795-4DDC-4D1B-95D2-D1F906DAA1A3}
AppName=SteamEYANFJ
AppVersion={#AppVersion}
AppPublisher=NFJ1337
DefaultDirName={localappdata}\Programs\SteamEYANFJ
DefaultGroupName=SteamEYANFJ
DisableDirPage=no
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=SteamEYANFJ-{#AppVersion}-win-x64-setup
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; 应用最低要求 Windows 10 1809（net10.0-windows / Windows App SDK）；否则会装到跑不起来的旧系统。
MinVersion=10.0.17763
PrivilegesRequired=lowest
WizardStyle=modern
ChangesAssociations=no
; 托盘关闭策略会拦截 WM_CLOSE；安装开始时由下方 [Code] 直接强制结束旧进程，
; 避免 Restart Manager 长时间停留在“正在关闭应用程序”。
CloseApplications=no
RestartApplications=no
UninstallDisplayIcon={app}\SteamEyaWinUI.exe
SetupIconFile={#PublishDir}\Assets\AppIcon.ico

[Languages]
; 安装界面用简体中文（用户要求：安装包打开就是中文）。语言文件随仓库放在 build\installer\Languages 下，
; 用 {#SourcePath} 显式定位，保证换机器 / Inno 安装目录里没有中文包时也能出中文安装包。
Name: "chinesesimplified"; MessagesFile: "{#SourcePath}\Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 只装程序本体。订阅链接、账号数据、日志都是每个用户自己的东西，绝不随安装包分发：
; 这里显式排除，即使发布目录里混进了本机数据也进不了包（默认发布目录本来就不含这些）。
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; \
    Excludes: "settings.json,logs\*,history\*,personalization\*,avatars\*,cached-avatars\*,white-avatars\*,white-accounts.json*,cached-login.json*,*.bak,crash.log"

[Icons]
Name: "{autoprograms}\SteamEYANFJ"; Filename: "{app}\SteamEyaWinUI.exe"
Name: "{autodesktop}\SteamEYANFJ"; Filename: "{app}\SteamEyaWinUI.exe"; Tasks: desktopicon

[Run]
; 动态机器码等外部工具可能给目标 EXE 附加“需要提升”的执行要求；CreateProcess
; 遇到这种目标会报 740。交给 ShellExecuteEx 启动，需要时让 Windows 正常弹 UAC。
Filename: "{app}\SteamEyaWinUI.exe"; Description: "{cm:LaunchProgram,SteamEYANFJ}"; Flags: shellexec nowait postinstall skipifsilent

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  NeedsRestart := False;
  { 目标文件名固定，不会误杀安装器或其它程序。 }
  Exec(
    ExpandConstant('{sys}\taskkill.exe'),
    '/F /T /IM SteamEyaWinUI.exe',
    '',
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode);
  { 给 Windows 释放 EXE / DLL / WebView2 文件句柄留一点时间。 }
  Sleep(800);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    { 每次安装/重装都写入一次性标记；程序成功展示日志后自行删除。 }
    SaveStringToFile(
      ExpandConstant('{app}\show-release-notes.flag'),
      GetDateTimeString('yyyy-mm-dd hh:nn:ss', '-', ':'),
      False);
  end;
end;
