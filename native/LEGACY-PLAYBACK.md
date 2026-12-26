# 旧版播放偏好：离线迁移演练

仅使用合成数据。在仓库根目录运行，无需 Flutter、Rust 工具链或设备：

```sh
python3 -B scripts/native/plan_legacy_playback.py native/fixtures/legacy-playback-v1.json
python3 -B -m unittest discover -s scripts/native -p test_plan_legacy_playback.py
```

输入是 [ConfigStore](../lib/data/config/config_store.dart) 存入 SharedPreferences 键
`viora.config.v1` 的**字符串内容**，即 [AppConfig.toJson()](../lib/data/config/app_config.dart) 的
UTF-8 JSON 对象，不是外层偏好文件、数据库、WebDAV 备份或加密包。只传明确指定的普通文件，
不超过 64 KiB。不要提供真实配置，旧版文件可能包含明文凭据。

| `version: 1` 下的 `playback` 字段 | 合法值 | Windows 候选键 | Android TV 候选键 |
| --- | --- | --- | --- |
| `seekStepSeconds` | 整数 5、10、15、30（秒） | `seek-step-v1` | `native_seek_step_v1` |
| `subtitlePreference` | `auto`、`zhHans`、`zhHant`、`en`、`off` 依次映射为 0–4 | `subtitle-v1` | `native_subtitle_v1` |
| `bufferMb` | 整数 64、256、512、1024、2048（MiB） | 不支持 | `native_buffer_mib_v1` |

成功时只向标准输出写一份 `dryRun: true` 的 JSON 计划。示例中两端步长为 15 秒、字幕为 2（繁体），
仅 TV 有 512 MiB 的请求值；运行时仍由 Rust 按设备资源限制实际缓冲。缺失字段不填默认值。
`skipped` 只统计上述字段以外的顶层字段和播放字段数量，不输出其名称或内容；
不校验或迁移账号、服务器、代理、家长控制、历史、下载、字幕样式或其他偏好。

要求整数版本 1 和至少一项受支持的显式选择。重复键、错误类型、未知选项、无效 JSON 或读取失败：
退出码非零，标准错误只给固定诊断，不输出部分计划。不会查找本机配置、打开原生偏好、写入文件或连接服务器。
此演练不证明数据已迁移；冲突处理、写入与回滚仍需独立验收。
