#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// What each category of 设置 holds, word for word as in the stable app where the choice exists here.
internal sealed partial class ShellWindow
{
    private sealed partial class SettingsPage
    {
        // ---- 播放 ----

        private long? _cacheSize;

        private void BuildPlayback()
        {
            var o = Options;
            Toggle("播放预加载", o.Preload, v => o.Preload = v, "在详情页停留时提前准备播放信息并预热视频；剧集看到 85% 时预加载下一集。会多用少量流量", 16);
            if (o.Preload) Pick("起播预热量（按下播放前提前读取的数据：片头、续播位置、片尾索引）", PlaybackOptions.WarmChoices.Select(m => (m, $"{m} MB")).ToList(), o.WarmMb, v => o.WarmMb = v, 20);
            Pick("播放缓冲上限（边播边预读的最大数据量；超过 256 MB 时写入磁盘缓存，不占内存）",
                PlaybackOptions.BufferChoices.Select(m => (m, m >= 1024 ? $"{m / 1024} GB" : $"{m} MB")).ToList(), o.BufferMb, v => o.BufferMb = v, 20);
            Pick("资源排序（一部片有多个版本时默认选哪个；播放失败自动换源也按这个顺序。这部剧上次用的服务器始终排最前）",
                [(SourceOrder.Quality, "画质优先"), (SourceOrder.Speed, "速度优先"), (SourceOrder.Server, "指定服务器优先")], o.Order, v => o.Order = v, 20);
            if (o.Order == SourceOrder.Server)
            {
                var servers = Engine.VisibleServers();
                Pick("优先的服务器", servers.Select(s => ((string?)s.Id, EngineTrialSession.NameOf(s))).ToList(),
                    servers.Any(s => s.Id == o.PinnedServer) ? o.PinnedServer : null, v => o.PinnedServer = v);
            }
            Pick("默认字幕（片子里有这种语言时起播自动选上，内封字幕优先；没有就沿用片源默认的字幕）",
                [(SubtitleDefault.Auto, "跟随片源"), (SubtitleDefault.ZhHans, "简体中文"), (SubtitleDefault.ZhHant, "繁体中文"), (SubtitleDefault.En, "英文"), (SubtitleDefault.Off, "不显示")],
                o.Subtitle, v => o.Subtitle = v, 20);
            Toggle("连续自动播放 3 集后询问「还在观看吗？」", o.AskStillWatching, v => o.AskStillWatching = v, "中间没有任何按键 / 点击时暂停并询问，避免睡着了一直播下去", 20);
            Pick("快进 / 快退步长（播放时每按一次左、右方向键后退或前进的秒数）", PlaybackOptions.SeekChoices.Select(s => (s, $"{s} 秒")).ToList(), o.SeekSeconds, v => o.SeekSeconds = v, 20);
            Toggle("关闭播放器后清除播放缓存", o.ClearCacheOnExit, v => o.ClearCacheOnExit = v, "退出播放时删除磁盘缓存文件（连播下一集时保留）", 20);
            if (_cacheSize is null) _ = Measure();
            Entry("立即清除播放缓存", _cacheSize is { } size ? $"当前占用 {PlayerRules.FileSize(size)}" : "删除磁盘缓存文件", null, () => Do(async () =>
            {
                _cacheSize = await Task.Run(() => { PlaybackCache.Clear(); return PlaybackCache.Size(); });
                Say(_cacheSize > 0 ? "已清除，正在播放的部分保留" : "播放缓存已清除");
            }), action: "清除", icon: PlayerIcons.CleaningServicesOutlined);

            async Task Measure()
            {
                _cacheSize = 0;
                _cacheSize = await Task.Run(PlaybackCache.Size);
                if (_cacheSize > 0 && _category == Playback && shell.Showing(this)) Draw();
            }
        }

        // ---- 片头片尾 ----

        private void BuildSkipping()
        {
            Intro("播放时出现「跳过片头」「下一集」按钮，按回车或点击即可跳过。数据按下面的优先级取第一个有效的来源。");
            var skips = Engine.Player.Skips;
            var sources = Saved.Segments();
            (SkipMode, string)[] modes = [(SkipMode.Auto, "自动跳过"), (SkipMode.Button, "显示按钮"), (SkipMode.Off, "关闭")];
            Pick("片头", modes, skips.Intro, v => Engine.Player.Skips = skips with { Intro = v }, 24);
            Pick("前情提要", modes, skips.Recap, v => Engine.Player.Skips = skips with { Recap = v });
            Pick("片尾（有下一集且片尾直到结尾时播放下一集，否则跳到片尾结束处）", [(SkipMode.Auto, "自动下一集"), (SkipMode.Button, "显示按钮"), (SkipMode.Off, "关闭")],
                skips.Credits, v => Engine.Player.Skips = skips with { Credits = v });
            Toggle("每部剧第一集不自动跳过片头", skips.FirstEpisodeException, v => Engine.Player.Skips = skips with { FirstEpisodeException = v }, "第 1 季第 1 集只显示按钮，第一次看可以完整欣赏片头");

            Subtitle("数据来源（从上到下优先）");
            var marks = Engine.MarkCount;
            Entry("⓪ 手动标记（最优先）", marks == 0 ? "播放时在菜单 →「片头片尾标记」里以当前位置标记片头 / 片尾，剧集同一季各集通用"
                : $"已标记 {marks} 部剧 / 电影。播放时在菜单 →「片头片尾标记」里修改或清除", null,
                () => Say("在播放时打开菜单 →「片头片尾标记」，以当前播放位置标记"), 14,
                more: marks == 0 ? [] : [EngineForm.Small(PlayerIcons.DeleteOutline, "全部清除", "清除所有手动标记", () => { Engine.ClearMarks(); Say("已清除所有手动标记"); Draw(); })]);
            Toggle("① 媒体服务器标记", sources.ServerMarkers, v => Saved.SaveSegments(sources with { ServerMarkers = v }), "Emby 4.8+ 的章节标记、Jellyfin 10.10+ 的媒体片段（含 Intro Skipper 插件）。最准确，始终最优先");
            var enabled = sources.Sources.Where(p => p.Enabled).Select(p => Databases[p.Id].Name).ToList();
            var order = Words($"② 第三方数据库：{(enabled.Count == 0 ? "未启用" : string.Join(" → ", enabled))}", 20, PlayerUi.TextSecondary, wrap: true);
            Put("databases", EngineForm.WithHelp(order, "在「设置 → 接口与网络」里填写 Key、调整顺序。"), 20);
            Toggle("③ 章节名识别（兜底）", sources.ChapterNames, v => Saved.SaveSegments(sources with { ChapterNames = v }), "以上都没有数据时，把名为 OP / Opening / 片头、ED / Ending / 片尾 的章节当作片头片尾", 20);
        }

