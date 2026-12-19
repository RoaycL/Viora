# 原生播放诊断与同机对照

这是离线检查器，不采集设备、不联网、不会改动播放器。合成测试只能验证统计和失败处理，不能证明原生版更快、更省电或可发布。

## 五分钟定位

1. 在本地按随机会话 ID 找到同一次播放；记录版本、平台、引擎和出错阶段。不发原始日志。执行 `python3 tools/native-perf/check.py events events.jsonl`，先看 `missingNextStage`，再看 `outcomes`。前者表示最后一条可确认的记录之后还缺什么，不直接证明播放端失败，也可能是采集链断了。
2. `resolve:AUTH` 检查登录有效期、来源权限；`NETWORK` 对照同机固定片源和在线来源。`prepare:FORMAT` 检查容器、音视频轨支持，`firstFrame:DECODE` 检查实际解码器、视频 Surface 和渲染首帧。不要把鉴权或断网当解码故障反复换引擎。
3. `stop` 成功但 `writeback` 缺失或失败时，对照本机待上报记录与服务响应，不清空记录、不用 0 覆盖旧进度。主动换源引发 `CANCELLED` 属于中止，不把这轮计为性能成功；中止后仍收到旧首帧，先查会话代次和释放时序。
4. 查看相邻稳定版在同一片源上的结果。采集不全、缺功耗计、发生播放器回退或对照条件不同，都不能下性能结论。另核对记录写入失败数、丢弃数和队列积压；日志缺失不等于没有事故。

### 事件格式

每行一个 UTF-8 JSON 对象，七个字段缺一不可；脚本只输出固定类别与数量，不回显未知键、值、文件名或会话 ID。示例是一条**片段**，不构成完整会话：

```json
{"operation":"play","sessionId":"69b8ea23-c2b9-4a68-8409-b4133ae968f2","stage":"request","elapsedMs":0,"outcome":"ok","errorCode":null,"engine":"media3"}
```

- 每次尝试新建随机小写 UUIDv4；不复用服务端播放 ID。使用单调时钟，相对本轮请求记录整数毫秒。顺序为 `request → resolve → prepare → firstFrame → stop → writeback`。只在实际完成各阶段时写 `ok/null`。多会话可交错，单会话的引擎不可变；换源或回退须结束旧轮，再开新 ID。
- 终止：`cancelled/CANCELLED` 或 `error` 配 `AUTH | NETWORK | FORMAT | DECODE | WRITEBACK | INTERNAL`。正常结束须包含 `writeback:ok`，离线测试以确认本地保存为准。退出码 0 表示所有会话完整成功，1 表示中止、失败或缺阶段，2 表示输入不合约。
- 不记录原始 URL、请求头、路径、令牌、片名、账号、设备序列号、异常全文或完整堆栈。建议原生日志按 UTF-8 字节轮转、设队列上限，在内存独立计数失败，不递归写回故障中的日志端。旧版 `lib/core/log/app_log.dart` 的 `flush` 吞错、原始 `debugPrint` 仍转交、旧文件直接拼入导出；`player_page.dart` 和 `index_sync.dart` 还会拼接路径或服务器名。不要把旧日志当成本契约的输入。

## 性能与能耗对照

Python 3.9+，标准库。仓库根目录执行：

```sh
python3 -B tools/native-perf/test_check.py -v
python3 -B tools/native-perf/test_check.py --fixture > fixture.jsonl
python3 tools/native-perf/check.py compare fixture.jsonl
```

第三行故意返回 1，`status=fixture-only`。实际测量请另存文件，不能重标示例。每行一个独立实测样本，字段见生成的模板。`compare` 只检查声明的条件和测量值；它不能证明物理设备身份、自动采集，或发现被人为删掉的一轮失败。

- 一组一文件：`kind=measured`，`platform=windows|android-tv`。`rig/clip/setup` 是匿名正整数，对应本地登记的同一设备、同一媒体字节与时间段、同一系统和实验设置。固定 OS、驱动、分辨率、亮度、音轨字幕、热状态、网络路径、缓存初始状态和测量工具。每个台架单独做 `launch=cold|warm`，禁止冷热混算。固定 `decoder=hardware|software`、`refreshMilliHz`、`power=ac|battery` 和 `meter=external|rail`。
- 使用发布构建，按实际时间顺序记录 `variant=flutter,native,native,flutter`，至少 10 个四轮区组；每轮独立的 `sessionId`，每个版本固定 `revision`（提交哈希）和 `engine`（Windows：`mpv|windows-media`；TV：`mpv|media3`）。换解码、掉线或失败单独记录事件，不删失败轮次后只报成功样本。先验收播放链路，失败组不得凭速度放行。
- `interactiveMs`：启动请求至可交互；`focusMs`：指定按键到焦点实际可见；`firstFrameMs`：播放请求至首次呈现该视频画面。用同一参考时钟，不能以 Flutter 页面首帧、播放状态、解码器就绪或媒体打开代替。现有 `lib/main.dart:99` 记录的是应用启动；Android 的 `ExoController.kt` 已统计视频掉帧，但不能从中反推首帧时间。
- `windowMs` 为固定的单个空闲或播放观测窗，二者等长，建议各 120 秒以上。明确相同呈现期限下的 `uiFrames/jankyFrames` 与同一片段的 `videoFrames/droppedFrames`，分母包含坏帧。用计数器区间差；`rebufferMs` 不含起播前等待。旧 `MemoryWatch` 的 build+raster 超 50ms 不是同一口径。低端电视和高刷新显示器不合并。
- `idleCpuPct/playCpuPct` 和 `idleGpuPct/playGpuPct` 用相同工具及归一化口径，范围 0–100；`idleEnergyMj/playEnergyMj` 必须是同范围仪表积分的毫焦，不以 CPU、瓦数或电量百分比替代。无法观测就标记不可验收，不补零。
- 运行 `python3 tools/native-perf/check.py compare 实测.jsonl`。中位数与最近秩 P95 分开看。保守初筛：启动、焦点、视频首帧及播放能耗的中位数均下降，所有指标中位数及 P95 均不升，才返回 0。1 需复核，2 是输入错误。该规则不是统计显著性检验；应按实测噪声重复实验。两种输入均限每行 8192 字节、每文件 10000 行。
