# Viora Windows 原生版

完整应用使用 WinUI 3、Rust 引擎和 libmpv。构建方式见下方「媒体服务器（Rust 引擎）」。不加 `-p:VioraEngine=true` 时只构建本地播放验证程序，本文关于预览的步骤适用于该程序。历史界面与测试引用的 Dart 路径可在旧版提交 `a7de479` 中查阅。

## 排查闪退、内存和索引同步

在「设置 → 关于与更新 → 打开日志文件夹」查看 `%LOCALAPPDATA%\Viora\logs\`。日志为逐行 JSON，按 UTC 日期或约 2 MiB 换文件，保留最近 5 个。重启后按时间和进程号 `pid` 找上一次运行。「导出日志」只导出当前进程最近 4,000 条记录。磁盘不可写时仍可导出。

1. 看 `start` 的版本和模块标识 `build`。同一版本可能有多次试编，分析转储需对应构建的符号。按 `page` 和 `exception` 的 `source`、`hresult`、`stack` 定位。标记为 `FirstChance` 的异常可能已被系统处理。原生进程直接终止时可能没有最后一条异常或退出日志，需保留 Windows 事件和转储。
2. 对比同一页面多次进出后的 `resources`。启动、同步前后以及运行中每 5 分钟记录工作集、私有内存、托管堆、句柄和线程数。内存单位为字节，`artwork.cardBytes` 只估算卡片解码像素，未包括背景、播放器或 GPU。单次高水位不足以判断泄漏。
3. 按 `syncId` 查看 `sync_index` 的 `commit` 和 `checkpoint`。对照拉取条数 `titles`、写入条数 `writtenRows`、删除条数 `deletedRows` 和耗时 `elapsedMs`。大批量操作后 WAL 达到 8 MiB 时尝试回收。`busy` 表示读写者仍占用快照，保留已提交结果，下次同步再试。不要手动删除正在使用的 WAL 文件。

## 正式安装与更新

1. 在仓库根目录的 `VERSION` 写入例如 `0.17.9+84`，并将 `release-channel` 设为 `stable` 或 `beta3`。完整应用从这两个文件读取版本。后者示例的“关于”页和更新检查使用 `0.17.9-beta3`，Windows 文件版本为 `0.17.9.84`。
2. 构建 Rust 库并生成 C# 绑定。使用下文的引擎参数及 `-p:VioraMpvDir=<目录>`，通过 `dotnet publish` 构建到全新目录。只有同时指定 `-c Release -p:VioraEngine=true -p:VioraRelease=true` 的正式分发包才默认从 GitHub Releases 检查更新。显式填写的 `latest.json` 优先，未开启「检查测试版」时只接收正式版。
3. 用 Inno Setup 6 将完整发布目录打包。以下 PowerShell 命令从已发布的文件读取显示版本，`$out` 和 `$dist` 为原生发布目录和安装器输出目录的绝对路径。

```powershell
$version = (Get-Item "$out/Viora.Native.Windows.exe").VersionInfo.ProductVersion
& iscc "/DAppVersion=$version" "/DSourceDir=$out" "/DOutputDir=$dist" native/windows/installer/viora.iss
if ($LASTEXITCODE) { throw 'Viora installer build failed' }
```

安装器沿用每用户 AppId 和默认目录 `%LOCALAPPDATA%\Programs\Viora`，更新快捷方式并清理旧启动程序和已知运行库。旧配置从 `%APPDATA%\Viora\Viora\shared_preferences.json` 读取，原生数据库继续保留在 `%LOCALAPPDATA%\Viora\engine-trial`。在 GitHub 托管的临时 Windows 环境中，`installer/Test-Upgrade.ps1` 用模拟旧文件和快捷方式验证覆盖安装。真机升级仍需检查原有账号、历史与下载。

## 构建与运行

在 Windows x64 上安装 .NET 10 SDK（下方单文件测试要求 10.0.300+）和 Visual Studio 2026 的 WinUI 开发工具及 Windows 11 SDK 10.0.26100。使用支持期内的 Windows，项目最低目标为 10.0.19041。还需 Rust 1.100.1 MSVC x64 工具链，跳转时间计算由 Rust 提供。在仓库根目录执行 PowerShell：

```powershell
cargo +1.100.1 build --locked --offline --release --manifest-path native/core/Cargo.toml
if ($LASTEXITCODE -ne 0) { throw 'Viora Rust build failed' }
$project = '.\native\windows\Viora.Native.Windows.csproj'
dotnet build $project -c Release -p:Platform=x64
if ($LASTEXITCODE) { throw 'WinUI build failed' }
$out = Join-Path $env:TEMP ("Viora-native-" + [guid]::NewGuid())
dotnet publish $project -c Release -p:Platform=x64 -r win-x64 --self-contained true -o $out
if ($LASTEXITCODE) { throw 'WinUI publish failed' }
& (Join-Path $out 'Viora.Native.Windows.exe')
```

这里的 publish 只输出到全新本地目录。项目使用 [Windows App SDK WinUI 2.7.2](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.WinUI/2.7.2)、[非打包部署](https://learn.microsoft.com/windows/apps/package-and-deploy/unpackage-winui-app) 和 [自包含运行时](https://learn.microsoft.com/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)；移动时保留整个文件夹，不只复制 exe。系统媒体功能、所需解码器及 Visual C++ 运行库不由该命令安装。Windows N 版本需检查「媒体功能包」。

### 独立目录预检（不启动、不安装）

本地播放验证程序只输出自包含 x64 文件夹。每次构建到新的临时目录。为候选构建指定版本，例如向上面的 `dotnet publish` 添加 `-p:Version=0.3.4`，再在仓库根目录运行：

```powershell
dotnet run --file scripts/native/VerifyWindowsStage.cs -- $out 0.3.4.0
```

预检核对预览 EXE、托管程序集和 Rust DLL 的 PE 架构、预览程序集身份、精确版本与 Debug/Release 配置，拒绝稳定版文件、Flutter 标记和符号链接。Windows 还读取 EXE 的版本资源；非 Windows 将 `exe_file_version` 留空。这一步只检查文件，不鉴别签名。归档整个目录，而不是单独复制 EXE。

若已有**独立的签名流程**，在可信构建环境完成应用 EXE、托管 DLL 和 Rust DLL 的签名后，对该输出重新运行上面的检查，并独立保存 `tree_sha256`、版本、提交与预期签名证书的 SHA-256。不要用待验候选目录生成其自身的预期值。对归档解出的候选目录，在 Windows 上运行：

```powershell
dotnet run --file scripts/native/VerifyWindowsStage.cs -- $candidate 0.3.4.0 --verify-signatures $trustedCertSha256 $trustedTreeSha256
```

仅 Release 可进入签名检查。Windows 必须判定三个自有二进制都带有效嵌入式 Authenticode 签名，签名证书的 DER SHA-256 与固定值相同；证书不是默认显示的 SHA-1 指纹。第三方依赖不单独验签，由独立保存的目录摘要比对其内容。摘要涵盖相对文件名和文件内容，不涵盖空目录、访问权限或 NTFS 附加数据流。工具不会写入发布内容或连接设备。通过预检不代表已签名发布、真机上能运行、兼容升级或可回滚。

可选 SDK 测试使用已缓存 Windows x64 runtime/host 的 .NET 10 SDK，离线编译两个小型 Debug/Release 样本，不执行样本程序：

```powershell
$env:VIORA_TEST_STAGE = '1'
python -B -m unittest discover -s scripts/native -p test_windows_stage.py
```

无界面测试无需 WinUI。第一条加载当前操作系统构建的 Rust 核心并验证跳转边界，不验证服务端上报；第二条使用临时目录验证会话代次、写盘、重新读取、并发冲突和错误处理，不访问用户的播放记录。下例是 PowerShell；Linux/macOS 将库路径分别改为 `native/core/target/release/libviora_core.so` 或 `native/core/target/release/libviora_core.dylib`。

```sh
dotnet run --file native/windows/tests/VerifySeek.cs -- native/fixtures/playback-contract-v1.json native/core/target/release/viora_core.dll
dotnet run --file native/windows/tests/VerifyResume.cs -- native/core/target/release/viora_core.dll
dotnet run --file native/windows/tests/VerifyShellLayout.cs
dotnet run --file native/windows/tests/VerifyProviderDrafts.cs -- native/core/target/release/viora_core.dll
```

## 服务器草稿

### 自动化已覆盖（不经过 WinUI 窗口）

合成 Emby / Jellyfin 服务在回环地址验证发现、登录、片库分页、版本选择、媒体读取、退出上报和重新登录后读回进度；另一个合成账号看不到前一个账号的进度。Windows 帧探针使用同一份模拟媒体数据，检查实际帧回调及 250 ms 跳转；零、缺失、过期或越界进度不触发跳转。退出回执丢失的用例用读回确认结果，不盲目重发。见 [原生 CI](../../.github/workflows/native-pilot.yml)。

### 独立 HTTPS 回环验收（仅 Debug，无窗口）

从仓库根目录完成 Rust 构建后运行（Linux 将库名替换为 `libviora_core.so`）：

```powershell
dotnet run --file native/windows/tests/VerifyHttpsLogin.cs -- native/core/target/release/viora_core.dll
```

测试只接入进程内的 `127.0.0.1` 随机端口。每次生成测试证书，仅客户端信任临时根，保留平台证书链和主机名校验，不安装根证书。Rust 生成发现、登录及片库路径，客户端绑定服务类型、地址、反代前缀和账户。一次发现最多登录一次；重新发现或关闭会话后旧凭据失效。成功标记为 `viora_https_login=passed`。这不改变下方 HTTP 预览，不接收真实账号，也不验证播放或正式服务兼容性。

同一命令另行检查 `viora_https_playback_info=passed`：只向当前合成账号的 HTTPS 地址请求指定版本的播放元数据。查询关闭自动开流；仅验证可直放的 MP4（内封 H.264 / AAC），拒绝来源替换、跨账号响应、重定向和要求打开直播的来源。服务提供的 URL 不会被使用，不播放媒体、不上报进度，也不接入 WinUI 界面或 Release。

附加参数 `native/fixtures/https-range-sample.mp4.gz.b64` 可运行 `viora_https_range=passed` 验收。它使用当前选择的一次有效元数据回执，只向同一合成服务器请求有界 MP4 区间。验证响应头和固定总长、ETag 及完整响应体后才返回字节；不跟随重定向，不退回整片下载。测试还比对多个不相邻区间和片尾到固定样片；不执行播放，不连接真实设备。

有 Windows 媒体组件的 CI 主机另可运行原生解码探针：

```powershell
dotnet run --project native/windows/tests/FrameProbe/FrameProbe.csproj -- native/core/target/release/viora_core.dll --https-range-decoder native/fixtures/https-range-sample.mp4.gz.b64
```

`viora_https_decoder=passed` 要求 Windows MediaPlayer 解出非空帧、跳转到 6.25 秒附近、再次解出非空帧，并且跳转后首次读取目标附近尚未取过的字节。如果解码器提前读完这段，不算验证通过。探针只保留单次读取的数据，无整片缓存，无真实服务器和播放记录写入；不显示 WinUI 窗口或验证扬声器。无 Windows 的主机只运行读取与取消测试，不能确认原生解码。

无窗口 HTTPS 探针另输出 `viora_https_catalog=passed`。Windows 仅验证合成片库：先查询当前账号的片库，再按 Rust 给出的分页逐页读取，只有整批校验成功才交付列表；账号、片库或刷新代次变化后，旧条目不能再发起请求。合成样片验证明确版本，不按标题或首个版本选取。未接入 WinUI、真实账号或 Release。

### 可选：合成 HTTPS WinUI 窗口

只在独立的 Windows 交互式 CI 会话中，加 `--window` 验证 Debug 窗口：

```powershell
dotnet run --file native/windows/tests/VerifyHttpsLogin.cs -- native/core/target/release/viora_core.dll native/fixtures/https-range-sample.mp4.gz.b64 --window $debugExe
```

测试启动专用窗口，不创建正常大厅或读取用户偏好。先明确选择版本，才会查询播放元数据并交给现有播放器。返回后焦点落回原条目，旧读取失效，不写播放记录。双服务通过时分别输出 `viora_https_winui_window_emby=passed` 和 `viora_https_winui_window_jellyfin=passed`。验证范围是独立窗口、原生帧回调和认证的区间读取，不证明屏幕像素或音频。正常启动不启用此测试入口，Release 不包含它。

### 仍缺的应用内链路

Debug 应用已能通过现有测试片库卡片读取合成服务器、浏览并播放指定版本。调试链路支持从模拟服务读断点、关闭窗口时上报有效进度、重开后续播。正式链路仍未接入真实服务器地址、账户登录、选库选版本或服务器断点同步。正式切换还需真实服务器兼容性、键鼠和界面等价性、数据迁移、签名升级与退回稳定版验收。合成结果不证明实际 WinUI 窗口可见首帧、真机功耗或速度提升。

Windows 原生资源库已有「添加服务器」和草稿编辑。新建选择 Emby、Jellyfin、Plex 或飞牛影视，填写显示名称后选择「保存草稿」。编辑和原版一样不更改服务类型。只在原生应用目录持久化类型和名称，重启后可编辑；当前不接入地址、线路、账号、认证、播放、同步或旧版迁移。合成测试使用临时文件；WinUI 窗口仍需实测新建、Esc 取消、从列表进入编辑、同一草稿重启保存。

### Debug 合成服务器验收

在仓库根目录按上文先构建 Rust，再用一个 PowerShell 启动测试服务：

```powershell
dotnet run --file native/windows/tests/VerifyEmbyPlayback.cs -- native/core/target/release/viora_core.dll native/fixtures/media/loopback.mp4 --serve
```

在另一个 PowerShell 使用该服务打印的端口（替换 54321），仅对当前进程设置：

```powershell
$env:VIORA_DEBUG_CATALOG = '1'
$env:VIORA_DEBUG_PROVIDER = 'emby:54321' # 或 jellyfin:54321
dotnet run --project native/windows/Viora.Native.Windows.csproj -c Debug -p:Platform=x64 -r win-x64
```

进入「资源库 → 服务器片库 · 测试预览」。应用自行发现并登录 127.0.0.1 上的合成服务，读取 films 两页，显示 First / Second / Third。仅 First 可选。校验 second 版本的样片摘要后，只读该账号该影片的播放进度，再交给原生播放器。有效进度由 Rust 判定是否能跳转；确认是零就从头播放，无法确认或进度不适用于样片时从头播放并提示。仅测试样片：读取成功且进度有效时，在播放窗口关闭前采样实际位置，向合成服务器最多上报一次；无法确认初始进度或进度超出样片范围时不会覆盖。缺少确认只读回核对，不重试写入。退出片库会取消未完成的请求。服务窗口按 Enter 停止后重进片库，应提示失败，不回退到旧快照或内置样片。不设置 `VIORA_DEBUG_PROVIDER` 时仍按原逻辑只读合成 VCS1 快照。Release 不编入该入口。

#### 可选：自动检查 Debug 窗口

在有交互桌面的 Windows 上，从仓库根目录执行。此命令会依次打开、关闭 Emby 和 Jellyfin 的自动检查窗口，自行启动回环服务，无需先运行 `--serve`。仅本仓库 `native/windows-android-tv` 草稿 PR 在 Windows CI 额外运行此检查。没有交互桌面时会明确报错，不将无窗口测试视为通过。需退出码为 0，且模拟 Emby 从「继续观看」重开后恰有一条 `VIORA_WINUI_HISTORY` 焦点恢复记录。

```powershell
dotnet build native/windows/Viora.Native.Windows.csproj -c Debug -p:Platform=x64 -r win-x64
if ($LASTEXITCODE) { throw 'WinUI Debug build failed' }
$app = (Resolve-Path 'native/windows/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/Viora.Native.Windows.exe').Path
dotnet run --file native/windows/tests/VerifyEmbyPlayback.cs -- native/core/target/release/viora_core.dll native/fixtures/media/loopback.mp4 --window $app
if ($LASTEXITCODE) { throw 'WinUI catalog smoke failed' }
```

入口只接受带检查逻辑的 Debug 构建，使用临时设置和服务器草稿。通过 WinUI 自动化调用按钮，检查两页合成片库的三行顺序、独立播放器窗口、静音解码帧，以及关闭播放器后焦点回到影片、退出片库后焦点回到入口。每个服务分别验证原生播放器从已保存的 250 ms 续播、由零开始、缺失和超出样片的进度不会写回。合法进度关闭时检查一次写入，并用同账号的新票据验证重新播放。Jellyfin 模拟服务器收到写入但延迟确认，用只读结果核对，不重复发送。帧服务器回调不证明画面已绘制；仍需人工检查可见画面、真实按键和鼠标操作。

#### 测试片库搜索：仅 Debug

完整加载上述模拟服务器片库后，点右上角搜索图标或按 Ctrl+F。输入片名后按 Enter 或点「搜索」才提交。只在本次窗口的完整测试片库内匹配，含前 20 行以外的内容。结果由 Rust 按完整匹配优先、再按原顺序子串匹配排列，最多 100 项。输入、提交和移动焦点不发起请求；更换测试服务、修改查询或刷新失败会撤销旧结果。

只有点击或用 Enter 激活标有「播放样片」的当前结果，才重新登录同一模拟服务、核对完整片库与指定电影的版本 2 并打开独立播放器。退出全窗口后，按 Backspace / Esc 返回原搜索结果；关闭时按片库规则同步有效的测试进度。其余电影及剧集仅显示完整片名和片库位置。搜索快照不保存登录凭据或播放票据。未接入真实服务器搜索、本地文件、VCS1、拼音、语音、多源合并或历史记录。

```powershell
dotnet run --file native/windows/tests/VerifySearch.cs -- native/core/target/release/viora_core.dll native/fixtures/media/loopback.mp4 --window $app
if ($LASTEXITCODE) { throw 'WinUI search smoke failed' }
```

省略 `--window $app` 只检查模拟服务与 Rust 排序、边界、账号隔离、激活前重新验证及请求中途取消。窗口检查用 UI Automation 输入、调用按钮，检查第 102 项、清空、无结果、第二页失败、恢复及切换服务，核对无额外请求。另一独立进程检查模拟 Emby 结果、改词取消、重复激活、解码帧回调、续播、Back 处理器、一次进度上报和焦点恢复。未模拟实体按键，不证明屏幕实际绘制、声音、输入法或真实服务。

#### 下载任务：仅 Debug 自动检查

沿用上面的 Debug 构建和 `$app`，从仓库根目录执行：

```powershell
dotnet run --file native/windows/tests/VerifyDownloadsFixture.cs -- native/core/target/release/viora_core.dll native/fixtures/media/loopback.mp4 --window $app
if ($LASTEXITCODE) { throw 'WinUI Downloads smoke failed' }
```

- `VIORA_WINUI_DOWNLOADS`：独立的离线进程，不启服务。验证文件丢失后不能播放，重新载入后有解码帧且焦点回到下载行。
- `VIORA_WINUI_TRANSFER`：另一个进程从空临时目录开始，用 WinUI 自动化点击「开始下载 → 暂停 → 继续下载 → 离线播放」。固定回环源在 200 响应的 1024 字节处等待；客户端暂停时取消读取、写入并复查断点。只有显式继续才用强校验标记请求后缀。Rust 校验响应与 EOF，完整样片通过 SHA-256 和文件读回后才能播放。关闭后核对焦点。
- `VIORA_WINUI_PAUSED`、`VIORA_WINUI_RESTART`：再开两个独立进程。第一个暂停后正常退出。第二个独占同一临时任务，只读恢复断点，不自动请求。点「继续下载」时重新核对任务、账号、服务器、影片、版本、强 ETag 和实际前缀，再检查离线解码帧与焦点。残留暂存文件、并发写入或前缀被替换均拒绝续传。

不带 `--window $app` 只测传输、并发及文件状态和重建任务对象，不证明进程重启或窗口可用。两种模式均不连接真实服务器或读取原版下载记录；不支持任意崩溃点恢复、后台队列或正式下载。

### 本地视频默认字幕

「设置 → 默认字幕」提供跟随片源、简体中文、繁体中文、英文、不显示。Windows 仅处理系统已识别的 Caption / Subtitle 文本轨。成功保存的偏好在下次接受本地片源时读取，取消选片不改变当前视频。跟随片源或找不到所选语言时不改系统默认；明确选中或关闭时仅初始化一次，之后可手动改选。图片字幕、搜索与加载外挂字幕、旧版设置导入不在此范围。

```powershell
dotnet run --file native/windows/tests/VerifySubtitles.cs -- native/core/target/release/viora_core.dll
$app = (Resolve-Path 'native/windows/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/Viora.Native.Windows.exe').Path
dotnet run --file native/windows/tests/VerifySubtitles.cs -- native/core/target/release/viora_core.dll --window $app
```

第二条在独立临时配置下用 WinUI 按钮保存英文与不显示，重新进入设置并检查本机合成字幕轨、提示事件、系统呈现模式和手动改选后的状态。提示事件本身不证明字幕可见；正式验收仍需用真实内封字幕人工确认画面、系统语言默认、字幕菜单与键盘焦点。

### 本地视频音轨切换

本地视频开始播放后，画面获得焦点时按 A 循环切换系统支持的音轨。按住不连切，组合键、弹窗和已聚焦的播放控件不抢键。每次打开本地片源都使用独立的 MediaPlaybackItem；默认字幕「跟随片源」不设置字幕轨，音轨从系统默认开始，手动切换不写入设置。测试服务器播放链路不变。

在交互式 Windows 调试会话中，使用上面的 Debug 可执行文件路径：

```powershell
dotnet run --file native/windows/tests/VerifyAudioTracks.cs -- --window $app
```

此检查只打开内嵌的合成双音轨样片，静音播放。依次按「跟随片源 → 不显示 → 跟随片源」重新打开，检查新片源的音轨默认值、系统播放/暂停按钮的焦点与自动化调用、A 键处理函数的修饰键与重复按键保护、原生音轨切换事件、选中索引、语言及切换后的播放进度。它不注入物理按键，不验证扬声器输出或像素。实机需另测 Tab 焦点、A 键、系统音轨菜单与听感，以及全窗口切换。

## 对照原版：Windows 导航和返回

对照 `lib/app/shell.dart`、`lib/app/app.dart`、`lib/app/input/intents.dart`、`test/focus_navigation_test.dart`。第三条命令只核对布局常量和导航决策，不能证明真实 WinUI 焦点已移动。请在 Windows 上分别用键盘和鼠标验收：

1. 在「设置」的快进步长行，依次按 ← →，只移动焦点，不改变已保存值。5 秒处再按 ← 进入「设置」导航项，→ 返回刚才的 5 秒按钮；30 秒处按 → 不绕回第一项。
2. 在导航栏按 Esc、Alt+← 或鼠标后退侧键，回到原内容；从内容再按一次回首页。长按 Esc 不应连退，首页返回不关闭窗口。移动到空页面后应能继续用导航键切页。播放器是单独窗口，按键规则见下。
3. 选中步长后立即移到另一选项或导航栏，保存回调不应把焦点拉回。用鼠标悬停、移开导航栏，确认它覆盖而不推挤内容，收起时恢复原焦点。

## 对照原版：播放器快捷键

- 播放期间单按 F 切换 WinUI 播放器的全窗口模式；长按只切换一次。全窗口下按 Esc 先退出全窗口，松开后再按 Esc 才关闭影片。使用的是 `MediaPlayerElement.IsFullWindow`，不是原版应用窗口的系统级全屏。Debug 窗口测试在暂停的合成样片上直接调用按键处理逻辑；实际键盘焦点和画面仍需人工验证。

- ↑ / ↓ 每次调整当前播放器音量 5 个百分点，长按连续调整；M 切换静音，长按只切换一次。调大音量会取消静音，调小或已经到上限时不会。滑块聚焦时保留方向键操作。只使用播放器的 0–100% 范围，不改系统音量；原版的额外音量增强、跨会话保存和浮层提示尚未接入。

- 对照 `lib/features/player/player_page.dart` 的 `_onKey`、`_holdDelta`、`_seekBy`，以及 `test/player_page_test.dart`。播放画面聚焦时，空格 / K / Enter 切换播放状态；← → 或 J / L 默认每次 10 秒，按住按时间加速；Shift + 方向左右键跳 60 秒；主键盘和小键盘 0–9 定位到总时长的 0%–90%。Ctrl + 方向左右键不跳转，字幕偏移尚未接入。
- 以最后一次键盘输入为准，800 ms 内只更新中央时间提示，到期才提交一次跳转。直接点按播放器（包括拖动进度条）、打开选择器、关闭或换源取消待提交目标。进入续播对话框时不拦截按键；按钮保留 Enter / 空格，滑块保留左右键。
- 时间提示参考原版 Windows 2240 设计宽度、0.6 最小缩放、44 号粗体等宽数字、36 × 20 内边距和 24 圆角，复用仓库 MiSans 700（小米，随包附带 `Assets/Fonts/MiSans-LICENSE.txt`）。使用低配深色底，不宣称与 Flutter 默认实时磨砂相同。当前仍用系统播放控件，未复刻原版完整控制层、小窗、首页等页面。自定义步长在新片源开始播放时采用最后成功保存的值；取消选择或续播弹窗不会改动当前影片的步长。
- 真机对照：使用同一 20 分钟测试片，窗口宽 960、1344、2240 逻辑像素各测一轮。按 5 后紧接 Shift + →，核对提示 11:00、最终只跳一次；再按 5 后立即拖动、关闭或换片，等待 1 秒不应跳回 10:00。另测全窗口和不同焦点下的按键路由、缩放、字体及遮挡；纯逻辑测试不能代替实机截图和操作录像。

## 续播边界

- 同一文件再次由用户选择，已有正进度时可选「继续播放」「从头播放」或「取消」。取消不换源。先收到实际 Playing 才保存，打开失败不能擦掉旧记录。播放中每 2 秒、暂停、跳转确认、换源和正常关闭时保存；退出窗口会等待排队写入。突然断电或强制结束仍可能丢失最近一次落盘后的进度。
- 每次打开都生成独立会话。播放器、计时器的旧回调不能覆盖新状态；自动采样的 0 不清进度。明确从头开始、J 键跳回 0 或正常播完才清记录。系统进度条的 0 采样没有明确用户来源，若要清记录请用「从头播放」。
- 仅使用 `%LOCALAPPDATA%\Viora.Native.Windows\Resume\v1`，每个文件用路径、大小、修改时间的 SHA-256 作键，内容仅为十进制毫秒。断点文件不含片名或原始路径；摘要不等于加密。改名或改动元数据一般会产生新键，旧记录可在关闭原生预览后清理。相同路径、大小、修改时间的替换文件无法区分。
- 本地写入依次执行，先刷新同目录临时文件再替换；写前检查记录自读取以来是否已变化。损坏记录不覆盖；锁冲突或写盘失败在当前窗口提示。未接入跨设备合并，也不保证磁盘无法写入时的退出保存。

## 观看记录：本地会话和调试样片

仅 Debug 且显式启用上述模拟 Emby 片库时，观看记录上方会按顺序显示「继续观看」和只读的「最近看过」。同一次登录分别读取两个列表；后者仅接收明确标记已看完的电影和单集（最多 60 项），按作品或剧集去重，不通过进度猜测是否完播，不发起播放请求。样片播放中关闭窗口，待进度上报后进入或刷新该页；重新选择时会重新登录、核对记录和片库，并用同一版本的最新进度播放。同账号下某一列表暂时不可用时，不影响另一列表；上次结果仅供查看并提示刷新，身份变更或授权失败清空两栏。仅模拟服务进程存活期间有效，不读取真实账号，也不导入本地历史。`--window` 的 Emby 已保存进度用例从此处重开并核对焦点。

- 只列本次打开原生主窗口后，能确认文件身份且首次进入 `Playing` 的本地视频。最多 32 项，最近的在前，同一路径重播移到首位。打开文件、弹窗取消、播放前报错、内置调试样片都不新增。进入播放状态不等于已看到首帧，之后出错也不撤回记录。
- 路径只保留在内存里，列表只显示文件名。点击或按 Enter 复用现有续播流程，并重新核对路径、大小和修改时间；信息不符时不自动打开新文件。同一元数据无法区分的替换仍受上述断点限制。关闭主窗口后列表清空，已保存的独立断点仍可用。不扫描磁盘，不导入稳定版或服务器历史。
- `VerifyResume.cs` 使用合成路径及临时断点验证模型。Windows 实机另测：同名不同目录视频 A → B → A，确认列表不串片，键鼠重开能续播、取消时保留原画面；从列表返回导航，再进页面，测试重开主窗口后记录清空和改动文件时拒绝重开。

## Windows 真机验收

1. 按 Ctrl+O 打开有声 H.264/AAC MP4，确认实际画面和声音。用 K 暂停 / 继续、J / L 前后跳 10 秒，再拖动系统进度条。短片越界不应出现负值。
2. 保持播放器窗口打开，在主窗口将步长从 10 秒改成 30 秒；取消选片时原视频应保留，未提交跳转应清除，后续仍用 10 秒，成功打开新视频的首次 ← / → / J / L 应使用 30 秒。连续更换两份文件，旧回调不得覆盖新状态，也不应混音。Esc 先退出全窗口，再关闭视频；随后可重开。打开后马上关闭窗口，确认进程退出、文件可改名。
3. 选择损坏、不可读或不支持的文件，应显示原因、处置建议与错误类别或 HRESULT。再次打开有效 MP4 验证恢复。另测 HEVC、HDR、音轨与字幕矩阵，记录机器和系统解码器，不以文件扩展名推定兼容性。
4. [MediaPlayer](https://learn.microsoft.com/windows/apps/develop/media-playback/play-audio-and-video-with-mediaplayer) 的 MediaOpened 表示媒体已打开，**不是可见首帧**。调试输出仅供本地定位，不包含路径、片名或凭据，不是性能检查器的 JSONL 输入。不得据此报告首帧、硬解比例或能耗。
5. 播放超过 15 秒、暂停、关闭并重开，验证「继续播放」位置及「从头播放」重置；取消选择或续播弹窗时检查旧画面。快速切换 A → B → A，检查前一轮的结束、错误和跳转回调不串台。用同一文件开两个窗口，检查旧窗口写入冲突有提示。

### 收藏只读预览

仅在上述 Debug 模拟 Emby 环境开启「收藏」测试页。每次进入或刷新只使用一次模拟登录；服务必须提供总数、有效电影或剧集以及明确的收藏标志。按原始条数翻页后由 Rust 对整批分组，不能用部分结果覆盖完整列表。最多 10 页，每页 100 条和 256 KiB，整批分组字段不超过 256 KiB，翻页总时限 10 秒。失败不冒充空收藏；同一账号临时不可用时可保留当前页面的上次结果并提示。

测试服务提供跨页电影副本及同编号剧集。仅展示分组后的本地渐变占位海报，不下载图像、不进入详情、不发播放请求、不修改收藏。尚未覆盖正式账号、按家长控制过滤、繁简转换或真机键鼠验收；既有 Release 入口保持不变。

### 隔离的原生 HTTPS 片库首页试验

`NativeHttpsSession` 不接入 UI。普通 Debug 和 Release 不编译它；Windows Debug 仅在显式设置
`-p:VioraNativeHttpsFixture=true` 后编译，Release 即使传入该开关也排除。试验客户端只接受
字面地址 `https://127.0.0.1`（可带端口和简单反代前缀），不解析主机名，也不连接非回环地址。
该限制检查的是地址，不会判断本地端点或输入凭据是否属于真实服务；下述验证器自行启动临时 TLS
模拟服务，只发送固定的合成账号和密码，不接入真实服务或账号。
登录前先确认模拟服务身份；每次登录使用随机、预览专用的 DeviceId，不沿用稳定版设备身份。
离开只撤销本地会话，既不向服务端发登出请求，也不写回播放或收藏。片库只读首个有界分页，
不会自动重试或跟随重定向。

