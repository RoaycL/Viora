# Viora 引擎（Rust）

两端原生应用共用的底层：媒体服务器客户端、聚合、存储、同步都在这里，Windows（WinUI / C#）和 Android TV（Kotlin）只负责界面、输入和系统播放器。纯规则（分页是否完整、续播、跳转、片头片尾等）在 [viora-core](../core)，这里负责它们周围的网络和数据。

## 现在有什么

- `emby`：Emby / Jellyfin 的检测、登录（电视键盘多打空格时去空格重试一次）、媒体库、整库分页、继续观看、最近添加、详情（单条接口 5xx 时改用列表接口按 ID 取）、季 / 集 / 下一集、播放信息、直接播放地址、外挂字幕地址、播放开始 / 进度 / 停止上报、标记已看和收藏。设备 ID、授权头、Emby `/emby` 前缀与稳定版一致。整库只在所有分页完整、总数不变、没有重复时返回。播放器拿到的地址把令牌放在 URL 里，请求头不带凭据（服务器跳转到网盘 / CDN 时播放器会转发请求头）；外挂字幕在别的主机上时不附加令牌。停止上报失败会返回错误，由调用方存起来稍后补发。
- `plex`：plex.tv 账号密码登录（两步验证码接在密码后面）或 plex.tv/link 授权码、令牌登录；登录后到 plex.tv 换取这台服务器自己的访问令牌（别人共享的服务器需要）。媒体库、整库分页、继续观看（只留看了一半的，老服务器退回 On Deck）、最近添加（集换成所属剧集）、详情、季集、下一集、版本和音视频字幕轨、播放和字幕地址、timeline 进度上报、标记已看。
- `fnos`：飞牛影视（没有官方接口，按网页端协议自己实现）：每个请求带 Authx 签名（签名错误自动重试两次），令牌过期时用内存里的密码重新登录一次；媒体库、整库分页（按页码，页不满或重复都算不完整）、继续观看、最近添加、详情、季集（集通过季查到所属剧集）、下一集、版本和音视频字幕轨（上次播放的版本排第一）、NAS 文件播放地址、外挂字幕下载请求、play/record 进度上报、标记已看和收藏。飞牛的文件地址只认请求头里的令牌，所以这一家的播放请求头带 Authorization。
- `store`：本机 SQLite（一台设备一个文件，带版本号迁移；遇到更新版本 Viora 写过的库不动它）：服务器列表和排序、设置、本机播放时间（最多 500 条）、没发出去的停止上报、固定设备 ID。密码和令牌不进数据库，放系统凭据库（Windows 凭据管理器 / Android Keystore）。`import_flutter_prefs` 读稳定版的 shared_preferences 文件（Windows 的 JSON、Android 的 XML 都认），把服务器、设置、播放时间、待补发上报导进来，已有的不覆盖、重复导入不会多出来，旧文件只读不写；旧密码、令牌和 Key 由界面层先从旧凭据库读出来传进来（配置里有明文的以配置为准），再由界面层存进新凭据库。`account_scope` 和稳定版的账号身份算法一致，旧的播放时间能接上。
- `playback` 统一管理双端的在线与已下载媒体进度。打开播放器时用 `resume_position` 或 `resume_across` 选默认位置。每次实际播放创建一个 `open_playback` 会话，先同步调用 `record` 保存实际位置，返回 true 时另起异步任务执行 `flush`。账号重新连接时调用 `replay_playback`。调用方保留会话到最后一个异步操作结束。详见[进度恢复和回退条件](../../docs/native-review.md)。
- `index` / `title`：本机索引，和服务器列表在同一个 SQLite 文件里。每台服务器的电影和剧集（不含单集）整库同步进来（`sync_index`：所有媒体库都完整读到才替换旧索引，同步期间换了账号就不写），搜索支持中文、全拼和拼音首字母（多音字的几种读法都收，「漫长的季节」用 mcdjj 和 mzdjj 都能搜到），繁简、全角半角、「第二季」「(2021)」这类后缀都先归一化。跨服务器聚合按 TMDB / IMDb / TVDB 判断同一部片，没有 ID 时看标题和年份（差一年以内）；首页「最近入库」按服务器平均分名额，片多的服务器不会把别的挤掉。规则和稳定版一样。条目多了 `tvdb_id` 和入库时间 `added_ms`。
- `ffi`：用 [UniFFI](https://mozilla.github.io/uniffi-rs/) 导出统一的 `ServerAccount`（Emby、Jellyfin、Plex、飞牛同一套方法，界面不用区分服务器类型）和 `plex_create_pin` / `plex_check_pin`，生成 Kotlin（官方）和 C#（[uniffi-bindgen-cs](https://github.com/NordSecurity/uniffi-bindgen-cs) v0.12.1，对应 UniFFI 0.32.2，所以 UniFFI 版本固定）。方法都是异步的，Kotlin 里是 `suspend fun`，C# 里是 `Task`。
- `set_logger` 接收 HTTP 方法、服务类型、响应头状态和耗时。失败的账号调用记录操作与错误分类。返回给调用方的错误详情可能带请求路径，勿整段写入日志。按 `syncId` 检查同步结果，只有 `written=true` 才更新页面计数。见[原生排障步骤](../../docs/native-review.md)。
- `search_index` 接受 1–1000 条，`index_latest` 接受 1–200 条。越界、空账号标识、负播放位置和超出 Emby 时间范围的值会返回 `InvalidArgument`。下载由引擎管理续传，调用方勿传 `Range` 或 `If-Range`。首次打开旧库会自动升级至 v10 并重建搜索索引。旧版无法打开升级后的库，回退需要升级前的备份。
- 首页和聚合搜索使用 `index_latest_for(limit, servers)`、`search_index_for(query, limit, servers)`。先用 `bind_index_accounts` 绑定所有保留索引的账号，再只传入本机有登录凭据、启用索引且当前可见的服务器 ID。空列表返回空结果。引擎在截取结果、分配首页名额前筛选服务器。单字搜索只读本地索引，界面加载海报仍可能联网。
- 首页和观看记录使用 `ServerAccount.watch_history(limit)`。每组各取 1–100 条，先过滤儿童模式不可见内容，再按单台服务器的影片 ID 去重，续播优先。飞牛共用一次播放列表读取，其他服务器并发读取两组。只需要一组时仍可单独调用 `resume` 或 `recently_played`。
- 本机索引：Emby / Jellyfin 平时只取上次同步之后改过的条目（一个请求），30 天或 `force_full` 时整库重建（同时删掉服务器上已删除的）；Plex、飞牛没有按时间过滤的接口，每次整库。
- 转码：`transcode_request` 让服务器转成 HLS（H.264 视频、AAC 立体声），给设备解不了的文件用。Emby / Jellyfin 走 `master.m3u8`，Plex 走 universal 转码器（按版本在 Media 里的位置选版本）。飞牛暂不支持，返回 `Unsupported`：它的转码接口还没在真实服务器上核实过。
- `webdav`：WebDAV 配置同步，云端文件和稳定版互通（同一个 JSON 格式；设了口令时 PBKDF2-SHA256 6 万次 + AES-256-GCM，和稳定版的加密一样）。`webdav_sync` 判断哪边改了：只有云端改了就下载，只有本机改了就上传，两边都改了就合并（不删任何一边的服务器）再上传。写入用强 ETag 的 If-Match，没有强 ETag 时上传前再核对一次 rev；被别的设备抢先写了会重新合并，最多三次。缺少的目录自动建。设置内容由宿主通过 `SyncHost` 回调提供和合并，同步状态按文件分别存在本机 SQLite。
- `tmdb`：TMDB 中文元数据补全（库里已是中文的不覆盖）、首页推荐行（含今日番剧，当天没有时退回最近三天）、详情（演职员、Logo、相似推荐、IMDb 编号）、分季、人物作品、片名搜索、播出平台专区。v4 令牌走 Bearer 头，v3 Key 放查询参数（日志不记查询参数）；列表缓存 6 小时、详情 3 天、分季 12 小时，存在本机 SQLite（最多 2000 条），断网时用过期副本；连接失败、5xx、429 隔 1 秒、3 秒各重试一次；同时最多 8 个请求（电视可调成 4）；儿童模式按分级和类型过滤推荐、相似作品、人物作品，不显示热门人物。内置令牌只在构建时用 `VIORA_TMDB_TOKEN` 注入。
- `ratings`：外部评分（IMDb、烂番茄、Metacritic、Trakt），来源 OMDb、MDBList、Trakt，规则和稳定版相同：只按编号查、回复编号或类型对不上就拒用、每个来源各自最多 2 个请求、额度用完按服务器给的时间暂停、结果存 SQLite（有分 24 小时、没分 6 小时，最多 512 条，键是哈希、不存 Key）、查询失败时显示旧结果；只允许 HTTPS、不跟随跳转、回复最大 1 MB、每次 8 秒。错误是给界面看的中文短句，不带地址和 Key。内置 Key 只在构建时用 `VIORA_OMDB_KEY` / `VIORA_TRAKT_CLIENT_ID` / `VIORA_MDBLIST_KEY` 注入。
- `subtitles`：在线字幕。`SubtitleSearch` 同时查射手网（伪）（用户的 token，先按原名再按中文名，剧集带 S01E02）和 OpenSubtitles（内置应用 Key，可选登录账号提高下载次数，令牌 23 小时内复用、被作废时重登一次）；从整季字幕包里挑对应那一集、中文优先简体、只要文本字幕；下载结果统一转成 UTF-8，`subtitle_save` 存成播放器能认的文件名。`ServerAccount.search_subtitles` / `download_subtitle` 让 Emby / Jellyfin 用服务器自己的字幕插件（Plex、飞牛没有）。错误是给播放器看的中文短句；token、密码不进日志。内置 Key 只在构建时用 `VIORA_OPENSUBTITLES_KEY` 注入。
- `downloads`：离线下载，和稳定版一样：下原始文件（直接播放地址，不转码），一次一个、单连接，暂停后用 HTTP Range 从 `.part` 续传，可限速（0/2/5/10/20 MB/s），打开播放器时让路、关掉后接着下；`playable` 给播放页离线播放用，`PlaybackRun.record` 按已下载版本记录离线进度。下载列表存 SQLite；播放地址可能带令牌，只放内存，应用重启后由界面再传一次才继续。外挂字幕地址不保存。
- `parental`：儿童模式。`set_parental` 打开后，引擎返回的所有列表（服务器列表、本地索引搜索和最近添加）只留适合所选年龄的作品；单集没有分级时按所属剧集判断，两者都没有时放行（和稳定版一样）。索引同步不受影响，关掉儿童模式后内容立刻回来。PIN 只存加盐哈希，和稳定版算法相同。
- `update`：应用内更新。查 GitHub Releases 或自建 latest.json，只在打开「检查测试版」时提示测试版；安卓优先本机架构的拆分包、再用通用包；直连失败且填了反代时改走反代（下载的每次跳转也走反代）；安装包没有 SHA-256 或校验不一致就不交给安装。安装本身由各平台界面做。
- `ServerAccount.favorites` / `recently_played`：收藏页（必须完整读完，读到一半变化就报错，不拿残缺列表覆盖）和「最近看过」。Plex 服务器没有收藏。
- `lines`：一台服务器多条线路。`probe_lines` 同时测所有线路（免登录接口测 3 次取中位数，401/403 也算连得上），已登录时还要用登录状态读一次媒体库，读不到的线路算不可用（只转发部分路径的反代、网页登录页）；`best_line` 选用户指定的、否则最快的、否则第一条；标了「走反代」的线路用 `line_address` 换成反代地址。
- `reachability`：失联服务器池（旧版 `ServerReachability`）。其他服务器超时、连不上或登录时报 5xx 就记为失联，首页、搜索、聚合直接跳过它并马上复测一次；复测失败按 30 秒、1、2、5、10、20、30 分钟的间隔再测，应用回到前台或网络变化时立刻全部复测。按连接配置（线路、反代、账号、UA）记录，改过的服务器重新算。只在内存里，每次启动都从全部在线开始。
- `settings_sync`：其余设置（反向代理、播放 UA、TMDB、弹幕、在线字幕、WebDAV、片头片尾、外部评分、儿童模式）按稳定版的 JSON 存在引擎里（`settings_get` / `settings_set`），密钥一律不进数据库，放在系统凭据库，经 `secrets` 表传递。`sync_build_payload` / `sync_apply_payload` 是完整的同步内容（局域网推送和 WebDAV 共用），合并规则和稳定版相同：只覆盖带过来的字段，空值不清掉对方已有的，弹幕显示设置不跨设备，评分 Key 只在本机允许时发出、对方不能替本机打开这个开关。旧版配置导入时，TMDB Key、射手网 token、弹幕服务器地址也从配置文件里取出来交给凭据库。
- `segments`：片头 / 前情提要 / 片尾 / 预告的联网部分（规则在 `native/core` 的 `segments`）。`ServerAccount.segments` 同时问媒体服务器（Jellyfin 媒体片段、Emby 章节标记、Plex 标记，一次请求带回章节）、TheIntroDB / IntroDB / PublicMetaDB（按设置顺序，剧集用整部剧的 TMDB / IMDb 编号）和章节名，统一 6 秒截止，优先级和稳定版相同。回复里的编号对不上就拒用；个人密钥不跟随跳转、不进缓存；数据库地址必须是 https。结果存在本机 SQLite（有结果 7 天、没结果 1 小时，最多 256 条），任何一个来源失败就不缓存。
- `danmaku`：弹幕的联网部分，和稳定版一致。用户自己的 danmu_api（最多 3 个，地址里的 token 不进日志和错误信息）在前，内置弹弹play 在后（AppId 只在构建时从 GitHub secrets 注入，`danmaku_builtin_available` 告诉界面有没有）。`danmaku_resolve` 先用记住的手动选择，再用服务器自动匹配「标题 S01E02」（作品名或季对不上就不用），最后搜索并按季、集挑选；`danmaku_load` 取一集弹幕，在后台线程解析、繁简转换、屏蔽词、数量上限和颜色，最近 4 集的原始弹幕留在内存里。简→繁用 OpenCC 的单字表（`data/opencc`，Apache-2.0），繁→简用 fast2s。界面只负责画。
- `sync_payload`：同步内容里的服务器部分。`sync_servers_payload` 把 Store 里的服务器写成稳定版的 JSON（密码由宿主传入），`sync_merge_servers` 按稳定版的规则合并回来：类型、用户名相同且有一个地址相同就算同一台；云端密码为空时保留本机的；密码变了会清掉用户 ID 并把新密码交给宿主保存；整体替换时删掉云端没有的服务器。
- `local_stream`：给只能填 URL 的播放器（Windows 系统播放器）用的本机转发。飞牛的文件地址要在请求头里带令牌，`local_stream` 在 127.0.0.1 上开一个随机路径，把播放器的请求（含 Range）加上这些请求头转给服务器，只回传状态、长度、范围等播放需要的头。只监听本机，没有路径就用不了，令牌不出现在地址里。
- `lan_sync`：局域网同步，和稳定版协议相同（8090–8093 端口，`/viora/ping` 发现，`/viora/import` 带 4 位配对码导入，连续输错 5 次换码，5 分钟没操作自动关，内容上限 512 KiB），原生版和稳定版可以互发；手机网页也由引擎提供。`lan_discover` 扫本机所在 /24 网段，`lan_send` 推送。
- 海报：`ServerAccount.image_request(item, width)` 给出按宽度缩放的海报请求（Emby/Jellyfin 按 tag 缓存、Plex 走转码缩图、飞牛带鉴权头）。
- 片头片尾设置：`segment_config_from_settings` 把稳定版保存的设置 JSON 和凭据库里的 Key 变成查询配置（顺序、开关、地址校验、经反向代理）。
- 令牌不进日志（`Session` 的 Debug 输出会隐藏），不跟随跳转转发到其他来源。

## 测试

[原生服务性能复测](../../docs/native-service-performance.md)记录了账号绑定耗时、请求次数和测试范围。

```sh
cargo test --locked                 # 单元测试 + 回环假服务器测试（含断网、并发、极端输入：tests/stress.rs，最容易悄悄算错的 5 处：tests/corners.rs）
cargo run --release --example bench # 5 万部片的索引、搜索、分组耗时
cargo run --release --example bench -- --bind # 5 万部片、16 台服务器，连续 101 次重新绑定账号，输出每次耗时（纳秒）
cargo run --release --example bench -- --search # 同一片库每个词查 11 次，输出有序副本与纳秒
cargo run --release --example bench -- --disk-search # 临时磁盘库，每次最多 100 条，另输出建库耗时和文件大小
cargo run --release --example bench -- --stress # 同名冲突与超长多音字，输出纳秒
./smoke/run-csharp.sh               # C# 程序经绑定调用 Rust，对假服务器跑登录到拉全库
cargo run --features bindgen --bin uniffi-bindgen -- generate \
  --library target/release/libviora_engine.so --language kotlin --out-dir target/bindings/kotlin
```

都不连真实服务器、不需要账号。CI 见 `.github/workflows/native-engine.yml`。

## 接下来

飞牛转码（要先在真实服务器上抓到网页端的转码请求）；片头片尾的「逐步先发布已确定的类型」；设置其余部分（播放、界面等）加入同步内容；原生版的发布渠道（latest.json），有了之后「检查更新」才有东西可装。真机播放还没测。