        // ---- 弹幕 ----

        private void BuildDanmaku()
        {
            var saved = Saved.Danmaku;
            var (o, look) = (Options, Engine.Player);
            Intro("播放时按剧名、季和集自动匹配。匹配有误可在播放菜单的弹幕选项中手动选择，同季后续集数会沿用选择。");
            BuildDanmakuServers(saved);
            Toggle("播放时显示弹幕", saved.Enabled, v => Saved.Danmaku = Saved.Danmaku with { Enabled = v }, "关闭后仍可在播放菜单里临时打开", 20);
            Pick("每集弹幕数量上限（超出时按全片等比例随机剔除）", PlaybackOptions.DanmakuCounts.Select(n => (n, n == 0 ? "不限" : $"{n}")).ToList(), o.DanmakuCount, v => o.DanmakuCount = v);
            Pick("字号", PlayerPreferences.DanmakuFonts, look.DanmakuFont, v => look.DanmakuFont = v);
            Pick("不透明度", PlayerPreferences.DanmakuOpacities, look.DanmakuOpacity, v => look.DanmakuOpacity = v);
            Pick("显示区域（滚动弹幕占屏幕的比例）", PlayerPreferences.DanmakuAreas, look.DanmakuArea, v => look.DanmakuArea = v);
            Pick("滚动速度", PlayerPreferences.DanmakuSpeeds, look.DanmakuSpeed, v => look.DanmakuSpeed = v);
            Toggle("显示顶部 / 底部弹幕", o.DanmakuFixed, v => o.DanmakuFixed = v, gap: 20);
            Pick("繁简转换", [(DanmakuConvert.None, "保持原样"), (DanmakuConvert.T2s, "转简体"), (DanmakuConvert.S2t, "转繁体")], o.Convert, v => o.Convert = v);
            Pick("弹幕颜色", [(DanmakuColorMode.None, "保持原样"), (DanmakuColorMode.White, "全部纯白"), (DanmakuColorMode.Partial, "部分彩色"), (DanmakuColorMode.All, "全部彩色")], o.Colors, v => o.Colors = v);
            Entry("屏蔽词", "弹幕内容屏蔽词、搜索结果屏蔽词", o.BlockedCount == 0 ? "未设置" : $"{o.BlockedCount} 个", () =>
            {
                var words = new EngineForm.Field("弹幕内容屏蔽词（包含这些词的弹幕不显示）", o.BlockWords, "剧透,前方高能");
                var search = new EngineForm.Field("搜索结果屏蔽词（不想匹配到的版本）", o.SearchBlockWords, "解说,手语,字幕助听");
                Form("屏蔽词", "多个关键词用逗号分隔", "保存", () =>
                {
                    o.SaveBlockWords(words.Text, search.Text);
                    Say("屏蔽词已保存");
                    return Task.FromResult(true);
                }, words, search);
            });
        }

        // ---- 媒体服务器 ----

        private static string KindName(ServerKind kind) => KindNames[kind];

