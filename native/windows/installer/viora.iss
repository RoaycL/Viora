; Viora Windows 安装包（Inno Setup 6）
; iscc /DAppVersion=0.17.9-beta3 /DSourceDir=<dotnet publish 绝对目录> /DOutputDir=<输出目录> viora.iss
;
; - 按用户安装（无需管理员权限 / UAC），装到 %LOCALAPPDATA%\Programs\Viora
; - 应用内更新以 /SILENT 运行本安装包：自动关闭旧进程、覆盖安装、完成后重新打开 Viora

#ifndef AppVersion
  #error Supply the application display version with /DAppVersion
#endif
#ifndef SourceDir
  #error Specify the native publish directory with /DSourceDir
#endif
#ifndef OutputDir
  #error Specify the installer output directory with /DOutputDir
#endif
#if !FileExists(SourceDir + "\Viora.Native.Windows.exe") || !FileExists(SourceDir + "\viora_engine.dll") || !FileExists(SourceDir + "\viora_core.dll")
  #error The native app or Rust libraries are missing
#endif
#if FileExists(SourceDir + "\Viora.exe") || FileExists(SourceDir + "\flutter_windows.dll")
  #error Use a clean native publish directory
#endif

[Setup]
; AppId 固定不变，否则覆盖安装会被当成另一个程序
AppId={{1E6A7C84-E0FD-473C-8D9B-D76936AB5E5B}
AppName=Viora
AppVersion={#AppVersion}
AppVerName=Viora {#AppVersion}
AppPublisher=Viora
DefaultDirName={localappdata}\Programs\Viora
DefaultGroupName=Viora
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
; Reject unsupported systems before [InstallDelete] removes the previous client.
MinVersion=10.0.19041
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=Viora-{#AppVersion}-windows-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
#ifdef VioraSign
SignTool=viora
SignToolRetryCount=2
SignedUninstaller=yes
#endif
SetupIconFile={#SourceDir}\Assets\Images\app_icon.ico
; Request a clean session end so the player can record its final position.
CloseApplications=yes
RestartApplications=no
; 卸载列表使用原生程序内嵌的 Viora 图标。
UninstallDisplayIcon={app}\Viora.Native.Windows.exe
UninstallDisplayName=Viora

[Languages]
#if FileExists(CompilerPath + "Languages\ChineseSimplified.isl")
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#else
Name: "en"; MessagesFile: "compiler:Default.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; 仅清理旧版程序及其资源。保留用户在安装目录放入的文件、配置、下载及播放记录。
Type: files; Name: "{app}\Viora.exe"
Type: files; Name: "{app}\flutter_windows.dll"
Type: files; Name: "{app}\file_selector_windows_plugin.dll"
Type: files; Name: "{app}\flutter_secure_storage_windows_plugin.dll"
Type: files; Name: "{app}\media_kit_libs_windows_video_plugin.dll"
Type: files; Name: "{app}\media_kit_video_plugin.dll"
Type: files; Name: "{app}\screen_retriever_windows_plugin.dll"
Type: files; Name: "{app}\tray_manager_plugin.dll"
Type: files; Name: "{app}\window_manager_plugin.dll"
Type: files; Name: "{app}\data\app.so"
Type: files; Name: "{app}\data\icudtl.dat"
Type: filesandordirs; Name: "{app}\data\flutter_assets"
Type: dirifempty; Name: "{app}\data"

[Icons]
Name: "{autoprograms}\Viora"; Filename: "{app}\Viora.Native.Windows.exe"; IconFilename: "{app}\Assets\Images\app_icon.ico"
Name: "{autodesktop}\Viora"; Filename: "{app}\Viora.Native.Windows.exe"; IconFilename: "{app}\Assets\Images\app_icon.ico"; Tasks: desktopicon

[Run]
; 没有 skipifsilent：应用内静默更新完成后也会自动重新打开
Filename: "{app}\Viora.Native.Windows.exe"; Description: "{cm:LaunchProgram,Viora}"; Flags: nowait postinstall
