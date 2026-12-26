# Viora 双端原生迁移：验收与发布边界

[原生代码审查、压力测试和排障步骤](native-review.md) 记录了基于 `c8d2b89` 的风险、实测范围和数据库回退条件。

对照基线：`a7de4793a8e7e48f73472f21e0f8b6ad7f307ddd`（0.17.9-beta3）。原生分支：`native/windows-android-tv`。原 Flutter 构建只作为功能与性能对照；在原生两端都通过验收前，不从稳定发布线删除。

## 先跑通一条播放链，再拆 Flutter

- Windows：WinUI 3 管窗口、焦点和播放界面。先验证系统播放器在目标媒体矩阵上的直接播放、硬解、字幕和音轨；不达标的格式保留隔离的引擎后备，不重复实现解码。
- Android TV：Kotlin 原生界面，优先复用仓库已有的 Media3 播放能力。用原生视频 Surface 输出，遥控器验证包括焦点记忆、长按、返回层级；亮度、字幕、Dolby Vision 和音频回退都必须真机验证。
- 两端共享 Rust 业务核心与契约，不共享 UI 运行时，也不经 ABI 传输视频帧。用可读的契约固定身份、毫秒单位、事件顺序、错误与取消语义；平台只适配窗口、焦点、原生解码和系统生命周期。界面与输入按 [旧版逐端验收](native-ui-parity.md)。
- 播放流程：选中设备/剧集 → 解析播放地址 → 首帧 → 暂停、跳转、音轨/字幕 → 切换来源且续播 → 退出并回写进度。一次点选只建立一个有效会话；切换来源或退回时，旧播放器的回调不得覆盖新会话。

## 不允许“能打开”就算完成

| 阶段 | 用户可验收结果 |
| --- | --- |
| 1. 独立启动 | 两端原生构建不调用 Flutter SDK，不打包 Dart 或 Flutter 引擎；稳定工作流不变 |
| 2. 播放闭环 | 本地固定片源进首帧；暂停、跳转、关闭和再次打开正确。再覆盖播放鉴权、设备选择及掉线恢复 |
| 3. 功能对照 | Emby / Jellyfin / Plex / 飞牛，聚合/搜索，历史/继续观看，字幕和音轨，片头片尾、弹幕、家长控制、配置同步、更新；Windows 小窗/快捷键，TV 遥控器/切帧率 |
| 4. 稳定性和包装 | 真实 Windows 与 Android TV 上跑离线、弱网、重复输入、后台/前台、升级与回退。能读旧配置但测试时不写现用配置或覆盖稳定安装 |
| 5. 移除 | 端到端验收通过后，才在原生分支移除旧 Flutter 源与专属构建依赖；发布由独立流程处理 |

## 基准与可定位的错误

- 比较同一台设备、相同片源、同一电源和显示设置；记录解码路径、包版本与设备、冷/热启动分组。以相同系统状态交错运行两版，报告中位数与 P95，不把单次快结果当结论。
- 采集启动到可交互、按遥控器到焦点更新、播放请求到首帧、掉帧/重缓冲、空闲与播放 CPU/GPU、同等时间窗能耗。把离线算法基准和真实播放分开；不靠加缓存或换机器制造与原版的差异。
- 日志统一字段：`operation`、`sessionId`（随机标识）、`stage`、`elapsedMs`、`outcome`、`errorCode`、`engine`。不记原始 URL、Token、请求头、片名或账号。优先区分来源鉴权、连通性、媒体格式不支持、解码失败、取消和写回失败；面向用户显示下一步，而不是只报「播放失败」。

参考：[Android TV 播放器和遥控输入](https://developer.android.com/media/media3/ui/androidtv)、[ExoPlayer 能耗说明](https://developer.android.com/media/media3/exoplayer/battery-consumption)、[WinUI MediaPlayerElement](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.controls.mediaplayerelement)。

### Flutter 退出门槛

`python3 scripts/native/verify_artifact.py android-tv <native.apk>` 或
`python3 scripts/native/verify_artifact.py windows <app-directory-or-zip> --windows-exe Viora.Native.Windows.exe`
会在预期原生入口缺失、产物为空或存在已知 Flutter 引擎及资源标记时失败。Windows 原生 Viora 应用目录还必须在根目录包含非空的 App.xbf、PlayerWindow.xbf 和 Viora.Native.Windows.pri，不能用改名、嵌套副本或通用的 resources.pri 替代。检查采用同一目录结构的 ZIP 或 MSIX 时，可以加上 `--require-winui-xbf`。此检查基于文件列表，不替代签名、安装、功能和真机验证。

### 本地文件冒烟

用 `sh scripts/native/make-smoke-clip.sh viora-smoke.mp4` 生成 12 秒 H.264 / AAC 测试片（需要 FFmpeg，不覆盖现有文件）。拷到隔离测试机，无需媒体账户、订阅或互联网。播放后确认画面在动且有测试音，暂停、继续、前后跳转；取消打开不得换掉已播文件；关闭后再打开确认没有来自上一轮的错误或状态。再用损坏文件验证错误可见，不把它误判成「播放成功」。这段 240p 片只用于功能冒烟，不拿来推断 4K、HDR 或能耗。
