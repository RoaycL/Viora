# Viora TV · 原生本地播放

独立试验应用，包名 `com.viora.nativeplayer.tv`，可与现有客户端并存。使用 Kotlin、Android Views 和 Media3 ExoPlayer 1.10.1。仅复用原客户端的图标和电视横幅；不加载 Flutter 或 Dart；通过 JNI 调用共享 Rust 核心的跳转、续播与播放缓冲策略。

## 构建并检查 APK

需要 JDK 17 或 21、Gradle 9.3.1、Android SDK Platform 36 和 Build Tools 36.0.0。设置 `ANDROID_HOME` 或本目录的 `local.properties` 中的 `sdk.dir`。需要 Rust 1.100.1 与 Android NDK r27c（27.2.12479018）；以下以 Linux 工具链为例，从仓库根目录执行：

```sh
cargo +1.100.1 build --locked --offline --release --manifest-path native/core/Cargo.toml # host JNI for unit tests
rustup target add --toolchain 1.100.1 aarch64-linux-android armv7-linux-androideabi x86_64-linux-android
scripts/native/build-tv-rust.sh "$ANDROID_HOME/ndk/27.2.12479018/toolchains/llvm/prebuilt/linux-x86_64"
cd native/android-tv
gradle :app:testDebugUnitTest :app:assembleDebug
apk=app/build/outputs/apk/debug/app-debug.apk
python3 ../../scripts/native/verify_artifact.py android-tv "$apk" --require-rust
adb install -r "$apk"
adb shell am start -n com.viora.nativeplayer.tv/.MainActivity
```

## 电视验收

Android TV API 24+。首次建议使用本机或 U 盘上的 H.264/AAC MP4，避免把设备不支持的编码误判成播放器故障。

1. 首屏焦点在「选择本地视频」。按确定打开系统文件选择器；取消应回到首页。选择文件后观察首帧和声音。仅读取本次授权的 `content://`，不申请整盘读取权限。
2. 没有系统选择器时，焦点会移到「播放测试片」。先按一次以创建并显示应用专用目录，再从当前目录执行以下命令，完成后再按一次「播放测试片」。命令需要 FFmpeg、ADB，且假设使用主用户及默认外部存储；以电视上显示的路径为准。

   ```sh
   sh ../../scripts/native/make-smoke-clip.sh sample.mp4
   adb push sample.mp4 /sdcard/Android/data/com.viora.nativeplayer.tv/files/Movies/sample.mp4
   ```

3. 开始播放时画面持焦；确定键暂停/继续。上下键显式进入 Media3 按钮区，方向键移动焦点，不应再触发画面快进。返回先隐藏控制栏、焦点回画面，再按返回回到选片页。选片页首次返回提示「再按一次返回键退出 Viora」，2 秒内再按退出，长按不应连退。按 Home 回到桌面后声音应停止，回到同一播放页应恢复进度和暂停状态。
4. 选损坏的文件或播放时拔掉 U 盘：读失败后应显示错误并允许返回重选。无可解码视频轨时阻止播放，仅音轨不支持时提示。检查 `adb logcat -s VioraTV` 中的 `first_frame elapsedMs`（从播放器初始化到首次渲染，不代表已恢复到断点）或错误码；应用自定义日志不记录路径。

5. 播放几秒后按返回退出，再选同一个文件。默认焦点应在「继续播放」；取消或按返回应保留旧进度。再次打开并选择「继续播放」，核对进度；选择「从头播放」后在真正开始播放时才清旧断点。播完后重选不应再提示续播。将文件换成不同长度或修改时间的版本，不应带入旧位置。

6. 在「设置」通过方向键选择播放缓冲上限（64 / 256 / 512 MB、1 / 2 GB，默认 256 MB）和跳转步长（5 / 10 / 15 / 30 秒，默认 10 秒）。按确定后立即返回，保存结果不能抢走标签焦点。重新进入应记住同一行的焦点；重启后读取已选项。两项均为原生版私有设置，不读取或覆盖稳定版文件。
7. 在电视盒子上用内存不同的设备验证缓冲。Rust 计算的是 Media3 目标字节数，不是进程总内存硬上限。沿用旧版规则：电视用 Java 堆上限的 25%，低内存或总内存不超过 2.5 GiB 时进一步限制到 96 MiB，最后保留 32 MiB 下限。电视预读上限 10 分钟，起播和卡顿恢复阈值分别是 1 秒和 2.5 秒，实际起播时间不作保证。