在一次性 Linux 进程中验证自带的 TLS 模拟服务（证书只用于此命令的信任环境，不安装到系统）：

```bash
umask 077
scratch="$(mktemp -d)"
trap 'rm -rf -- "$scratch"' EXIT
cargo build --locked --offline --release --manifest-path native/core/Cargo.toml
dotnet run --file native/windows/tests/VerifyNativeHttpsSession.cs -- --prepare "$scratch"
SSL_CERT_FILE="$scratch/trust.pem" SSL_CERT_DIR="$scratch/empty" \
  dotnet run --file native/windows/tests/VerifyNativeHttpsSession.cs -- "$scratch" native/core/target/release/libviora_core.so
```

此检查覆盖默认 Linux TLS 验证、真实 IPv4 回环请求和模拟身份/片库范围，不证明 Windows
Schannel、实际媒体服务兼容性或日常 Release 可用性。

同一显式 Debug 开关会编译独立的 `NativeHttpsFixtureWindow` 与会话协调器，但目前没有启动入口，
不会出现在首页、设置或既有合成播放窗口。组件不提供网址或凭据输入；将来只能由独立测试宿主注入
已知的回环会话和预期的模拟服务身份。验证请求只有非机密客户端标识，不发送密码、令牌、Cookie，
也不发登录 POST。验证完成后展示规范地址和服务类型，只有另一次明确操作才发出固定合成账号的登录。
登录可能在测试服务端产生临时会话；窗口只读第一个有效片库的第一页，不重试、不回退到其他片库，
不播放、不写入收藏或进度。关闭或 Esc 取消请求并撤销本地会话，之后不再展示迟到的结果。
普通 Debug 及任意 Release 均不编译该组件。

