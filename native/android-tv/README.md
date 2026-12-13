# Viora TV · 原生本地播放

独立试验应用，包名 `com.viora.nativeplayer.tv`，可与现有客户端并存。使用 Kotlin、Android Views 和 Media3 ExoPlayer 1.10.1。仅复用原客户端的图标和电视横幅；不加载 Flutter、Dart 或原生桥。

## 构建并检查 APK

需要 JDK 17 或 21、Gradle 9.3.1、Android SDK Platform 36 和 Build Tools 36.0.0。设置 `ANDROID_HOME` 或本目录的 `local.properties` 中的 `sdk.dir`。从仓库根目录执行：

```sh
cd native/android-tv
gradle :app:testDebugUnitTest :app:assembleDebug
apk=app/build/outputs/apk/debug/app-debug.apk
python3 ../../scripts/native/verify_artifact.py android-tv "$apk"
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

3. 控制栏隐藏时，确定键暂停/继续，左右键跳转 10 秒，上下键调出控制栏。显示时使用方向键和确定键操作 Media3 控件。返回键先收起控制栏，再返回选片页。按 Home 回到桌面后声音应停止，回到同一播放页应恢复进度和暂停状态。
4. 选损坏的文件或播放时拔掉 U 盘：读失败后应显示错误并允许返回重选。无可解码视频轨时阻止播放，仅音轨不支持时提示。检查 `adb logcat -s VioraTV` 中的 `first_frame elapsedMs`（从播放器初始化到首次渲染，不代表已恢复到断点）或错误码；应用自定义日志不记录路径。

5. 播放几秒后按返回退出，再选同一个文件。默认焦点应在「继续播放」；取消或按返回应保留旧进度。再次打开并选择「继续播放」，核对进度；选择「从头播放」后在真正开始播放时才清旧断点。播完后重选不应再提示续播。将文件换成不同长度或修改时间的版本，不应带入旧位置。

## 本机进度边界

- 只在同一应用内按文件续播，仍需重新授权选片。应用私有偏好保存 URI、可用文件长度和修改时间的组合 SHA-256 摘要及毫秒值，不保存原始路径或 URI，不申请持久授权。清除应用数据会丢失进度。若提供方返回不同 URI，或无法提供文件属性且同一 URI 内容被覆盖，无法保证识别同一版本。
- 播放时约每 15 秒以及暂停、跳转、退出时保存。忽略非主动的零采样和已释放播放器的回调；播放完毕、主动跳到开头或成功从头播放会清除记录。不可跳转时从零播放且不覆盖旧记录。进度读取异常或超时会提示，继续播放但本次不保存。偏好写入使用 Android 异步持久化，强制杀进程、掉电或磁盘故障仍可能丢失最近进度。

单测覆盖续播状态、来源标识、选片 URI 和本地跳转边界（对应共享契约的 `seekAndReport.positionMs`），不替代上述设备验收。此阶段不提供媒体库、联网、跨设备或跨服务器进度同步、FFmpeg 扩展音轨解码、mpv 回退或正式签名分发。
