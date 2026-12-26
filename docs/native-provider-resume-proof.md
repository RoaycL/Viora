# 原生 HTTPS 续播读取契约（Debug 草案）

仅验证读取与结果分类，不改变播放器行为，不写入观看记录。复用现有 `viora_progress_target_v1` 和 `viora_provider_resume_ms_v1`；不新增 ABI 或 Rust JSON 解析器。

## 请求与所有权

仅向原鉴权 HTTPS 源发无请求体的 GET。目标由 Rust 使用当前账号和精确条目构建：`{prefix}/Users/{user}/Items/{item}?Fields=...`，原样保留已验证线路前缀。Emby 前缀添加一次 `/emby`，字段为 `UserData,UserDataPlayCount,UserDataLastPlayedDate`；Jellyfin 字段为 `UserData`。认证信息只在已有鉴权头内（Emby：`X-Emby-Authorization`、`X-Emby-Token`；Jellyfin：`Authorization`）。不得把凭据写入 URI 或日志；拒绝重定向、其他来源、非 200 和非完整有界 UTF-8 JSON。

开始、收包、发布前均核对当前登录对象、线路、目录选择以及精确条目和来源凭据。取消、离场或替换选择使本次结果过期。A→B→A 即使账号、条目和来源 ID 全同，旧回包也不能进入新代次。结果发布与最后一次所有权检查必须原子化。没有缓存合并、跨来源延用或改选默认版本。

## 结果

- 根必须为对象。根的 `Id` 是条目 ID；根和 `UserData` 的 `ItemId`、`ServerId`、`UserId`、`MediaSourceId` 为可选声明。出现即要求是唯一、有界、非空且逐字匹配当前值的字符串；别名互相冲突无效。键名大小写变体或转义解码后造成的歧义也无效，不做“最后一个赢”。`UserData.Id` 不是条目 ID，不作这种解释。
- 缺少或为 null 的 `UserData` 或 `PlaybackPositionTicks` 是**未知**，不是开始位置。根或 `UserData` 出现 `Error` 或 `ErrorCode` 即拒绝，包括 null 和空字符串。字段存在时要求 `UserData` 为对象，时间为十进制非负 `i64` 整数 JSON 令牌；不接受字符串、布尔值、浮点、指数或溢出值。根和 `UserData` 的 `Played` 可缺省，若出现须为布尔值；两处声明必须一致，`true` 和正 ticks 矛盾。
- 仅经全部检查的整数 0 是**明确从头**，不依赖媒体时长。正值用已有 Rust 接口向下取整（每毫秒 10,000 ticks）。只有解码器报告可 seek、时长已知且 `0 < ms < durationMs` 时才是候选。小于 1ms 的正值不能变成明确 0；时长边界、损坏、未知、超时、取消、过期也不能变成 0。
- 该 GET 的正值默认是**账户和条目级观察**，并不能证明是哪个来源写入的；只有当 `MediaSourceId` 出现时才能核对其一致性。现阶段只让同一时间轴的模拟媒体验证“继续观看 / 从头播放”的显式选择；生产中不能仅凭缺少来源证明的条目书签自动 seek 到任意版本。是否允许真实服务对等版本共享书签，仍需单独验收和产品决策。

## 下一步接入

- TV：复用 `native/android-tv/app/src/debug/kotlin/com/viora/nativeplayer/tv/ProviderWire.kt` 的 `decode`、`fields`、`id`/`inspectField` 与深度/UTF-8 检查。增加小型专用字段遍历：先要求 NUMBER，再用 `nextString()` 检查 ASCII 十进制字符并 `toLongOrNull()`，不要使用可能容许数值强制转换的通用读取器，也不要复制 `PreviewMovie.kt` 的 `JSONObject` 路径。
- Windows：复用 `native/windows/HttpsProvider.cs` 的 `RequestAsync`、严格 UTF-8/`JsonDocument` 选项和账户所有权；`ProviderDiscovery.cs` 的 `TryUnique`/`Scoped` 目前只核对精确键或用户，不能直接覆盖大小写变体和所有作用域。需要按对象枚举去重、检查原始整数令牌并 `TryGetInt64`，最后经 `SeekPosition.ProviderResumeMs` 分类。
- `native/fixtures/provider-resume-read-v1.json` 是合成宿主输入。默认 200/当前代次/可 seek/500ms；用例可覆盖这些条件。带 `ticks` 的用例由 Rust ABI 重放数值分支，其他用例的 JSON/HTTP/代次判断留给各宿主；目前的 Rust 重放不假装跑过平台 JSON 解码、TLS 或播放器。