用 `dotnet run --file native/windows/tests/VerifyNativeHttpsFixtureCoordinator.cs` 可在支持
.NET 10 的环境运行状态回归。这里用会延后完成的内存模拟调用验证顺序、所有权和关闭行为，
不启动 WinUI 窗口，也不证明 Windows TLS、真实登录、物理键盘或片库画面。本窗口未接入现有
可自带证书的解码验证，也不新增对系统证书或私钥的信任设置。

## 媒体服务器（Rust 引擎）

用 `-p:VioraEngine=true -p:VioraEngineBindings=<C# 绑定目录> -p:VioraEngineDll=<viora_engine.dll>` 构建时（Debug 和 Release 都可以；旧名 `VioraEngineTrial=true` 仍然有效），首页、资源库、收藏、观看记录、搜索、下载、设置和详情页都由 Rust 引擎（`native/engine`）提供数据，版式照稳定版（`ShellWindow.Engine*.cs`、`EngineHomeSurface.cs`、`EngineRowsPage.cs`、`EngineListPage.cs`、`EngineForm.cs`）；再加 `-p:VioraMpvDir=<目录>` 时用 libmpv 播放（`Mpv/`）。CI（native-engine.yml 的 windows-trial）发布带引擎的 Release 并启动 20 秒，产物 `viora-windows-release-with-engine`。不带这些参数构建时界面和以前一样。

