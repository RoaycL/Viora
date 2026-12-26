# Viora Rust 核心（第一阶段）

仅依赖 Rust 标准库，输入均为已按权限和当前账号视图过滤后的数据。**不接触视频帧、密钥或真实服务器。** 这里只实现策略，不能以契约通过代替 UI、网络或真机验收。

- [头文件](include/viora_core.h) 是 C ABI。JNI 对应 `com.viora.nativeplayer.tv.RustCore` 的 `abiVersion(): Int`、`seekMs(Long, Long, Long): Long` 和 `localResumeMs(Long, Long, Boolean): Long`。加载 `viora_core` 后先检查版本为 1。位置与片长用毫秒；片长负数表示未知。C 传入非法布尔值返回 -1，不能当成合法起点。
- 其余是 Rust 库内规则，尚未暴露给播放器：选源按优先级和 80 ms 分档；跨服仅严格更新的时间覆盖进度；停止回调按打开代次隔离；回写确认只删除对应修订。时长转协议单位时检查溢出。见[五组契约](../../docs/native-playback-contract.md)。
- 每个播放器使用一份 `Sessions`，每次打开捕获独立代次；将返回的旧停止快照与其原条目、版本绑定。调用方串行派发事件，不跨网络等待持锁。队列是内存模型；落盘仍需事务化修订号、过期策略和服务端新旧检查，不能把指针持久化。
- 仅明确写入成功才能 `acknowledge`。Emby/Jellyfin 停止回写结果未知时，保留发出前的 `Ticket`，用 `observe_emby_stop` 核对本次回读的账号范围、条目、队列修订和原始 ticks。未读到不等于零；即使位置完全相同，也不能证明由本次写入。所有回读结果均不删队列、不授权重发。宿主需自行校验请求代次。
- `group_titles` 返回输入序号，保留首现顺序。同一批全有 TMDB 时仅按类型和 TMDB 分组，另按账号范围、条目去重，期望 O(n)。缺任一 TMDB 时保留旧的优先级和别名遍历，同名极端输入仍可能退化为 O(n²)。不是跨查询缓存。

- `ProviderRouteV1` 仅校验新原生配置的提供方类型（Emby、Jellyfin、Plex、飞牛）和主机生成的线路 ID。自动选线和指定线路不同；未知类型、重复 ID 或已移除的指定线路都明确报错。保留线路顺序，不接收地址或凭据，不改旧版导入或自动选线，尚未接入两端界面。

- Windows 原生名称与类型草稿通过 `viora_provider_draft_v1` 校验。前端负责去除首尾空白、严格编码和拒绝控制字符；Rust 只接收类型代码和 UTF-8 字节数（1–256），不接收名称正文。有效草稿不等于已连接服务器，也未创建线路。

## 片头片尾跳过规则（Rust 库内，未接入客户端）

[segments](src/segments.rs) 移植稳定版 [SegmentResolver](../../lib/domain/usecases/segment_resolver.dart)、[SegmentSkipController](../../lib/player/segment_skip_controller.dart)、[手动标记](../../lib/player/manual_segments.dart) 和 [服务器标记 / 章节名识别](../../lib/data/segments/server_provider.dart) 的判定：片段校验与置信度、按类型的来源优先级（含可提前发布的已确定类型数）、HTTP 失败分类、缓存有效期、自动跳过 / 按钮 / 关闭、第一集例外、片尾跳下一集、失败后改为按钮、手动标记合并、Jellyfin 媒体片段与 Emby 章节标记。宿主负责并发请求第三方数据库、缓存落盘、设置存储与播放器跳转；不新增 C / JNI 接口，尚未接入两端界面。22 个单元测试对应 Flutter 的 `test/segments/` 用例。

## Emby / Jellyfin 请求计划（Rust 库内，未接入客户端）

[emby_requests](src/emby_requests.rs) 只产生相对路径、方法、非密数据和认证策略。对应稳定版 [RequestComposer](../../lib/data/net/request_composer.dart)、[EmbyClient](../../lib/data/emby/emby_client.dart) 与 [accountScope](../../lib/data/cache/account_scope.dart)。不新增 C / JNI 接口，不保存账号配置，不发网络请求。

1. 宿主用系统 URL 解析器验证协议、主机、端口和代理策略。原始地址不能夹带凭据、查询、片段、路径回退或编码分隔符，必须在默认规范化之前检查。只传入已选线路的**已解码非密路径**及标识；Emby 补一次 `/emby`，Jellyfin 保留路径。按该线路快照的原点拼接，不能再次追加路径前缀。
2. `public_info` 和 `login` 不带旧令牌。宿主按提供方填身份头、登录 JSON 和凭据；验证响应后，用稳定版摘要（64 位小写十六进制）和用户 ID 生成 `Account`。每次重登、换账号或更改线路都创建新实例。派发前和响应返回时对**当前实例**调用 `Plan::check`；同一账号内的查询、视图、播放和取消代次仍由宿主核对。
3. `views` → `items` 使用原始条数与 `catalog::next_page` 推进，宿主另查重复条目、家长控制和完整性。用原始 `playback_info` 计划及其响应调用 `resolve`。播放 URL 最后由宿主仅在可信原点补流令牌，不附带 API 认证头；不得记录 URL、正文或令牌，不得把凭据转发到跳转目标。
4. 已播放的会话在真实停止事件后消耗一次 `Playback` 生成 `stopped`。发送结果不明时保留原票据，用 `progress` 回读同账号、同条目并按上文核对。计划不会重试写入，回读不能证明本次写入成功。

[六组合成测试](tests/emby_requests.rs) 验证请求与隔离规则，不代表真实登录、播放器、平台密钥存储或跨设备续播通过。

## 离线复验（Linux，仓库根目录）

```sh
cd native/core
cargo fmt --check
cargo test --offline --locked
cargo build --release --offline --locked
python3 -B tests/replay.py target/release/libviora_core.so
cargo test --release --offline --locked --lib benchmark_grouping -- --ignored --nocapture
```

Python 只转换合成输入、加载 C 接口并比较输出，Rust 测试适配器不接收预期值。五组向量用实际 Rust 库回放，C 接口单独验证跳转和本地续播。分组基准每组先验完整输出一致，再交替测量 11 次，两条路径用同一份已归一化输入，每次重建分组。旧路径是同语言复写的 `media_index.dart` 别名查找，不是 Dart 运行时。P95 按最近秩即第 11 个值。

单次 Linux x86-64、Rust 1.100.1 Release 对照（中位数，计入建表和释放）：

| 输入 | 旧 → 新 | 倍数 |
|---|---:|---:|
| 420 个不同标题，完整 TMDB | 174.473 → 51.818 µs | 3.37× |
| 420 个同名不同 TMDB | 758.094 → 49.725 µs | 15.25× |
| 10,000 个同名不同 TMDB（合成压力） | 400.434 → 2.053 ms | 195.05× |

每七条缺一条 TMDB 的对照仍是旧算法；不将其计时波动视作优化。以上不含真实服务器、画面、输入延迟或能耗。