        private void BuildServers()
        {
            var o = Options;
            void Renamed(Action save) { save(); Engine.Reconnect(); }
            Field("ua", Typed("ua", "播放 UA（自定义后以此 UA 播放；服务器里单独设置的优先）", Saved.UserAgent, Engine.DefaultUserAgent, v => Renamed(() => Saved.UserAgent = v)));
            var client = Typed("client", "客户端名称（上报给 Emby / Jellyfin）", o.ClientName, "Viora", v => Renamed(() => o.ClientName = v));
            var device = Typed("device", "设备名称", o.DeviceName, Engine.DefaultDevice, v => Renamed(() => o.DeviceName = v));
            var names = FormRow.Pair(client, device);
            Put("names", names.View, 20, names.Stops);
            Toggle("API 与图片请求也使用播放 UA", o.UaForApi, v => Renamed(() => o.UaForApi = v), "默认只有视频流使用播放 UA", 20);

            var servers = Engine.VisibleServers();
            Subtitle("聚合搜索", "进入详情页时，会在勾选的服务器上查找同一部作品，列出各服务器的版本供选择、播放中切换。不勾选的服务器不参与查找，只在浏览它自己的媒体库时使用；「搜索」页仍然会搜索所有服务器。");
            if (servers.Length == 0) Text("no-servers", "还没有添加服务器", 20, 22, Muted);
            foreach (var s in servers)
                Toggle(EngineTrialSession.NameOf(s), s.Aggregate, v => Engine.SetAggregate(s.Id, v), KindName(s.Kind), s == servers[0] ? 20 : 10, "aggregate:" + s.Id);

            Subtitle("本地索引", "在本机保存一份片库目录，用于首字母搜索、单字搜索和跨服务器查找同一部片。启动后只同步新增内容，每 30 天完整同步一次。偶尔用、片库特别大或同步总出错的服务器可以关掉：关掉后删除它的本地索引，搜索时输入两个字以上仍会实时查询这台服务器。");
            if (servers.Length == 0) Text("no-servers-2", "还没有添加服务器", 20, 22, Muted);
            foreach (var s in servers)
                Toggle(EngineTrialSession.NameOf(s), s.IndexEnabled, v => Do(async () =>
                {
                    if (v) Say($"正在读取「{EngineTrialSession.NameOf(s)}」的片库…");
                    await Engine.SetIndexed(s.Id, v);
                }), s.IndexEnabled ? "已开启" : "已关闭 · 只实时搜索", s == servers[0] ? 20 : 10, "index:" + s.Id);
            Entry("压缩本地数据库", "精简旧索引、回收空闲空间，保留服务器和观看记录。请先关闭播放，等索引同步结束后操作。", null, () => Do(async () =>
            {
                if (shell._playerWindow is not null || shell._mpvPage is not null || shell._openingStream)
                    throw new FormException("请先关闭播放器，再压缩数据库");
                if (!IsLoaded || XamlRoot is not { } root || !shell.Showing(this)) return;
                // A separate WAL connection allows reads, but VACUUM still takes
                // the writer slot. Keep playback and settings edits out until it returns.
                Flush();
                var progress = new ContentDialog
                {
                    XamlRoot = root, Title = "压缩本地数据库", PrimaryButtonText = "完成", IsPrimaryButtonEnabled = false,
                    Content = "正在整理索引并回收空间，请稍候。完成前请勿退出应用。"
                };
                var running = true;
                progress.Closing += (_, e) => e.Cancel = running && !shell._exiting;
                var shown = progress.ShowAsync();
                string result;
                try
                {
                    var (before, after) = await Engine.CompactIndex();
                    result = $"数据库压缩完成，{PlayerRules.FileSize(before)} → {PlayerRules.FileSize(after)}";
                }
                catch (Exception e) when (e is not OutOfMemoryException) { result = EngineTrialSession.Describe(e); }
                running = false;
                if (shell._exiting || !IsLoaded || XamlRoot != root) return;
                progress.IsPrimaryButtonEnabled = true;
                progress.Content = result;
                await shown;
            }), action: "压缩", icon: PlayerIcons.CleaningServicesOutlined);
        }

        // ---- 接口与网络 ----

        private static readonly Dictionary<string, (string Name, string About, string Address)> Databases = new()
        {
            ["theintrodb"] = ("TheIntroDB", "按 TMDB ID（没有时用 IMDb ID）查询；片头、前情提要、片尾、预告。公开读取，Key 可选", "https://api.theintrodb.org/v4"),
            ["introdb"] = ("IntroDB", "按 IMDb ID 查询；片头、前情提要、片尾，会避开片尾彩蛋。公开读取，Key 可选", "https://api.introdb.app"),
            ["publicmetadb"] = ("PublicMetaDB", "按 TMDB ID 查询；片头、片尾。必须填写 API Key（PublicMetaDB 设置 → API）", "https://publicmetadb.com"),
        };

        private void BuildNetwork()
        {
            Intro("在这里配置第三方服务的地址、API Key 和反向代理。密钥保存在 Windows 凭据管理器中。弹幕源请到「弹幕」分类管理。");
            BuildProxy();
            BuildTmdb();
            BuildRatings();
            BuildSubtitles();
            BuildDatabases();
            Subtitle("应用更新");
            Field("manifest", Typed("manifest", "自定义更新地址（latest.json）", Engine.UpdateManifest, "https://example.com/viora/latest.json", v => Engine.UpdateManifest = v,
                EngineTrialSession.OfficialBuild ? "留空使用 GitHub Releases" : "预览版留空不检查更新"), 14);
        }