### 引擎部分的结构

`EngineTrial/` 是界面和引擎之间不碰 WinUI 的一层：`EngineTrialSession*.cs`（登录、多台服务器、首页、搜索、下载、同步、播放汇报）、`EngineSettings.cs`、`PlayerRules.cs`（选集、资源排序、文字格式等规则）、`DesktopNetwork.cs`（系统代理、播放缓存）。密码和登录会话存在 Windows 凭据管理器，引擎的 SQLite 里没有；重启后先用保存的会话登录。首页每一行各自读取、各自显示：「继续观看」和「最近入库」合并所有服务器，推荐行来自 TMDB。引擎每 10 秒向服务器汇报播放进度，关闭播放时发送停止。未指定 VioraRelease=true 的引擎预览包只支持自定义 latest.json 更新地址。

默认不编译，主界面和现有测试不受影响。需要引擎 DLL 和 uniffi-bindgen-cs（v0.12.1+v0.32.2）生成的 C# 绑定：

```powershell
cargo +1.100.1 build --locked --offline --release --manifest-path native/core/Cargo.toml
cargo +1.100.1 build --locked --release --manifest-path native/engine/Cargo.toml
cargo install --locked uniffi-bindgen-cs --git https://github.com/NordSecurity/uniffi-bindgen-cs --tag v0.12.1+v0.32.2
Push-Location native/engine; uniffi-bindgen-cs --library target/release/viora_engine.dll --out-dir target/bindings/cs; Pop-Location
dotnet build native/windows/Viora.Native.Windows.csproj -c Debug -p:Platform=x64 -r win-x64 -p:VioraEngineTrial=true `
  -p:VioraEngineBindings="$PWD/native/engine/target/bindings/cs" -p:VioraEngineDll="$PWD/native/engine/target/release/viora_engine.dll" -o out
