# 08 · 播放器

## 1. 内核策略

| 平台 | 默认 | 备用 | 切换时机 |
| --- | --- | --- | --- |
| Windows | mpv（`media_kit`） | — | — |
| Android TV | ExoPlayer（Media3） | mpv | ① 用户在设置中改默认；② 按资源手动"用 mpv 播放"；③ ExoPlayer 起播失败（不支持的编码/封装）自动回退一次；④ 资源含 ASS 特效字幕且用户开启"ASS 优先 mpv" |

## 1.1 实现（M2）

| 部分 | 位置 |
| --- | --- |
| 内核接口 `PlayerEngine` / `EngineState` / `EngineTrack` | `lib/player/engine.dart` |
| mpv 内核 | `lib/player/mpv_engine.dart`（media_kit） |
| ExoPlayer 内核（Dart 侧） | `lib/player/exo_engine.dart`：MethodChannel `viora/exo`、EventChannel `viora/exo/events`、PlatformView `viora/exo-view`（Hybrid Composition） |
| ExoPlayer 内核（原生） | `android/app/src/main/kotlin/com/viora/viora/exo/`：`ExoController`（播放器、轨道、事件）、`ExoPlugin`（通道、PlayerView、自动帧率） |

- **画面**：PlayerView 使用 SurfaceView，以 Hybrid Composition 嵌入 Flutter，SurfaceView 直接参与系统合成，HDR10 / HLG / 杜比视界可直通到电视；Flutter 的 OSD 叠在上面。PlayerView 设置为不可聚焦，遥控器按键始终由 Flutter 处理。
- **网络**：`DefaultHttpDataSource` 设置播放 UA、请求头，允许跨协议重定向（https → http 的网盘直链）。
- **音频直通**：由 ExoPlayer 根据 HDMI 能力（AudioCapabilities）自动选择 AC3 / EAC3 / DTS / TrueHD 直通。
- **自动帧率**：拿到视频帧率后，在同分辨率的显示模式里选刷新率等于帧率（或整数倍）的一项，设置 `preferredDisplayModeId`；退出播放恢复。开启时关闭 ExoPlayer 自带的 `Surface.setFrameRate`，避免冲突。
- **回退**：ExoPlayer 报解析 / 解码 / 音频输出类错误（错误码 3xxx、4xxx、5xxx），或所有音轨 / 视频轨都不被设备支持（否则会静音或黑屏继续播）时，"自动"模式下换 mpv 从当前位置重试一次。网络错误不回退。
- **语言偏好**：音轨优先 zh / chi / zho / cmn / yue，字幕优先中文。

## 1.2 起播加速与预加载（v0.6.0）

| 手段 | 时机 | 作用 |
| --- | --- | --- |
| 播放信息缓存 | 详情页查资源、首页「继续观看」焦点停留 0.8 秒 | 起播时不再请求 PlaybackInfo（经反代一次约 1.5~2 秒），3 分钟内有效；同一条目并发请求合并 |
| 视频预热 | 详情页默认版本、「继续观看」焦点停留 | 读片头 1MB、片尾 256KB（MKV Cues / MP4 moov）、续播位置附近 1MB，唤醒服务器硬盘、解析网盘 302 直链、建立反代回源；同一版本 5 分钟内只预热一次 |
| 下一集预加载 | 剧集播放到 85% | 提前拿到下一集并预热，播完直接跳转 |
| 并行起播 | 进入播放页 | 创建播放内核、取条目信息、取播放信息同时进行 |
| ExoPlayer 起播缓冲 | Android | bufferForPlayback 1 秒（默认 2.5 秒），卡顿后 2.5 秒（默认 5 秒） |

设置 → 播放 →「播放预加载」可关闭（会多用少量流量）。实现：`lib/player/preload.dart`。

v0.17.8 起（播放性能）：