        private void BuildProxy()
        {
            Subtitle("反向代理");
            Field("proxy", Typed("proxy", "完整地址（emby-reverse-proxy-go，留空关闭）", Saved.ProxyBase, "https://embyproxy.example.com/proxy/", v =>
            {
                Saved.ProxyBase = EngineTrialSession.ProxyAddress(v);
                Engine.Reconnect();
            }, "下面勾选的服务和服务器线路经过这个代理。示例：https://emby.a.com → …/proxy/https/emby.a.com/443"), 14);

            // A switch needs the address first; services that carry keys need it to be https.
            void Through(string id, string label, string? note, bool on, bool https, Action<bool> set, double gap = 10) => Toggle(label, on && Saved.ProxyBase.Length > 0, v =>
            {
                Flush();
                if (v && Saved.ProxyBase.Length == 0) Say("请先填写上面的反向代理地址");
                else if (v && https && !Saved.ProxyBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) Say("这项需要 HTTPS 的反向代理地址");
                else set(v);
            }, note, gap, "through:" + id);

            Put("through", Heading(20, "经过反向代理的服务", Saved.ProxyBase.Length > 0 ? "打开的服务经上面的地址访问；国内直连不稳定的服务打开即可。内网地址始终直连。" : "先填写上面的地址，才能打开下面的开关。"), 24);
            var tmdb = Saved.Tmdb;
            var segments = Saved.Segments();
            Through("tmdb", "TMDB", "元数据、推荐和图片（image.tmdb.org）", tmdb.UseProxy, false, v => Saved.Tmdb = tmdb with { UseProxy = v }, 14);
            Through("ratings", "外部评分", "OMDb、Trakt、MDBList（IMDb / 烂番茄 / Metacritic）", Saved.RatingsProxied, true, v => Saved.RatingsProxied = v);
            Through("segments", "片头片尾数据库", "TheIntroDB 等第三方片头片尾数据", segments.UseProxy, false, v => Saved.SaveSegments(segments with { UseProxy = v }));
            Through("update", "应用更新", "检查和下载更新", Engine.UpdateProxied, false, v => Engine.UpdateProxied = v);
            Put("server-lines", Heading(20, "媒体服务器线路", "勾选后，登录、浏览、图片和视频播放都会经过代理。也可在添加或编辑服务器时勾选。局域网地址始终直连。"), 14);
            var servers = Engine.VisibleServers();
            if (servers.Length == 0) Text("no-servers", "还没有添加服务器", 16, 20, Muted);
            foreach (var server in servers)
                foreach (var line in server.Lines)
                {
                    var lan = Uri.TryCreate(line.Url, UriKind.Absolute, out var url) && VioraEngineMethods.IsLanHost(url.Host);
                    Through($"{server.Id}/{line.Id}", $"{EngineTrialSession.NameOf(server)} · {line.Name}", lan ? "局域网地址始终直连" : line.Url, line.Proxied && !lan, false,
                        v => { if (lan) Say("局域网地址始终直连"); else Engine.SetLineProxied(server.Id, line.Id, v); });
                }

            Subtitle("系统代理");
            var follow = Engine.Local(SystemProxy.Key);
            Toggle("跟随 Windows 系统代理", follow, v =>
            {
                Engine.SetLocal(SystemProxy.Key, v);
                SystemProxy.Apply(v);
            }, !follow ? "打开后应用里所有请求和视频播放都走系统代理（设置 → 网络和 Internet → 代理）"
                : SystemProxy.Current is { } now ? $"经过 {now}：应用里所有请求和视频播放都走它，局域网地址直连" : "已打开，但系统现在没有开代理：照常直连", 14);
        }

        private void BuildTmdb()
        {
            var builtin = VioraEngineMethods.TmdbBuiltinAvailable();
            var tmdb = Saved.Tmdb;
            Subtitle("TMDB（元数据、推荐、中文标题）", builtin ? "已内置 TMDB 读取令牌，可直接使用；填写自己的令牌后优先使用你的。" : "首页推荐、详情页演职员 / 相似推荐，以及媒体库不是中文时的标题简介补全，都来自 TMDB。");
            Entry("TMDB API", tmdb.BaseUrl.Length > 0 ? tmdb.BaseUrl : "api.themoviedb.org", tmdb.ApiKey.Length > 0 ? "使用自己的令牌" : builtin ? "使用内置令牌" : "未配置", () =>
            {
                var key = new EngineForm.Field("API Key 或读取令牌", tmdb.ApiKey, secret: true);
                var address = new EngineForm.Field("自定义 API 地址（可留空，也可以填自建的 TMDB 反代）", tmdb.BaseUrl, "https://api.themoviedb.org/3");
                Form("TMDB API", builtin ? "已内置读取令牌，可留空直接使用；填写自己的令牌后优先使用你的。" : "填写 TMDB 的 API Key 或读取令牌（themoviedb.org → 设置 → API）。", "保存并测试", async () =>
                {
                    Saved.Tmdb = Saved.Tmdb with { ApiKey = key.Text, BaseUrl = address.Text };
                    if (key.Text.Trim().Length == 0 && !builtin) { Say("已清除 TMDB 设置"); return true; }
                    try
                    {
                        await Engine.TestTmdb();
                        Say("TMDB 连接成功");
                    }
                    catch (Exception e) when (e is not OutOfMemoryException) { Say("已保存，但 TMDB 连接失败：" + EngineTrialSession.Describe(e)); }
                    return true;
                }, key, address);
            }, 20);
        }

        private void BuildRatings()
        {
            Subtitle("评分（OMDb / Trakt / MDBList）", "进入详情页时按作品 ID 查询。几个服务都给出同一种评分（如 IMDb）时，只显示排在前面的服务的，可以用箭头调整顺序。年龄分级是参考信息，不是详细家长指南。");
            var all = Saved.Ratings();
            for (var i = 0; i < all.Length; i++)
            {
                var (p, at) = (all[i], i);
                var (name, title, address) = p.Id switch
                {
                    "omdb" => ("OMDb", "OMDb · IMDb / 烂番茄 / Metacritic", "https://www.omdbapi.com/"),
                    "trakt" => ("Trakt", "Trakt 社区评分", "https://api.trakt.tv"),
                    _ => ("MDBList", "MDBList · 电影和剧集的 IMDb / 烂番茄 / Metacritic / Trakt", "https://api.mdblist.com"),
                };
                Entry(title, p.BaseUrl.Length > 0 ? p.BaseUrl : address, p.Configured ? "已配置" : "未配置", () => EditRating(p, name, address), i == 0 ? 20 : 12, id: "rating:" + p.Id, more:
                [
                    UpDown(true, name, i == 0 ? null : () => Move(-1)), UpDown(false, name, i == all.Length - 1 ? null : () => Move(1)),
                    EngineForm.Switch(name + " 评分", p.Enabled && p.Configured, on =>
                    {
                        if (on && !p.Configured) { Say("请先填写凭据"); return; }
                        Saved.SaveRatings(all.Select(x => x.Id == p.Id ? x with { Enabled = on } : x));
                        Draw();
                    }),
                ]);
                void Move(int by) { Saved.SaveRatings(Moved(all, at, by)); Draw(); }
            }
            Toggle("同步评分凭据", Saved.RatingsSyncKeys(), Saved.SetRatingsSyncKeys, "将自行填写的 Key 和 Client ID 加入配置同步；默认只同步开关与地址");
        }

