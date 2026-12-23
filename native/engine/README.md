# Viora 引擎（Rust）

两端原生应用共用的底层：媒体服务器客户端、聚合、存储、同步都在这里，Windows（WinUI / C#）和 Android TV（Kotlin）只负责界面、输入和系统播放器。纯规则（分页是否完整、续播、跳转、片头片尾等）在 [viora-core](../core)，这里负责它们周围的网络和数据。

## 现在有什么

- `emby`：Emby / Jellyfin 免登录检测、账号密码登录（电视键盘多打空格时去空格重试一次）、视频媒体库、整库条目分页。设备 ID、授权头、Emby `/emby` 前缀与稳定版一致。整库只在所有分页完整、总数不变、没有重复时返回，否则报错，调用方不能拿到半截列表。
- `ffi`：用 [UniFFI](https://mozilla.github.io/uniffi-rs/) 导出 `EmbyAccount`，生成 Kotlin（官方）和 C#（[uniffi-bindgen-cs](https://github.com/NordSecurity/uniffi-bindgen-cs) v0.12.1，对应 UniFFI 0.32.2，所以 UniFFI 版本固定）。方法都是异步的，Kotlin 里是 `suspend fun`，C# 里是 `Task`。
- 令牌不进日志（`Session` 的 Debug 输出会隐藏），不跟随跳转转发到其他来源。

## 测试

```sh
cargo test --locked                 # 单元测试 + 回环假服务器测试
./smoke/run-csharp.sh               # C# 程序经绑定调用 Rust，对假服务器跑登录到拉全库
cargo run --features bindgen --bin uniffi-bindgen -- generate \
  --library target/release/libviora_engine.so --language kotlin --out-dir target/bindings/kotlin
```

都不连真实服务器、不需要账号。CI 见 `.github/workflows/native-engine.yml`。

## 接下来

Plex、飞牛；播放信息与进度回写；聚合与搜索；SQLite 存储与旧配置导入；WebDAV 同步；片头片尾和弹幕的网络部分。两端界面逐步改为调用这里，删掉 C# / Kotlin 里各自的网络和解析代码。