| 手段 | 平台 | 作用 |
| --- | --- | --- |
| `hr-seek-framedrop=yes` | mpv | media_kit 默认 `no`：精确跳转时关键帧到目标之间的帧都要完整解码输出。改回 mpv 默认后续播起播、拖动、跳片头更快（4K HEVC 关键帧间隔长时差一两秒），落点不变 |
| 画面纹理按屏幕分辨率 | mpv（Windows） | media_kit 默认按片源分辨率建纹理。片源比屏幕大（1080p / 2K 屏看 4K）时，按「填满」所需大小、保持比例让 mpv 直接输出到屏幕分辨率（多显示器取最大的一块），缩放和 HDR 色调映射的像素量降到 1/4 左右，掉帧更少。实现：`MpvEngine.textureSizeFor` |
| 系统代理提前读 | mpv（Windows） | 读注册表要起 `reg` 进程，创建内核时就开始读，和取播放信息并行，不再占起播时间 |
| 杜比视界 P7 → HDR10 基础层 | ExoPlayer | Media3 不会把 P7 交给 HEVC 解码器，没有能解 P7 的杜比视界解码器（或电视不支持杜比视界）时会判定不支持、回退到 mpv（只能 SDR）。现在改用 HEVC 解码器只解基础层，按 HDR10 直通；媒体信息里显示「HDR10（杜比视界 P7 基础层）」。解码出错仍回退 mpv。P5 不受影响（基础层不兼容，仍按原逻辑）。实现：`android/.../exo/DolbyVisionRenderers.kt` |

v0.17.8 起（播放功能，对标 Infuse 等）：

| 功能 | 位置 | 说明 |
| --- | --- | --- |
| 睡眠定时 | 播放设置 → 睡眠定时 | 15 / 30 / 45 / 60 / 90 / 120 分钟后暂停，或「本集播完」后停下、不进下一集（片尾也不倒计时）。按分钟的定时连播下一集时接着算，退出播放即取消。实现：`lib/player/sleep_timer.dart` |
| 音画同步 | 音轨菜单 → 音画同步 | ±3 秒（正数 = 声音推后）。Windows 用滑块（50 毫秒一档），电视按档调。按设备保存（和音响 / 回音壁有关），不跨设备同步。mpv：`audio-delay`；ExoPlayer：给音频时钟加偏移（`OffsetAudioSink`），音频直通也有效，隧道播放时不生效 |
| 播放统计 | 媒体信息 | 增加丢帧数；mpv 显示实际的解码方式（`hwdec-current`：硬解 · d3d11va / 软解），ExoPlayer 原来就显示解码器名 |
| 章节 | 播放设置 → 章节 | 服务器的章节列表（去掉片头片尾标记，至少 2 个才显示），选中跳转，当前章节打勾。实现：`lib/player/chapters.dart` |
| HDR 字幕亮度 | 字幕菜单 → HDR 字幕亮度 | 100% / 85% / 70% / 55%，只对 HDR / 杜比视界片源生效（白色字幕在 HDR 画面上常刺眼），按设备保存。mpv：调 Flutter 字幕的文字颜色；ExoPlayer：给字幕视图加颜色滤镜，RGB 按比例调暗，字幕自带的颜色（ASS 等）也有效（`SubtitleStyle.kt`） |
| 解码方式 | 播放设置 → 解码方式（mpv） | 硬解 / 软解切换，立即生效，按设备保存。硬解花屏、绿屏的片源可以改软解 |
| 进度条缩略图 | Windows 悬停 / 拖动进度条；电视快进快退 | 服务器生成了缩略图才有（Jellyfin 10.9+：媒体库开启 trickplay；Emby：开启「缩略图提取」/ 预览图）。Jellyfin 按需下载用到的拼图（`/Videos/{id}/Trickplay/{宽}/{n}.jpg`，一张约 100 个缩略图，留最近 6 张）；Emby 开播后在后台下载一次 BIF（`/Videos/{id}/index.bif?Width=320`，2 小时的片子约几 MB）。没有时只显示时间。实现：`lib/player/trickplay.dart` |
| 音量增强 | Windows 音量 | 音量最高 200%（mpv `volume-max=200`），超过 100% 时提示「增强」、音量滑块变琥珀色；按住 ↑ 时停在 100%，要再按一次才进入增强。片源本身响度高时可能削波 |
| 第二字幕 | 字幕菜单 → 第二字幕（mpv） | 双语字幕：第二条显示在主字幕下方、字号 80%（mpv `secondary-sid`）。只列文字字幕（PGS / VobSub 等图片字幕不行），换片后自动关闭。ExoPlayer 只有一个字幕渲染器，不支持 |