        private static List<T> Moved<T>(IEnumerable<T> all, int at, int by)
        {
            var list = all.ToList();
            var one = list[at];
            list.RemoveAt(at);
            list.Insert(at + by, one);
            return list;
        }

        private void EditRating(RatingService p, string name, string address)
        {
            var key = new EngineForm.Field(p.Id == "trakt" ? "Trakt Client ID" : name + " API Key", p.ApiKey, secret: true,
                help: p.BuiltIn ? "留空使用构建时配置的凭据" : "留空清除凭据");
            var url = new EngineForm.Field("API 地址（可填写 HTTPS 反代，留空恢复默认）", p.BaseUrl, address);
            Form(name + " 评分", p.Id switch
            {
                "omdb" => "填写 OMDb Key，也可以粘贴申请邮件里的示例链接。用于 IMDb、烂番茄和 Metacritic 评分。",
                "trakt" => "填写 Trakt 应用的 Client ID，公开评分无需登录，也无需 Client Secret。",
                _ => "在 mdblist.com 登录后，到 Preferences 页面的 API Access 生成 Key（免费，每天约 1000 次）。电影和剧集都有 IMDb、烂番茄、Metacritic、Trakt 评分。和 OMDb 同时开启时，同一来源只显示排在前面的那个。",
            }, "保存并测试", async () =>
            {
                if (!HttpsAddress(url.Text)) return false;
                var typed = key.Text.Trim();
                string normal;
                try { normal = typed.Length == 0 ? "" : VioraEngineMethods.RatingNormalizeKey(p.Provider, typed); }
                catch (EngineException) { Say("请检查 Key"); return false; }
                var next = p with { ApiKey = normal, BaseUrl = url.Text.Trim(), Enabled = normal.Length > 0 || p.BuiltIn };
                Saved.SaveRatings(Saved.Ratings().Select(x => x.Id == p.Id ? next : x));
                if (!next.Configured) { Say(name + " 凭据已清除"); return true; }
                try { Say(await Engine.TestRating(p.Provider) is { } trouble ? "配置已保存；" + trouble : name + " 连接成功"); }
                catch (EngineException) { Say("配置已保存；连接测试暂不可用"); }
                return true;
            }, key, url);
        }

        /// <summary>An address that will carry a key: https, without an account or a query. Empty is the usual one.</summary>
        private bool HttpsAddress(string typed)
        {
            var text = typed.Trim();
            if (text.Length == 0 || Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme == "https" && u.UserInfo.Length == 0 && u.Query.Length == 0 && u.Fragment.Length == 0) return true;
            Say("API 地址需要是 https:// 开头、不带账号密码和参数的地址");
            return false;
        }

        private void BuildSubtitles()
        {
            Subtitle("在线字幕", "播放时「字幕 → 在线搜索字幕」会查下面的来源，下载后直接在本机加载，不写入服务器。");
            var now = Saved.Subtitles;
            Entry("射手网（伪）", "中文字幕最全；需要自己的 token（assrt.net 注册后在用户中心领取）", now.AssrtToken.Length > 0 ? "已填写 token" : "未填写", () =>
            {
                var token = new EngineForm.Field("API token", now.AssrtToken, secret: true);
                Form("射手网（伪）", "在 assrt.net 注册登录后，到用户中心复制 32 位的 API token。留空保存即停用。", "保存并测试", async () =>
                {
                    Saved.Subtitles = Saved.Subtitles with { AssrtToken = token.Text };
                    if (token.Text.Trim().Length == 0) { Say("已停用射手网（伪）"); return true; }
                    try { Say(await Engine.TestAssrt() is { } quota ? $"射手网（伪）连接成功：每分钟可请求 {quota} 次" : "射手网（伪）连接成功"); }
                    catch (EngineException e) { Say("已保存，但连接失败：" + EngineTrialSession.Describe(e)); }
                    return true;
                }, token);
            }, 20);
            Entry("OpenSubtitles", "英文等外语字幕最全；不登录每天约 5 次下载，登录自己的账号后更多", now.OsUsername.Length > 0 && now.OsPassword.Length > 0 ? $"已登录 {now.OsUsername}" : "匿名使用", () =>
            {
                var user = new EngineForm.Field("用户名（不是邮箱）", now.OsUsername);
                var password = new EngineForm.Field("密码", now.OsPassword, secret: true);
                Form("OpenSubtitles 账号（可选）", "不登录也能用，但每天只能下载约 5 次。在 opensubtitles.com 免费注册后填在这里，下载次数更多。用户名和密码都留空即退出登录。", "保存并测试", async () =>
                {
                    Saved.Subtitles = Saved.Subtitles with { OsUsername = user.Text, OsPassword = password.Text };
                    if (user.Text.Trim().Length == 0 || password.Text.Length == 0) { Say("OpenSubtitles 将匿名使用"); return true; }
                    try
                    {
                        await Engine.TestOpenSubtitles();
                        Say("OpenSubtitles 登录成功");
                    }
                    catch (EngineException e) { Say("已保存，但登录失败：" + EngineTrialSession.Describe(e)); }
                    return true;
                }, user, password);
            });
        }

