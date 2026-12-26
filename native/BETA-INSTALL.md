# Viora 原生预览：并行安装验收

原生预览不是 Flutter 稳定版的原位升级包。Windows 预览从独立目录运行 `Viora.Native.Windows.exe`，不能复用指向 `Viora.exe` 的旧安装器、快捷方式或更新入口。Android TV 预览的包名为 `com.viora.nativeplayer.tv`，从 0.3.0 起同时支持手机、平板和电视。默认预览包保留独立身份，只有覆盖升级测试才使用 `com.viora.viora`。

## 发布前签收（尚未执行）

1. **核对产物。** 记录提交、版本、SHA-256、架构与实际签名。TV 从 APK 核对包名、versionCode 与 Leanback 入口，用 `apksigner verify --print-certs` 校验预期证书；Windows 核查 EXE 和任何安装器的 Authenticode 签名。Debug 证书不算正式签名。
2. **验证共存。** 在独立测试配置和真机上安装／启动预览，同时确认稳定版启动入口、更新渠道和测试数据均未改变。只用合成数据。
3. **验证使用。** Windows 打开实际原生窗口，TV 用遥控器选片；播放、暂停、快进、关闭、重新进入并续播。TV 验证焦点回到原选中行。
4. **验证升级和回滚。** 从上一预览版本升级后检查预览配置是否保留，再回退；不要覆盖或卸载稳定版。TV 预览升级须保持包名和签名兼容，且提高 versionCode，降级可能需要先备份预览数据。

本地运行 `python3 -B -m unittest discover -s scripts/native`；CI 的制品检查只能验证文件和已知 Flutter 标记，不能代替实际签名、安装、数据迁移或窗口验收。完全替换 Flutter 仍须通过[迁移与发布边界](../docs/22-native-migration.md)和[界面交互验收](../docs/native-ui-parity.md)。

### TV 预览升级：直接验证两份 APK（推荐）

使用可信 Android SDK Build Tools（已验证 36.0.0）与 JDK。旧包取自已安装预览的归档，证书 SHA-256 从独立可信的签名记录取得，**不要从候选包反推期望值**。多签名时对每个证书重复传入 `--signer-sha256`。

```sh
python3 -B scripts/native/verify_tv_apks.py installed.apk candidate.apk \
  --build-tools "$ANDROID_HOME/build-tools/36.0.0" \
  --signer-sha256 "$TRUSTED_PREVIEW_CERT_SHA256"
```

工具对每个 APK 的同一份临时快照计算 SHA-256、调用 `apksigner verify` 验签并匹配证书集合、用 `aapt2` 核对预览包名、TV 独占入口和版本号。两包都检查 Flutter 标记；早期预览没有 Rust，只有候选包强制检查三种 ABI 的 Rust 动态库及 ELF 头。候选版本号必须严格递增。默认拒绝可调试包及常见 Android Debug 证书；仅本地演练可加 `--allow-debug`，仍须匹配指定指纹。

成功才向标准输出写一份 JSON，保留它与对应提交，安装前核对摘要。失败时检查退出码和标准错误。预检不连接设备，不证明正式证书归属、设备实际安装版本、可运行性或升级回滚成功。不支持拆分 APK 和换证书。

### 仅比较已记录的 TV 预览元数据（不验签）

分别为已安装版本和候选 APK 创建一份 UTF-8 JSON。从各自的 APK 读取 `application_id` 和整数 `version_code`，确认 `apksigner verify --print-certs` 成功后，将所有签名证书的 SHA-256 指纹（无冒号）填入 `signer_sha256`。结构示例（合成数据）：

```json
{"application_id":"com.viora.nativeplayer.tv","version_code":2,"signer_sha256":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}
```

```sh
python3 -B scripts/native/verify_tv_upgrade.py installed.json candidate.json
```

只有两份元数据都属于原生 TV 预览、签名证书集合相同、候选版本号严格递增时才通过。它不会读取或验签 APK，不支持换证书，也不能代替实际安装、数据迁移和回滚验收。普通 APK 内容检查仍用 `verify_artifact.py`。