v0.17.8-beta2 起（ExoPlayer FFmpeg 音频）：

| 改动 | 说明 |
| --- | --- |
| FFmpeg 音频解码 | 电视既不能直通、又没有系统解码器的 DTS / DTS-HD / TrueHD 等音轨在 ExoPlayer 里用 FFmpeg 软解成 PCM，不再「设备不支持该音频格式」退回 mpv（mpv 在安卓上只能输出 SDR，HDR 就没了）。支持 AAC、MP3、AC3、E-AC3、TrueHD、DTS、Vorbis、Opus、AMR、FLAC、ALAC、G.711 |
| 扩展渲染器排在后面 | `EXTENSION_RENDERER_MODE_ON`（原来是 `PREFER`，当时没有扩展、不影响）：系统解码器 / 直通优先，FFmpeg 只兜底。用 `PREFER` 的话 FFmpeg 排在前面，会把能直通的 AC3 / E-AC3 / TrueHD 也解成 PCM |
| 媒体信息「音频输出」 | ExoPlayer 显示音频怎么输出：「直通 · Dolby TrueHD」「系统解码（c2.android.aac.decoder）→ PCM · 2 声道」「FFmpeg 软解 → PCM · 7.1 声道」 |
| 续播不再多等一次条目请求 | 进入播放页要知道续播位置，原来总要再取一次单条详情（经反代约 1~2 秒，续播时最多等 3 秒才开始加载）。现在 10 分钟内从「继续观看」「最新」、集列表或详情页取到过的条目直接用；这台设备上报进度、标记已看 / 未看时（上报前和上报完成后各一次）清掉对应条目；在这之前发出的列表请求（比如退出播放后首页马上刷新「继续观看」）拿到的是旧进度，不记下来。实现：`EmbyClient.recentItem` |
| 下一集播放信息补取 | 85% 时预加载的下一集播放信息只缓存 3 分钟，一集播完时常已过期，跳下一集还要重新请求。现在剩 90 秒或进入片尾后每 15 秒检查一次：缓存撑不到切下一集（剩余时间最多按 90 秒算，再留 30 秒余量）就重新取播放信息和条目，撑得到就不发请求 |

扩展怎么来的：
- Java 部分：`android/app/src/main/java/androidx/media3/decoder/ffmpeg/`，取自 Media3 1.10.1 的 `libraries/decoder_ffmpeg`（Apache 2.0；只去掉了 checker-qual 注解，没要视频渲染器），和应用一起编译，版本和应用用的 Media3 一致
- 原生库：`android/app/src/main/jniLibs/<架构>/libffmpegJNI.so`（arm64-v8a、armeabi-v7a、x86_64），由 `android/ffmpeg/build.sh` 编译：FFmpeg 6.0.1 只开上面这些音频解码器，不加 `--enable-gpl` / `--enable-nonfree`，按 LGPL 2.1+ 授权，静态链接进单独的 `libffmpegJNI.so`；JNI 封装 `android/ffmpeg/ffmpeg_jni.cc` 同样取自 Media3 1.10.1
- 编好的 .so 提交在仓库里，平时发布不重新编译。**升级 Media3 时**：换掉 Java 文件和 `ffmpeg_jni.cc`，运行 Actions →「FFmpeg 音频扩展」（`.github/workflows/ffmpeg.yml`）重新编译，把产物覆盖到 `jniLibs/` 提交
- LGPL 要求注明：设置 →「关于与更新」显示「音频解码：FFmpeg 6.0（LGPL 2.1+）」（只在安卓上显示）

