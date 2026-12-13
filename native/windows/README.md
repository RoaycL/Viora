# Viora Windows 本地播放预览

首条独立链路：WinUI 3 选文件 → Windows MediaPlayer → MediaPlayerElement。它不读写原版配置、不接入稳定版安装或更新，不要求 Flutter。**只验证本地播放，不是原版的功能替代。** 可在重选本地文件时恢复上次进度。尚未接入服务器、跨端播放记录、弹幕、外挂字幕或 mpv 回退。

## 构建与运行

在 Windows x64 上安装 .NET 10 SDK（下方单文件测试要求 10.0.300+）和 Visual Studio 2026 的 WinUI 开发工具及 Windows 11 SDK 10.0.26100。使用支持期内的 Windows，项目最低目标为 10.0.19041。在仓库根目录执行 PowerShell：

```powershell
$project = '.\native\windows\Viora.Native.Windows.csproj'
dotnet build $project -c Release -p:Platform=x64
if ($LASTEXITCODE) { throw 'WinUI build failed' }
$out = Join-Path $env:TEMP ("Viora-native-" + [guid]::NewGuid())
dotnet publish $project -c Release -p:Platform=x64 -r win-x64 --self-contained true -o $out
if ($LASTEXITCODE) { throw 'WinUI publish failed' }
& (Join-Path $out 'Viora.Native.Windows.exe')
```

这里的 publish 只输出到全新本地目录。项目使用 [Windows App SDK WinUI 2.7.2](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.WinUI/2.7.2)、[非打包部署](https://learn.microsoft.com/windows/apps/package-and-deploy/unpackage-winui-app) 和 [自包含运行时](https://learn.microsoft.com/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)；移动时保留整个文件夹，不只复制 exe。系统媒体功能、所需解码器及 Visual C++ 运行库不由该命令安装。Windows N 版本需检查「媒体功能包」。

纯 C# 测试可在 Linux / macOS / Windows 执行，无需 WinUI。第一条验证实际跳转算法和边界，不验证服务端上报；第二条使用临时目录验证会话代次、写盘、重新读取、并发冲突和错误处理，不访问用户的播放记录。

```sh
dotnet run --file native/windows/tests/VerifySeek.cs -- native/fixtures/playback-contract-v1.json
dotnet run --file native/windows/tests/VerifyResume.cs
```

## 续播边界

- 同一文件再次由用户选择，已有正进度时可选「继续播放」「从头播放」或「取消」。取消不换源。先收到实际 Playing 才保存，打开失败不能擦掉旧记录。播放中每 15 秒、暂停、J/L 跳转、换源和正常关闭时保存；退出窗口会等待排队写入。突然断电或强制结束仍可能丢失最近一次落盘后的进度。
- 每次打开都生成独立会话。播放器、计时器的旧回调不能覆盖新状态；自动采样的 0 不清进度。明确从头开始、J 键跳回 0 或正常播完才清记录。系统进度条的 0 采样没有明确用户来源，若要清记录请用「从头播放」。
- 仅使用 `%LOCALAPPDATA%\Viora.Native.Windows\Resume\v1`，每个文件用路径、大小、修改时间的 SHA-256 作键，内容仅为十进制毫秒。没有历史列表，不记片名或原始路径；摘要不等于加密。改名或改动元数据一般会产生新键，旧记录可在关闭原生预览后清理。相同路径、大小、修改时间的替换文件无法区分。
- 本地写入依次执行，先刷新同目录临时文件再替换；写前检查记录自读取以来是否已变化。损坏记录不覆盖；锁冲突或写盘失败在当前窗口提示。未接入跨设备合并，也不保证磁盘无法写入时的退出保存。

## Windows 真机验收

1. 按 Ctrl+O 打开有声 H.264/AAC MP4，确认实际画面和声音。用 K 暂停 / 继续、J / L 前后跳 10 秒，再拖动系统进度条。短片越界不应出现负值。
2. 再打开选择器后取消，原视频应保留。连续更换两份文件，旧回调不得覆盖新状态，也不应混音。Esc 先退出全窗口，再关闭视频；随后可重开。打开后马上关闭窗口，确认进程退出、文件可改名。
3. 选择损坏、不可读或不支持的文件，应显示原因、处置建议与错误类别或 HRESULT。再次打开有效 MP4 验证恢复。另测 HEVC、HDR、音轨与字幕矩阵，记录机器和系统解码器，不以文件扩展名推定兼容性。
4. [MediaPlayer](https://learn.microsoft.com/windows/apps/develop/media-playback/play-audio-and-video-with-mediaplayer) 的 MediaOpened 表示媒体已打开，**不是可见首帧**。调试输出仅供本地定位，不包含路径、片名或凭据，不是性能检查器的 JSONL 输入。不得据此报告首帧、硬解比例或能耗。
5. 播放超过 15 秒、暂停、关闭并重开，验证「继续播放」位置及「从头播放」重置；取消选择或续播弹窗时检查旧画面。快速切换 A → B → A，检查前一轮的结束、错误和跳转回调不串台。用同一文件开两个窗口，检查旧窗口写入冲突有提示。