        private void BuildDatabases()
        {
            Subtitle("片头片尾数据库", "媒体服务器没有片头片尾标记时，按下面的顺序查询（取第一个有数据的）。");
            var now = Saved.Segments();
            for (var i = 0; i < now.Sources.Length; i++)
            {
                var (p, at) = (now.Sources[i], i);
                var (name, about, address) = Databases[p.Id];
                var must = p.Id == "publicmetadb";
                void Replace(SegmentSource next) => Saved.SaveSegments(now with { Sources = now.Sources.Select(x => x.Id == p.Id ? next : x).ToArray() });
                void Move(int by) { Saved.SaveSegments(now with { Sources = Moved(now.Sources, at, by).ToArray() }); Draw(); }
                Entry($"{"①②③④⑤⑥"[i]} {name}", about, p.ApiKey.Length > 0 ? "已填写 Key" : must ? "未填写 Key" : null, () =>
                {
                    var key = new EngineForm.Field(must ? "API Key（必填）" : "API Key（可选）", p.ApiKey, secret: true);
                    var url = new EngineForm.Field("API 地址（可改为自建反代，留空恢复默认）", p.BaseUrl, address);
                    Form(name, must ? "必须填写 API Key：在 PublicMetaDB 网站的「设置 → API」里生成。" : "公开读取不需要 Key；有 Key 时可获得更高的请求额度。", "保存", () =>
                    {
                        if (!HttpsAddress(url.Text)) return Task.FromResult(false);
                        var typed = key.Text.Trim();
                        // It is of no use without a key, and wanted once one is typed.
                        Replace(p with { ApiKey = typed, BaseUrl = url.Text.Trim(), Enabled = must ? typed.Length > 0 && (p.Enabled || p.ApiKey.Length == 0) : p.Enabled });
                        Say(name + " 已保存");
                        return Task.FromResult(true);
                    }, key, url);
                }, i == 0 ? 20 : 12, id: "database:" + p.Id, more:
                [
                    UpDown(true, name, i == 0 ? null : () => Move(-1)), UpDown(false, name, i == now.Sources.Length - 1 ? null : () => Move(1)),
                    EngineForm.Switch(name, p.Enabled, on =>
                    {
                        if (on && must && p.ApiKey.Length == 0) { Say("PublicMetaDB 需要先点「设置」填写 API Key"); return; }
                        Replace(p with { Enabled = on });
                        Draw();
                    }),
                ]);
            }
        }

        private void BuildDanmakuServers(DanmakuSettings now)
        {
            Subtitle("弹幕源", "默认使用内置弹弹play。最多添加三个兼容 danmu_api 的自定义源，启用后优先匹配，未命中时使用已启用的内置源。");
            var builtin = VioraEngineMethods.DanmakuBuiltinAvailable();
            if (builtin)
                Toggle("内置弹幕源（弹弹play）", now.UseBuiltin, v => Saved.Danmaku = Saved.Danmaku with { UseBuiltin = v });
            else Text("no-builtin", "当前构建未配置内置弹弹play，可添加自定义源。", 12);
            for (var i = 0; i < now.Servers.Length; i++)
            {
                var at = i;
                var name = $"自定义源 {i + 1}";
                var host = Uri.TryCreate(now.Servers[i], UriKind.Absolute, out var u) ? u.Host : "已配置";
                Entry($"{name} · {host}", null, null, () => Edit(at), action: "编辑", id: $"danmaku:{i}",
                    more: [EngineForm.Switch(name, !now.DisabledServers.Contains(i), on =>
                    {
                        var current = Saved.Danmaku;
                        if (current.Servers.SequenceEqual(now.Servers)) Saved.Danmaku = current.SetActive(at, on);
                        else Say("弹幕源列表已变更，请重新操作");
                        Draw();
                    })]);
            }
            if (now.Servers.Length < 3)
                Entry("添加自定义弹幕源", null, null, () => Edit(now.Servers.Length), action: "添加", icon: PlayerIcons.Add);
            if (now.ActiveServers.Length == 0 && !(builtin && now.UseBuiltin))
                Text("no-source", "当前没有启用的弹幕源", 12, 18, Warn);
            Subtitle("显示与过滤");

            void Edit(int at)
            {
                var adding = at == now.Servers.Length;
                var field = new EngineForm.Field("服务器地址", adding ? "" : now.Servers[at], "https://danmu.example.com/token", secret: true);
                Form(adding ? "添加弹幕源" : $"编辑自定义源 {at + 1}",
                    "填写兼容 danmu_api 的完整地址，包含令牌。" + (adding ? "" : "清空地址并保存即可删除。"), "保存并测试", async () =>
                {
                    var url = VioraEngineMethods.DanmakuNormalizeServer(field.Text);
                    _ = now.EditSource(at, url);
                    if (url.Length > 0)
                        try { await VioraEngineMethods.DanmakuTest(url); }
                        catch (EngineException e) { Say("连接失败：" + EngineTrialSession.Describe(e)); return false; }
                    var current = Saved.Danmaku;
                    if (!FormOpen || !shell.Showing(this)) return false;
                    if (!current.Servers.SequenceEqual(now.Servers)) { Say("弹幕源已变更，请重新打开编辑"); return false; }
                    Saved.Danmaku = current.EditSource(at, url);
                    Say(url.Length == 0 ? "已删除弹幕源" : "弹幕源连接成功");
                    return true;
                }, field);
            }
        }