## 片库到播放的隔离验证

Android TV 和 Google TV 的模拟器测试还独立给 Media3 播放器喂入同一部合成影片的进度：Rust 只允许有效的 250 ms 断点，明确零进度、缺失、其他影片或超出时长都不触发跳转。非黑首帧和返回原影片行由现有测试页面另行验证，不能据此把测试播放器的续播算作 App 的媒体库功能。

下一道验收应从 Debug 应用的片库入口走完整个合成流程：添加服务器 → 选影片版本 → 在同一播放窗口应用断点 → 退出上报 → 用同账号重开，另一个账号不得继承进度。此后仍需独立验收真实服务端、电视遥控器和界面一致性、数据迁移、签名更新及回退。现有 Flutter 稳定版保留。

仅原生调试包的仪器测试在应用内存里绑定一部合成影片，不从启动参数、片名或快照读取播放地址。测试通过本机回环服务取得播放信息，先由 Rust 选版本，再用遥控器在测试片库按确定键进入 Media3，核对版本和会话、实际请求与非黑首帧。合成短片结束、控制栏可见且播放窗口持焦后，第一次返回必须隐藏控制栏并让画面持焦，第二次返回必须回到原影片行且片库窗口持焦。剧集等未绑定条目必须留在片库并显示原因。退出预览后释放绑定。此路径没有连接真实服务器，不代表已支持服务器登录、剧集选集或云端续播。

## 本机进度边界

- 只在同一应用内按文件续播，仍需重新授权选片。应用私有偏好保存 URI、可用文件长度和修改时间的组合 SHA-256 摘要及毫秒值，不保存原始路径或 URI，不申请持久授权。清除应用数据会丢失进度。若提供方返回不同 URI，或无法提供文件属性且同一 URI 内容被覆盖，无法保证识别同一版本。
- 播放时约每 15 秒以及暂停、跳转、退出时保存。忽略非主动的零采样和已释放播放器的回调；播放完毕、主动跳到开头或成功从头播放会清除记录。不可跳转时从零播放且不覆盖旧记录。进度读取异常或超时会提示，继续播放但本次不保存。偏好写入使用 Android 异步持久化，强制杀进程、掉电或磁盘故障仍可能丢失最近进度。

单测覆盖续播状态、来源标识、选片 URI 和本地跳转边界（对应共享契约的 `seekAndReport.positionMs`），不替代上述设备验收。此阶段不提供媒体库、联网、跨设备或跨服务器进度同步、FFmpeg 扩展音轨解码、mpv 回退或正式签名分发。

## 遥控器对照

以 `lib/features/player/player_page.dart` 的 `_onKey`、`_seekBy`、`_holdDelta` 和 `lib/app/app.dart` 的退出逻辑为准。按 `test/player_page_test.dart` 与 `test/tv_exit_test.dart` 的行为验收：

- 用至少 10 分钟的本地可跳转视频，焦点在画面时连按两次 → 再按一次 ←，按默认步长从首次按键位置累计 +10 秒，屏幕中央预览目标时刻。最后一次输入后 800 毫秒才提交一次跳转，不要把预览写成续播记录。长按跨过 1.5 秒、4 秒时分档加速。数字键 1–9 按时长定位到 10%–90%。
- 预览时退出或在控制栏另行跳转，旧预览不得在后台覆盖新位置。按住返回 / Esc / 手柄 B 不连退；两次独立按键都生效。前后台切换后选片页退出计时重置。
- 中央时间按原电视 1920 设计宽度、44 号粗体、等宽数字和低配色板缩放。此处只移植时间预览与部分按键策略，**不是旧版界面整体复刻**。顶部弹幕按钮区、原版自绘底栏、缩略图尚未移植；当前上下键都进入 Media3 的播放/暂停按钮。JVM 单测不覆盖系统按键分发、焦点走向或像素比对，仍要在电视上执行上述验收。