.\out\Viora.Native.Windows.exe
```

不需要 WinUI 的逻辑部分由 `tests/EngineTrial` 对本机假服务器测试，任何系统都能跑：`native/windows/tests/EngineTrial/run.sh`。CI 的 `windows-trial` 任务编译上面的 Debug 程序、启动确认不崩、逐页截图（`viora-windows-shots`），并上传为 `viora-windows-engine-trial`。

### Windows 播放画面和首页预告

播放器的「更多 → 媒体信息」显示解码方式、D3D11 呈现路径、丢帧和最近两秒的单帧平均耗时。
「绘制」包含 mpv 的定时等待，「提交」包括 GL 提交及必要的纹理复制，「呈现」包含垂直同步。
这些值来自渲染线程的时钟。评估显卡时还要对照分辨率、实际解码器、丢帧数和 GPU 利用率。

| `VIORA_MPV_PRESENT` | 路径 |
| --- | --- |
| 未设置或 `direct` | ANGLE 直接画到交换链后缓冲，绑定失败时转为复制 |
| `copy` | 在同一设备上先画到独立纹理，再提交复制 |
| `finish` | 先等待 GL 完成，再复制。用于与旧路径对比 |

更改变量后重新打开播放器。日志中查找 `stage=render` 可确认路径、回退和失败码。
在 Windows 上运行下面的命令可用打包时同一组 DLL 测试动态色块、暂停跳转、滤镜初始化、缩放和缓冲区释放。

```powershell
dotnet run --project native/windows/tests/MpvRender/MpvRender.csproj -c Release -p:VioraMpvDir="C:\Viora\mpv"
```

「更多 → 画面增强」中的选项默认关闭，在本机保存，下次打开播放器生效。可以在「更多 → 媒体信息」查看当前设备、输出状态和回退原因。

| 选项 | 生效条件与限制 |
| --- | --- |
| 自动切换 Windows HDR | 播放实际解码为 PQ 或 HLG 的视频时，检测窗口所在屏幕。系统确认开启 HDR 后，切换到 10 位 PQ / BT.2020。转到 SDR、跨屏或正常退出时恢复由当前进程开启的 HDR，保留用户原先开启的 HDR。系统拒绝切换、复制屏幕无法区分目标、软件渲染或 10 位输出失败时，保留 SDR 输出。进程被强杀时可能需要手动恢复。 |
| RTX 视频超分 | 仅放大 SDR 视频。需要用 NVIDIA RTX 适配器渲染，并在 NVIDIA 应用中启用视频超分。双显卡电脑可在 Windows 的图形设置里为 Viora 指定高性能显卡。界面显示驱动是否接受请求，实际工作状态以 NVIDIA 指示器为准。 |
| 时域插帧 | 使用显示器刷新率和 mpv 显示同步，对相邻帧按时间插值。未获取到刷新率时保持普通播放。快速运动可能出现重影。没有使用光流或 AI 生成新帧。 |
| 高质量放大、HDR 转 SDR | 高质量放大使用 EWA Lanczos Sharp。Möbius 色调映射用于 SDR 输出时压缩高光。 |

在 Microsoft Basic Render Driver 或 WARP 上，默认使用双线性缩放和简化渲染，以减少 CPU 开销。

「弹幕 → AI 弹幕防遮挡」即时生效，默认关闭。有可见弹幕时每秒最多采样四次，GPU 将画面缩到 192×192，再由 Windows ML 在本机运行 PP-HumanSeg。无需账号或联网。优先选择空闲轨道，遮挡时保留最长的可见文字片段。切源、跳转和关闭弹幕都会清除旧结果，超过 750 毫秒的识别结果会失效。快速运动或人物过小时仍可能发生遮挡。

模型、来源与许可在 `Mpv/Models`。可用 `dotnet run --project native/windows/tests/PersonMask/PersonMask.csproj -c Release` 验证本地推理。物理显卡测试时，可将环境变量 `VIORA_MPV_REQUIRE_RTX` 设为 `1`，要求上面的 MpvRender 测试实际通过 NVIDIA 驱动扩展。HDR 测试使用模拟显示器和真实的离屏交换链，不改变运行测试的电脑的显示设置。

「设置 → 播放 → 首页静音预告片」默认关闭。开启后，在首页停留于 Emby 或 Jellyfin 电影时，只查该账号媒体库里的本地预告。
服务端需提供明确的本地视频信息及 HTTP 分段读取。单次预览最多 15 秒或 24 MiB，不上报观看进度。
滚动、失焦、切换影片或打开播放器会停止预告。服务端缺少文件信息或 Windows 无法解码时，首页保留原海报。

### 媒体服务器连播、双字幕和弹幕

以下选项适用于 Windows 随包的 mpv 播放器。下一集优先匹配本集的分辨率和动态范围，未找到时保留服务器默认版本。同一账号、同一系列内，播放器会按语言和轨道信息恢复手选音轨及主副字幕，明确关闭的字幕保持关闭。

- 在「字幕 → 在线搜索」或「导入字幕文件」里选主字幕或副字幕。副字幕需要文字轨，不能与主轨重复。可分别调整大小和延迟。只想看副轨时选「仅显示副字幕」。
- 「字幕 → 本机 AI 翻译」默认关闭。先选择文字主字幕，再填写本机服务端口和已加载的模型名称。服务需接受发往 `http://127.0.0.1:<端口>/v1/chat/completions` 的无鉴权、非流式请求。Viora 逐句发送当前字幕，不附带片名、视频或播放地址。请使用自己信任的本地服务。译文占用副字幕位置，过期结果会丢弃。模型跟不上播放速度时可能漏行。关闭翻译恢复原副轨，切集或换轨需重新开启。
- 「弹幕 → 重新自动匹配」仅本次跳过手选记忆，保留本季偏移。手选成功后才替换原选择。合并弹幕超过 64 MiB 时尝试只取当前来源，成功后来源名称会标明「仅当前来源」。
- 下一集预读会在当前集卡顿时让出带宽。符合条件的分段视频最多保留 1 MiB 文件头，最多一集。只有账号、版本、地址、请求头和文件信息匹配时才尝试交接。普通预热、转码和缺少强 ETag 的视频不能直接复用文件头。

