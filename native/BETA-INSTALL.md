# Viora 原生预览：并行安装验收

原生预览不是 Flutter 稳定版的原位升级包。Windows 预览从独立目录运行 `Viora.Native.Windows.exe`，不能复用指向 `Viora.exe` 的旧安装器、快捷方式或更新入口。Android TV 预览的包名为 `com.viora.nativeplayer.tv`，只覆盖电视；保留支持手机和电视的 `com.viora.viora`。

## 发布前签收（尚未执行）

1. **核对产物。** 记录提交、版本、SHA-256、架构与实际签名。TV 从 APK 核对包名、versionCode 与 Leanback 入口，用 `apksigner verify --print-certs` 校验预期证书；Windows 核查 EXE 和任何安装器的 Authenticode 签名。Debug 证书不算正式签名。
2. **验证共存。** 在独立测试配置和真机上安装／启动预览，同时确认稳定版启动入口、更新渠道和测试数据均未改变。只用合成数据。
3. **验证使用。** Windows 打开实际原生窗口，TV 用遥控器选片；播放、暂停、快进、关闭、重新进入并续播。TV 验证焦点回到原选中行。
4. **验证升级和回滚。** 从上一预览版本升级后检查预览配置是否保留，再回退；不要覆盖或卸载稳定版。TV 预览升级须保持包名和签名兼容，且提高 versionCode，降级可能需要先备份预览数据。

本地运行 `python3 -B -m unittest discover -s scripts/native`；CI 的制品检查只能验证文件和已知 Flutter 标记，不能代替实际签名、安装、数据迁移或窗口验收。完全替换 Flutter 仍须通过[迁移与发布边界](../docs/22-native-migration.md)和[界面交互验收](../docs/native-ui-parity.md)。

### TV 预览升级前核对两个 APK 的元数据

分别为已安装版本和候选 APK 创建一份 UTF-8 JSON。从各自的 APK 读取 `application_id` 和整数 `version_code`，确认 `apksigner verify --print-certs` 成功后，将所有签名证书的 SHA-256 指纹（无冒号）填入 `signer_sha256`。结构示例（合成数据）：

```json
{"application_id":"com.viora.nativeplayer.tv","version_code":2,"signer_sha256":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}
```

```sh
python3 -B scripts/native/verify_tv_upgrade.py installed.json candidate.json
```

只有两份元数据都属于原生 TV 预览、签名证书集合相同、候选版本号严格递增时才通过。它不会读取或验签 APK，不支持换证书，也不能代替实际安装、数据迁移和回滚验收。普通 APK 内容检查仍用 `verify_artifact.py`。
