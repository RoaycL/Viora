# 原生播放迁移：五组跨端验收数据

基线：`a7de479`。这是一组离线输入和预期结果，用于 Windows 与 Android TV 对照。**默认只验证参考算法与预期结果相符，不代表跑过 Dart、WinUI、Media3 或真机。** 所有标识、延迟和播放记录都是合成数据。

在仓库根目录用 Python 3 标准库运行，不需要 SDK、账号或服务器：

```sh
python3 native/fixtures/verify_playback.py
```

## 五组判定规则

1. **选源顺序 `sourceOrder`（有意修正）。** [sources.dart:94–147](../lib/data/aggregate/sources.dart#L94) 先过滤登录、账号、视图和家长限制，然后考虑上次服务器、固定服务器和排序模式。样例只使用已通过过滤的三个源。速度模式下，旧版把相差 ≤80 ms 的两项当平手，再比清晰度。A/B/C 分别为 30/110/190 ms、720P/1080P/4K，比较会出现 B 胜 A、C 胜 B、A 又胜 C。原生目标：先按上次服务器、固定服务器（仅 server 模式）、清晰度（仅非 speed 模式）分优先级；每组按延迟升序，以组内剩余最快值为起点，直到起点 +80 ms 为同一档，再开下一档。档内依次按清晰度、码率降序和稳定标识排序。样例每台仅一个源，稳定标识简写为服务器名，生产端需区分账号、服务器、条目和版本。6 种到达顺序下，speed 都应得到 BAC，quality 为 CBA，上次 B、固定 A 时为 BAC。已有基础用例见 [media_index_test.dart:87](../test/media_index_test.dart#L87)。

2. **跨服续播 `resumeMs`（沿用）。** [sources.dart:61–90](../lib/data/aggregate/sources.dart#L61) 和 [player_page.dart:670–693](../lib/features/player/player_page.dart#L670) 按最近播放时间，不按最大进度选取。明确从头播放或指定位置时不接受服务端覆盖。续播时 fresh 为 null 表示失败或超时（旧版最多等 3 秒）。同服返回 0 且未标记已看时保留传入位置。跨服用 carriedAtMs 和 fresh.atMs（UTC 毫秒）比较，只有严格更新的记录才覆盖，包括回退和已看归零。9 个向量涵盖相差 1 ms 和相等。参见 [player_page_test.dart:761](../test/player_page_test.dart#L761)。

3. **换源、切集和完成回调 `sessionEvents`（加强隔离）。** [player_page.dart:482–505](../lib/features/player/player_page.dart#L482)、[842–906](../lib/features/player/player_page.dart#L842)、[1446–1475](../lib/features/player/player_page.dart#L1446)、[2892–2911](../lib/features/player/player_page.dart#L2892) 和 [exo_engine.dart:38–42](../lib/player/exo_engine.dart#L38) 显示播放器实例标识与一次打开不等价，停止上报去重也不等于自动跳集去重。每次 open 生成独立代号，在注册回调或发出异步请求时捕获，不能收到事件时临时套用最新代号。事件为 [操作, 代号, ...]，open 另带条目、版本、起点；sample、seek、ended 分别带内核位置、用户确认位置、已知片长。内核停机报 0 不清进度，用户明确跳回 0 要清。只有已开始的会话才发停止快照，切换前冻结，终态只接收一次。本例假定允许自动连播且有下一集，仅第 4 次打开允许触发一次。已有零值用例见 [player_page_test.dart:728](../test/player_page_test.dart#L728)。这是对迟到回调的防护要求，非实机故障复现。

4. **跳转与上报 `seekAndReport`（修正短片边界）。** [player_page.dart:1600–1618](../lib/features/player/player_page.dart#L1600) 在非负检查后再做片长减 1 秒，850 ms 短片越界会算出 −150 ms；[旧 Android 入口:188](../android/app/src/main/kotlin/com/viora/viora/exo/ExoController.kt#L188) 又做了非负保护。新端在派发前统一限制：先对 baseMs + deltaMs 取非负值，片长已知且严格越界时取 max(0, 片长 − 1000)。内部用 64 位毫秒，协议边界才转换。6,543,219 ms 对应 [Emby/Jellyfin:988](../lib/data/emby/emby_client.dart#L988) 的 65,432,190,000 [ticks](../lib/data/media/media_models.dart#L490)、[Plex:606](../lib/data/plex/plex_client.dart#L606) 的毫秒字符串和 [飞牛:629](../lib/data/fnos/fnos_client.dart#L629) 的整数秒 6543。这里不测试各服务的已看阈值。

5. **迟到确认 `pendingStop`（修正并发覆盖）。** [pending_reports.dart:94–156](../lib/data/history/pending_reports.dart#L94) 的 flush 先读整表，等待网络，再写回旧快照；等待期间 add 写入的新记录可能被覆盖。事件为 [操作, 账号范围, 条目, 唯一修订号, 可选位置]。put 写入，begin 模拟发出，ack 确认，timeout 超时。存储修改串行化或用事务，网络在事务外；成功仅按完整键和相同修订号删除，不能用进度大小或时间戳代替。超时保留。样例中旧进度 420000 的确认不得删除同集较新的 123000，也不能影响另一个账号。输出按账号范围、条目排序。原有 3 天过期和服务端时间晚超 2 分钟的过滤仍需分别验证，见 [pending_reports_test.dart](../test/pending_reports_test.dart)。

## 接入真实实现

```sh
python3 native/fixtures/verify_playback.py --inputs > playback-inputs.json
# 用本端的测试入口把输入喂给实际选源、播放器事件处理、协议序列化和持久化实现，输出 native-results.json。
python3 native/fixtures/verify_playback.py --actual native-results.json
```

输入和输出都是五个同名键的 JSON 对象。输出结构见 [样例的 expected](../native/fixtures/playback-contract-v1.json)，仅 sourceOrder 在导出时展开为 6 组，输出也须按相同顺序提供 6 组排序结果，每组按 3 个策略排列。其余数组保持事件或向量顺序，停止快照为 [代号, 条目, 版本, 毫秒]。键缺失、多余、数值类型错误或顺序不同都失败。接入时应使用测试替身控制网络返回顺序，不要读取 expected 生成结果。两端实际输出未接入前，不得以参考算法通过代替验收。