排查切集等待时，在日志中查找 `operation=preload`。预读完成的 `prefixBytes` 表示准备好交接的大小，`stage=handoff` 且 `outcome=hit` 的 `copied` 表示实际交付的大小。对同一 `loadTick`，`stage=startup` 的 `firstFrame` 沿用从文件就绪到 mpv 恢复播放的间隔，`stage=present` 单独记录文件就绪后首次收到新帧并提交给 DXGI 的时间。两者都是毫秒，呈现提交无法代替屏幕实拍测量。

### 键盘定位和复看

| 操作 | 默认按键 |
| --- | --- |
| 查看快捷键、修改或关闭临时加速键 | 问号或 F1 |
| 在进度、音量和画面间切换焦点 | F6 |
| 跳到具体时间 | Ctrl + G，可输入秒数、分秒或时分秒，最多三位小数。也可按 Shift 拖动进度条 |
| 临时加速 | 按住 H，松开或离开播放器后恢复原速 |
| 循环片段 | B 标记开始，再按 B 标记结束，第三次按 B 退出。Shift + B 可清除标记 |
| 暂停后查看上一帧、下一帧 | 逗号、句号 |
| 保存 PNG 视频帧 | Ctrl + S 选择保存位置，截图不含字幕、弹幕或播放控件 |