v0.17.8-beta3 起（字幕样式，对标 VidHub）：

| 设置 | 选项 | 说明 |
| --- | --- | --- |
| 颜色 | 白 / 黄 / 浅灰 | 文字颜色；HDR 字幕亮度在这个颜色上再调暗 |
| 边框 | 默认 / 描边 / 阴影 / 背景框 | 「默认」保持原来的样子：mpv 白字黑描边 + 柔和阴影，ExoPlayer 跟随系统字幕样式（没开系统字幕时是黑色底框）。背景框是半透明黑底 |
| 描边 / 阴影粗细 | 细 / 标准 / 粗 / 特粗（0.6 / 1 / 1.6 / 2.2 倍） | 选背景框时不显示。mpv 直接改描边宽度；ExoPlayer（Media3）的描边固定 2dp、不能设置，所以粗细不是标准时另建一个字幕视图，给它的 Context 乘上像素密度（字号按画面高度的比例算，不受影响），叠在原字幕视图上、字幕内容从播放器 `onCues` 拿（`SubtitleStyle.kt` 的 `SubtitleOverlay`） |

位置：播放页「字幕 → 字幕样式」，随播放设置保存。ASS 等自带样式的字幕在 ExoPlayer 上仍按字幕自己的样式（`setApplyEmbeddedStyles(true)`）。实现：`lib/player/subtitle_look.dart`。

v0.7.0 起可调（设置 → 播放）：

| 设置 | 选项 | 说明 |
| --- | --- | --- |
| 起播预热量 | 2 / 8 / 32 / 128 MB | 片头 40%、续播位置 40%、片尾 20%（至少 256KB）；从头播放时续播那份并入片头 |
| 播放缓冲上限 | 64 / 256 / 512 MB / 1 / 2 GB（默认 256 MB） | mpv：`demuxer-max-bytes`，超过 256 MB 时 `cache-on-disk` 写到系统临时目录 `viora_play_cache`；ExoPlayer：`targetBufferBytes`，电视上最多用应用可用内存的 25%、预读 10 分钟 |
| 关闭播放器后清除播放缓存 | 开（默认）/ 关 | 退出播放时删除磁盘缓存文件与预加载数据；连播下一集 / 切换版本时保留预加载数据；启动时清理上次残留 |

实现：`lib/player/playback_cache.dart`。

## 2. PlayerEngine 接口

```dart
abstract class PlayerEngine {
  Future<void> open(PlaybackRequest req);          // URL + headers(UA) + 起始位置 + 外挂字幕
  Future<void> play();
  Future<void> pause();
  Future<void> seek(Duration pos);
  Future<void> setRate(double rate);
  Future<void> setVolume(double v);                // Windows
  Future<void> selectAudio(AudioTrack? t);
  Future<void> selectSubtitle(SubtitleTrack? t);   // null = 关闭
  Future<void> setSubtitleDelay(Duration d);
  Future<void> setAspect(AspectMode m);            // 适应 / 填充 / 拉伸 / 16:9 / 4:3
  Future<void> dispose();

  Stream<PlayerState> get state;                   // idle/buffering/ready/playing/paused/ended/error
  Stream<Duration> get position;
  Stream<Duration> get buffered;
  Stream<List<Track>> get tracks;
  Stream<PlayerError> get errors;
  Stream<VideoStats> get stats;                    // 解码器、分辨率、码率、丢帧（I 键叠加层）
  Widget buildView();                              // mpv: Texture；Exo: AndroidView(SurfaceView)
}
```

## 3. 关键能力

### 3.1 网络与 UA

- 每次 `open` 都带完整 `headers`，由 `RequestComposer` 生成：`User-Agent`（播放 UA）、鉴权头、代理附加头。
- mpv：`user-agent`、`http-header-fields`、`network-timeout=15`、`demuxer-max-bytes`（缓冲大小设置）、`cache=yes`。
- ExoPlayer：自定义 `HttpDataSource.Factory`（OkHttp 实现），处理 UA、Header、302 处理（03 §5.2、§5.4）、`Range` 请求；`DefaultLoadControl` 缓冲时长可配置。