        // ---- 界面与窗口 ----

        private void BuildDisplay()
        {
            var e = Engine;
            Toggle("打开软件时全屏", e.Local(FullscreenOnLaunch), v => e.SetLocal(FullscreenOnLaunch, v), gap: 16);
            Toggle("开始播放时全屏", e.Local(FullscreenOnPlay), v => e.SetLocal(FullscreenOnPlay, v), "退出播放后恢复原来的窗口；连播下一集时保持全屏");
            Pick("桌面图标", [("dark", "默认"), ("light", "日间"), ("system", "跟随系统")], e.LocalText(IconKey) is { Length: > 0 } icon ? icon : "dark", v =>
            {
                e.SetLocalText(IconKey, v);
                shell.ApplyIcon();
            });
            Pick("左侧导航栏", [(false, "默认"), (true, "居中")], shell._compactNavigation, v =>
            {
                try { PreviewSetting.Write(shell.AppearancePath, v ? 1 : 0); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Say("没能保存导航栏设置"); return; }
                shell._compactNavigation = v;
                shell.Layout();
            });
            var tray = shell.ToTray;
            Toggle("关闭窗口时最小化到托盘", tray, v => shell.ToTray = v, tray ? "点关闭只隐藏窗口；单击右下角托盘图标恢复，右键托盘图标可以退出" : "关闭：点关闭直接退出应用");
        }

        // ---- 家长控制 ----

        private void BuildParental()
        {
            Intro("儿童模式下：隐藏标记了「R18」的服务器；按年龄分级过滤影片（服务器按分级过滤，Viora 再检查一遍）；首页推荐换成适合儿童的动画和家庭影片。关闭儿童模式需要家长 PIN。在资源库编辑服务器并勾选 R18，即可在儿童模式下隐藏整个服务器。");
            (int, string)[] ages = [(7, "7 岁以下"), (12, "12 岁以下"), (16, "16 岁以下")];
            var kids = Saved.Parental();
            if (kids.Enabled)
            {
                var words = Words($"儿童模式已开启 · {PlayerPreferences.Label(ages, kids.MaxAge)}", 22, bold: true);
                words.VerticalAlignment = VerticalAlignment.Center;
                Put("on", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { PlayerIcons.Create(PlayerIcons.ChildCare, 32, PlayerUi.Brush(0xFF7BE07B)), words } }, 24);
                var off = EngineForm.Small(PlayerIcons.LockOpen, "关闭儿童模式", "关闭儿童模式", LeaveKids);
                off.HorizontalAlignment = HorizontalAlignment.Left;
                Put("off", off, 20, off);
            }
            else
            {
                Pick("年龄分级", ages, kids.MaxAge, v => Saved.SaveParentalChoices(v, kids.BlockUnrated), 24);
                Toggle("隐藏没有分级的内容", kids.BlockUnrated, v => Saved.SaveParentalChoices(kids.MaxAge, v), "国内资源很多没有分级信息，打开后可能隐藏大量内容");
                var on = EngineForm.Small(PlayerIcons.ChildCare, "开启儿童模式", "开启儿童模式", EnterKids);
                on.HorizontalAlignment = HorizontalAlignment.Left;
                Put("enter", on, 24, on);
            }
            var hidden = Engine.Servers().Count(s => s.Adult);
            if (hidden > 0) Text("adult", $"已标记 R18 的服务器 {hidden} 台，儿童模式下整个隐藏。", 20);
        }

        private void EnterKids()
        {
            var pin = new EngineForm.Field("PIN（4 位数字）", secret: true);
            var again = new EngineForm.Field("再输入一次", secret: true);
            Form("设置家长 PIN", "关闭儿童模式时需要输入这 4 位数字。请记住它：忘记后只能清除应用数据重新设置。", "开启儿童模式", () =>
            {
                var typed = pin.Text.Trim();
                if (typed.Length != 4 || !typed.All(char.IsAsciiDigit)) { Say("PIN 需要是 4 位数字"); return Task.FromResult(false); }
                if (typed != again.Text.Trim()) { Say("两次输入的 PIN 不一样"); return Task.FromResult(false); }
                var kids = Saved.Parental();
                Saved.EnableParental(kids.MaxAge, typed, kids.BlockUnrated);
                Engine.Reconnect();
                Say("儿童模式已开启");
                return Task.FromResult(true);
            }, pin, again);
        }

        private void LeaveKids()
        {
            var pin = new EngineForm.Field("PIN", secret: true);
            var failures = 0;
            Form("关闭儿童模式", "输入家长 PIN", "关闭", async () =>
            {
                if (Saved.DisableParental(pin.Text.Trim()))
                {
                    Engine.Reconnect();
                    Say("儿童模式已关闭");
                    return true;
                }
                failures++;
                pin.Text = "";
                Say(failures >= 3 ? $"PIN 不对（已输错 {failures} 次）" : "PIN 不对");
                // Trying them all takes a while.
                if (failures >= 3) await Task.Delay(TimeSpan.FromSeconds(failures * 2));
                return false;
            }, pin);
        }