鼠标和键盘共用一份预览图预算。资源日志里的 `artwork.previewPixels` 统计正在解码和仍在使用的像素数，每个播放源合计最多 24 × 1024 × 1024 像素。内存紧张时只显示时间。诊断内存增长时还要对比进程实际的私有内存与句柄数。

「字幕 → HDR 字幕亮度」可分别设置文字、图形和翻译副字幕。选 100% 可单独恢复，重置会同时恢复三项。只有呈现 HDR10 时才调节，HDR 片源映射到 SDR 时保持原样。左侧文字给出相对亮度预览，实际效果取决于屏幕和字幕编码。图形字幕要求播放内核能解码该轨道。

### 离线附件、批量下载与追更

- 下载单个版本时可选择外挂文字主副字幕和弹幕。可用附件会随本地视频播放，失败后可在下载页补下。删除任务时只清理属于该任务且内容仍匹配的附件。
- 剧集详情中的「批量下载」可选「本季未看」或「从本集开始」。清单会显示已有任务与可用空间，确认前可取消勾选。批量任务下载视频，字幕和弹幕在单集下载时选择。
- 从收藏或观看记录进入「追更日历」，查看入库、播出、待看和缺少日期的剧集。入库时间按本地时区换算，播出日保留来源日期。打开时先读本机记录，需要时点「更新剧集」。批量已看会先列出剧集和对应服务器，确认后再写回。