### 3.2 画面

| 能力 | Windows（mpv） | Android TV（ExoPlayer） |
| --- | --- | --- |
| 硬解 | `hwdec=auto-safe`（D3D11VA） | MediaCodec |
| HDR10 / HLG | `vo=gpu-next` + `target-colorspace-hint=yes`（系统开 HDR 时直通），否则色调映射到 SDR | 直通（设备/电视支持时） |
| Dolby Vision | P5 做色彩映射显示；P7/P8 取 HDR10 基础层 | 设备支持则直通；不支持时 P8 回落 HDR10，P5 提示"可能偏色，建议用 mpv" |
| 自动帧率 | 不做（可选：全屏时切换显示器刷新率，后续） | `Surface.setFrameRate` / 显示模式切换（设置项，默认开） |
| 隧道播放 | — | 可选（部分设备音画同步更好） |

### 3.3 音频

- Android：AC3 / EAC3 / DTS / TrueHD 直通（`AudioCapabilities` 检测），不支持时软解为 PCM。
- Windows：默认解码为 PCM；可选 WASAPI 独占 + 直通（mpv `audio-spdif`）。
- 默认音轨语言：按设置的语言优先级（如 国语 > 粤语 > 原声）。

### 3.4 字幕

- 内封：SRT / ASS / PGS / VobSub。mpv 全部原生；ExoPlayer 对 ASS 只支持基础样式（复杂特效需 mpv），PGS 需 Media3 的相应扩展。
- 外挂：服务器提供的外挂字幕 URL 同样带 UA 和代理改写。
- 默认字幕规则：按语言优先级（简中 > 繁中 > 中英双语 > 无）；"强制字幕"自动开启。
- 样式：字号、颜色、描边、背景、底部边距，对 SRT 生效；ASS 默认保持原样式，可选"覆盖 ASS 样式"。

## 4. 播放页 UI 状态机

```
            open()
  [加载中] ────────▶ [缓冲] ──ready──▶ [播放中] ◀──▶ [暂停]
     │                 ▲                │  │
     │ error           └─────seek───────┘  │ 进入片头区间
     ▼                                     ▼
  [错误面板]                          [跳过按钮可见]
  · 重试                                    │ 到达片尾区间 / 结束
  · 切换线路                                 ▼
  · 切换资源（自动倒计时 5s）           [下一集卡片 + 倒计时]
  · 用备用内核播放
```

- **加载页**：显示作品 Logo/标题、当前资源（服务器 · 线路 · 4K HDR10）、加载进度；按返回可取消。
- **错误面板**按错误类型给出最可能的操作：403/401 → "检查播放 UA / 重新登录"；连接超时 → "切换线路"；解码失败 → "用 mpv 播放"/"切换资源"。

### 4.1 控制层（v0.11）

参考 Forward / Infuse 的播放界面：

- **顶部**：关闭（仅 Windows）、标题（剧名 第 N 集 - 集名）、时间与下载速度、
  弹幕开关（「弹」，长按 / 右键打开弹幕菜单）、小窗与全屏（仅 Windows）、音轨、字幕、更多（完整播放设置菜单）。
- **底部**：当前时间 / 进度条 / 总时长；播放暂停、下一集；右侧清晰度（如 4K，打开「播放资源」面板）、选集、倍速。
- **进度条**：已播放、已缓冲、片头片尾起止标记；Windows 可点击 / 拖动跳转，悬停显示时间。
- **播放资源面板**：按 4K / 1080P / 其他分组，卡片显示动态范围、大小、码率、服务器，当前版本打勾；
  同服务器同条目直接换源，其他服务器的版本从当前进度接着播。
