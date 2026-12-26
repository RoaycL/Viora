# 本地续播：离线重放与同片真机验收

## 一条命令验证两端进度策略

仓库根目录运行。需要 Python 3.9+、.NET 10 SDK、JDK 17 或 21，`GRADLE_HOME` 指向解压的 Gradle 9.3.1（不是缓存目录）。也可用 `--gradle-home` 传目录。缺少工具、编译失败、输出缺失或多出一行都不能算通过。

```sh
python3 -B native/fixtures/replay_local.py
```

可加 `--platform windows` 或 `--platform tv` 单独跑。脚本不启动模拟器、不拉包；在临时目录用 .NET 编译 [PlaybackProgress](../native/windows/PlaybackProgress.cs) 和 [SeekPosition](../native/windows/SeekPosition.cs)，用 Gradle 自带的 Kotlin 编译器编译 [ResumeRules](../native/android-tv/app/src/main/kotlin/com/viora/nativeplayer/tv/ResumeRules.kt) 和 [PlaybackRules](../native/android-tv/app/src/main/kotlin/com/viora/nativeplayer/tv/PlaybackRules.kt)。两个控制台入口只负责派发事件并打印实际返回值，不接收预期答案。

- 读取 [v1 数据](../native/fixtures/playback-contract-v1.json) 的跳转毫秒数和四次打开事件，补测零片长、负起点、溢出、恰好到末尾及 9 个本地续播条件。另测从未播放就退出、关闭前最后一次正值、播完后重复结束。
- A 关闭、B 起播后，把 A 的 playing、sample、seek、ended、stop 按 5! = 120 种顺序交回**原对象**。这是可重复的迟到回调，不是多线程压测。Windows 检查 Finish 的终值；TV 检查每次实际发出的存储回调，数值没变不会重复写。因此输出条数不同。两端的事件绑定、文件落盘、系统授权、网络同步和自动跳集仍需要单独验收。
- [原参考算法](native-playback-contract.md) 仍只描述跨服契约。此处是本机同一文件的进度，不把远端时间戳、协议转换、跨服选源或远端确认算成已接入。

## 固定唯一片源

从 Viora 基线 `a7de479` 上新增的 [make-smoke-clip.sh](../scripts/native/make-smoke-clip.sh) 生成，素材全部来自 FFmpeg 的 testsrc2 和 440 Hz 合成音，无外部媒体。用 FFmpeg 7.1.6 复核的样片为 796052 字节，SHA-256 为 `c9033778c24c332f9f561bb40a06ff8d7699b21de406c1db79f8ba718d0a51d5`。12.000 秒，H.264 Constrained Baseline，426×240，30 fps，360 帧；AAC-LC 单声道，48 kHz。编码器版本不同可产生不同文件；只生成一次，**复制同一份文件**，两端的完整校验值必须相同。

```sh
sh scripts/native/make-smoke-clip.sh viora-smoke.mp4
sha256sum viora-smoke.mp4
ffprobe -v error -count_frames -show_entries format=duration,size:stream=codec_name,profile,width,height,r_frame_rate,sample_rate,channels,nb_read_frames -of json viora-smoke.mp4
ffmpeg -nostdin -v error -xerror -i viora-smoke.mp4 -map 0:v:0 -map 0:a:0 -f null -
```

末行只检查样片能否完整解码，不是任一端播放证据。按 [Windows](../native/windows/README.md) 和 [TV](../native/android-tv/README.md) 的独立预览说明准备测试设备，用同一提交的构建和全新测试目录，不改现用客户端或其数据。Windows 运行 `(Get-FileHash .\viora-smoke.mp4 -Algorithm SHA256).Hash`。TV 优先用系统选择器打开本地副本，用 `adb shell sha256sum /sdcard/Movies/viora-smoke.mp4` 核对实际路径。无选择器时将同一文件另存为预览版专用 Movies 目录中的 sample.mp4 并核验。若设备不能计算哈希，拉回到新文件后再核对。重开期间不能重新复制、换路径或换入口，以免变更文件身份。

## 真机逐项核对（待实测）

| 场景 | Windows | Android TV | 判定标准 |
|---|---|---|---|
| 首开 | Ctrl+O 选片 | 首页选片或“播放测试片” | 看见运动画面、听见测试音；只有 MediaOpened、首帧日志或进度前进不算通过 |
| 暂停与续播 | 约 4 秒按 K，Esc 关闭视频，退出应用后重开 | 约 4 秒控制栏隐藏时按确定，返回先收控制栏再退回首页，重启应用后重选 | 重新选择同一文件，弹窗取消不得清掉进度；再选“继续播放”，画面应从先前位置附近恢复。记录实际暂停与恢复时间，显示读数容差 1 秒 |
| 跳转边界 | 暂停后按 J、L、L，各一次 | 暂停且控制栏隐藏时按左、右、右，各一次 | 从约 4 秒依次到 0、10、11 秒，不得变负、直接播完或重复跳转。若系统控制栏截获按键，隐藏后重测 |
| 归零与播完 | 重新保存约 4 秒的进度，重开选“从头播放” | 同左 | 从 0 起播；让 12 秒片自然结束，重开不能再提示从 4 秒继续。另测主动跳回 0 后立即关闭，不还原旧进度 |
| 迟到事件与恢复 | 选片后立刻关闭，再重开 | 返回选择页后立即重开；另测暂停时按 Home 再返回 | 不叠音、无上一轮错误或跳转；TV 在后台无声，返回同一暂停页不擅自播放 |
| 失败路径 | 单独选择无有效媒体内容的测试副本，再开原片 | 有系统选择器时同左；无入口记未测 | 明确报错且可以恢复；原片进度、文件内容都不变 |

每一端分别保留提交、包 SHA-256、设备型号及系统、片源 SHA-256、进入方式、暂停/恢复读数、实际首帧和音频证据、失败码与复现步骤。没有证据的格子写“未测”，不从另一端推断。不要附私人媒体路径或账号。这条短片不能证明 4K、HDR、音轨切换、帧率或功耗。