        // ---- 关于与更新 ----

        private string? _updateSays;
        private bool _updateFailed, _checking;

        private void Fact(string label, string value, double gap = 12)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var now = Words(value, 22, wrap: true);
            SetColumn(now, 1);
            row.Children.Add(Words(label, 22, PlayerUi.TextTertiary));
            row.Children.Add(now);
            Put(label, row, gap);
        }

        private void BuildAbout()
        {
            var manifest = Engine.UpdateManifest;
            Fact("当前版本", Engine.AppVersion, 16);
            Fact("界面字体", "MiSans（小米）");
            Fact("更新来源", manifest.Length > 0
                ? (Uri.TryCreate(manifest, UriKind.Absolute, out var from) ? from.Host : "请检查自定义地址")
                : EngineTrialSession.OfficialBuild ? "GitHub · RoaycL/Viora" : "预览版未配置更新地址");
            var check = Pill(_checking ? "检查中…" : "检查更新", PlayerIcons.Refresh, _checking ? null : CheckNow);
            var says = Words(_updateSays ?? (Engine.HasUpdateSource ? "" : "请先在「接口与网络 → 应用更新」里填写 latest.json 地址"), 20, _updateFailed ? Bad : PlayerUi.TextSecondary, wrap: true);
            says.VerticalAlignment = VerticalAlignment.Center;
            var line = new Grid { ColumnSpacing = 24 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(says, 1);
            line.Children.Add(check);
            line.Children.Add(says);
            Put("check", line, 20, check);
            Toggle("启动时自动检查更新", Engine.Local(AutoUpdate, true), v => Engine.SetLocal(AutoUpdate, v), gap: 20);
            Toggle("检查测试版", Engine.UpdateBeta, v => Engine.UpdateBeta = v, "打开：测试版和正式版都检查，有更新的就提示；关闭：只检查正式版（测试版可能不稳定）");
            Entry("导出日志", "将本次运行的最近记录保存为文本文件", null, () => Do(ExportLog), action: "导出", icon: PlayerIcons.SaveAlt);
            Entry("打开日志文件夹", "查看本次和上次运行的诊断记录，最多保留 5 个文件", null, () => Do(async () =>
            {
                if (!Directory.Exists(EnginePlaces.LogDir) || !await Windows.System.Launcher.LaunchFolderPathAsync(EnginePlaces.LogDir))
                    Say("无法打开日志文件夹，请检查本地存储权限");
            }), action: "打开", icon: PlayerIcons.OpenInNew);

            var logo = new Image { Height = 28, HorizontalAlignment = HorizontalAlignment.Left, Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/Images/tmdb_logo.png")) };
            var thanks = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 6, Children =
            {
                Words("影视元数据、图片与推荐来自 TMDB（themoviedb.org）", 20),
                Words("This product uses the TMDB API but is not endorsed or certified by TMDB.", 18, PlayerUi.TextTertiary, wrap: true),
                Words("Emby、Jellyfin、Plex、飞牛影视的图标与名称归各自所有者，仅用于标识服务器类型；Jellyfin 图标按 CC BY-SA 4.0 使用。", 18, PlayerUi.TextTertiary, wrap: true),
            } };
            var credit = new Grid { ColumnSpacing = 28 };
            credit.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            credit.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(thanks, 1);
            credit.Children.Add(logo);
            credit.Children.Add(thanks);
            Put("tmdb", new Border { CornerRadius = new CornerRadius(14), Background = PlayerUi.Brush(0x08FFFFFF), Padding = new Thickness(24), Child = credit }, 40);
        }

        private void CheckNow() => Do(async () =>
        {
            (_checking, _updateFailed, _updateSays) = (true, false, "正在检查…");
            Draw();
            try
            {
                var info = await Engine.CheckUpdate();
                _updateSays = info is null ? "已是最新版本" : $"发现新版本 {info.Label}";
                if (info is not null && shell.Showing(this) && await Ask($"发现新版本 {info.Label}", string.IsNullOrWhiteSpace(info.Notes) ? "（没有更新说明）" : info.Notes, "下载并安装", PlayerIcons.Download))
                {
                    var queue = DispatcherQueue;
                    var path = await Engine.DownloadUpdate(info, Path.Combine(Path.GetTempPath(), "Viora", "update"), (received, total) => queue.TryEnqueue(() =>
                    {
                        var next = total is > 0 and var all ? $"正在下载 {info.Label}… {received * 100 / all}%" : $"正在下载 {info.Label}… {received / 1_048_576} MB";
                        if (next == _updateSays) return;
                        _updateSays = next;
                        if (_category == About && shell.Showing(this)) Draw();
                    }));
                    using var installer = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                    {
                        UseShellExecute = false,
                        Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
                    }) ?? throw new InvalidOperationException("未能启动更新安装包，请重试");
                    shell.Quit();
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                (_updateFailed, _updateSays) = (true, e is InvalidOperationException ? e.Message : EngineTrialSession.Describe(e));
            }
            finally { _checking = false; }
        });

        private async Task ExportLog()
        {
            if (await SaveAs($"viora-log-{Stamp}.txt", "日志", ".txt") is not { } path) return;
            await File.WriteAllTextAsync(path, AppLog.Text($"Viora {Engine.AppVersion}（原生版） · {Environment.OSVersion.VersionString} · 服务器 {Engine.Servers().Length} 台"));
            Say("日志已导出：" + path);
        }
    }
}
#endif