- **选集面板**：本季所有集的缩略图，当前集标「正在播放」。
- **下载速度**：mpv 读 `cache-speed`；ExoPlayer 在 HTTP 数据源上挂 TransferListener 统计网络字节数，每秒换算一次。
- **小窗（仅 Windows）**：窗口缩到屏幕右下角 512×288 并置顶，标题栏隐藏；鼠标移上来显示播放暂停、还原、关闭，
  拖动画面移动窗口、双击还原。连播下一集时保持小窗，退出播放时恢复原来的大小、位置和最大化 / 全屏状态。

操作（电视和 Windows 分开处理）：

| | Android TV | Windows |
| --- | --- | --- |
| 进入控制层按钮 | ↓：显示控制层，焦点落在播放暂停按钮；方向键在按钮间移动，返回键回到画面 | 鼠标点击；悬停的按钮拿到焦点时快捷键仍作用于播放器 |
| 快进 / 快退 | 焦点在画面上时 ←→ | ←→ / J L，进度条点击拖动 |
| 菜单 | 菜单键 | 右键 / 菜单键 / 底栏「播放设置」（齿轮） |
| 音量 | 遥控器调系统音量 | ↑↓ ±5%、M 静音、滚轮、悬停底栏音量图标弹出的竖滑条；音量下次播放沿用 |
| 上一集 / 下一集 | 上一曲 / 下一曲、频道 -/+ | Shift+N / N |
| 跳到 N0% | 数字键 1–9 | 数字键 0–9 |
| 倍速 | 菜单 | [ / ] / \\ |
| 字幕延迟 | 菜单（mpv 内核） | Ctrl+←→，菜单 |
| 画面比例、字幕大小 | 播放菜单/ 字幕菜单 | 同左 |
| 全屏 / 小窗 | 始终全屏，没有这两个按钮 | 双击画面 / F / F11 全屏，P 小窗 |
| 下一集 | 控制层按钮 / 媒体键 | N / 控制层按钮 |
| 返回 | 关面板 → 焦点回到画面 → 关媒体信息 → 隐藏控制层 → 退出 | 关面板 → 退出小窗 / 全屏 → 隐藏控制层 → 退出 |

## 5. 播放会话（PlaySession）

```
start(title, episode, source):
  req = RequestComposer.build(source)            # 线路、代理、UA、鉴权
  engine.open(req.copyWith(start: resumePos))    # 续播位置：服务器进度与本地记录取较新者
  server.reportStart()
  segments = SegmentResolver.resolve(...)        # 异步，不阻塞
  every 10s: server.reportProgress(); watch_history.upsert()
  on pause/seek: 立即 reportProgress
  on exit/stop: server.reportStop(); 进度 ≥ 90% 或进入片尾区间 → 标记已看
  on ended: 有下一集 → 用"同一服务器"的下一集（不存在则按 04 §5.3 重新选资源）
```

- **切换资源**：记录当前位置 → `reportStop` 旧服务器 → `open` 新资源并 seek 到原位置 → `reportStart` 新服务器。
- **切换线路**（播放中网络失败）：保持资源不变，只换线路重新 `open` 到当前位置。
- 进度只上报给实际播放的服务器；本地 `watch_history` 记录跨服务器的统一进度，详情页"继续"按钮读取它。

## 6. 离线下载

- 入口：详情页选中版本后的下载按钮（电影 / 单集，远端聚合的版本不能下）；导航栏「下载」看进度、暂停 / 继续、删除、播放。
- 下载的是原始文件（`client.stream` 的直链，不转码），一次只下一个，按 `Range` 断点续传；服务器不支持 206 时从头下。先写 `.part`，下完再改名。
- 存放位置：Windows 在「下载/Viora」；安卓在应用专属外部存储的 `downloads`（不需要存储权限，卸载时一起删除）。列表存在应用数据目录的 `downloads.json`。
- 播放：播放页起播前先看这一集有没有下载完的文件（启动时已读入下载列表，不等），有就直接播本地文件，不请求播放信息；条目详情 3 秒取不到就用下载时存的。
- 进度：停止时本机记一份（下载页「继续播放」用）；照常上报服务器，没网时进 `PendingPlayReports`，下次启动有网再补报（只保留 3 天）。
