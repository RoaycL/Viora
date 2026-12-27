# 02 · 原生工程结构

## 应用入口

| 范围 | 源码及职责 |
| --- | --- |
| [Android](../native/android-tv/) | 同一 APK 的 `MainActivity` 根据设备类型和手动偏好分流。手机和平板进入 `MobileActivity`，电视正式包进入 `EngineTvActivity`。预览 TV 另保留本地播放入口。 |
| [Windows](../native/windows/) | `Viora.Native.Windows.csproj` 以 `VioraEngine=true` 构建完整的 WinUI 应用。`ShellWindow` 管窗口、页面和键鼠输入，`Mpv` 管播放器。 |
| [共享引擎](../native/engine/src/) | Rust 负责服务端通信、片库索引、元数据聚合、播放进度、离线下载、配置同步和更新。Kotlin 和 C# 由同一版本的 UniFFI 元数据生成。 |
| [规则与 ABI](../native/core/src/) | 搜索、归组、播放规划、进度及字幕等基础规则，包含 C 接口与 Android JNI 适配。 |
| [共享资源](../assets/) | Windows 使用的字体、图标及授权文件。Android 的资源和 FFmpeg JNI 库随原生模块维护。 |

平台播放器处理解码、视频输出、音频轨、手势和遥控器事件。引擎通过结构化参数和回调交换状态，视频帧留在平台播放器中。

## 配置和数据

- [模型](../native/engine/src/models.rs)定义媒体条目、播放源和音视频轨。[存储](../native/engine/src/store.rs)管理 SQLite 架构、账户、设置及待补报进度。凭据由平台凭据库保管。
- [索引](../native/engine/src/index.rs)区分服务器和账户。搜索与首页先显示已有结果，网络返回时继续更新。恢复滚动位置需要同时识别来源和媒体条目。
- [旧配置](../native/engine/src/legacy.rs)与[旧媒体](../native/engine/src/legacy_media.rs)读取原有 XML / JSON。保留旧偏好键和凭据库格式，升级无需启动旧运行时。详见[验收说明](22-native-migration.md)。
- [应用更新](../native/engine/src/update.rs)按版本、渠道、平台和处理器选择安装包。正式构建默认检查 GitHub，允许使用自定义清单。预览构建与正式渠道隔离。

## 构建与发布

版本由根目录 `VERSION` 和 `release-channel` 共同决定。构建入口见[原生工作流](../.github/workflows/native-engine.yml)，打包和上传见[发布工作流](../.github/workflows/release.yml)。编译绑定和原生库时须使用同一份源码，避免客户端调用过期接口。

原有 Dart 模型与接口设计可通过 `git show 376fe4d:docs/02-architecture.md` 查看。
