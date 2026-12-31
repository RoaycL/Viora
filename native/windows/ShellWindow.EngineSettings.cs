#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;
using VirtualKey = Windows.System.VirtualKey;

namespace Viora.WinUI;

// Global navigation stays visible. A fixed tab strip and search field share
// the page header; settings and search results scroll in the area below.
internal sealed partial class ShellWindow
{
    private void ShowEngineSettings() => Go(new SettingsPage(this));

    private sealed partial class SettingsPage : EngineListPage
    {
        private const double PanelTop = 204, Inset = 36;

        private static readonly (string Name, string Icon)[] Categories =
        [
            ("播放", PlayerIcons.PlayCircleOutline), ("片头片尾", PlayerIcons.FastForwardOutlined), ("弹幕", PlayerIcons.ChatOutlined),
            ("媒体服务器", PlayerIcons.DnsOutlined), ("接口与网络", PlayerIcons.HubOutlined), ("同步与备份", PlayerIcons.QrCode2),
            ("界面与窗口", PlayerIcons.Tune), ("家长控制", PlayerIcons.ShieldOutlined), ("关于与更新", PlayerIcons.InfoOutlined),
        ];
        internal const int Playback = 0, Skipping = 1, Danmaku = 2, Servers = 3, Network = 4, Sync = 5, Display = 6, Parental = 7, About = 8;

        /// <summary>What the search finds: a title, its category, more words for it.</summary>
        private static readonly (string Title, int Category, string Words)[] Index =
        [
            ("播放预加载", Playback, "预热 流量 下一集"), ("起播预热量", Playback, "预加载 MB"),
            ("播放缓冲", Playback, "缓存 内存 buffer"), ("资源排序", Playback, "多版本 画质优先 速度优先 指定服务器 换源"),
            ("默认字幕", Playback, "字幕语言 简体 繁体 英文 内封 subtitle"), ("还在观看吗", Playback, "连续播放 自动播放 睡着"),
            ("快进 / 快退步长", Playback, "快进 快退 秒"), ("关闭播放器后清除播放缓存", Playback, "缓存 磁盘"), ("立即清除播放缓存", Playback, "缓存 清理"),
            ("自动跳过片头 / 前情提要 / 片尾", Skipping, "跳过 片头 片尾 前情提要 下一集 skip"), ("第一集不自动跳过片头", Skipping, "第一集 片头"),
            ("片头片尾数据来源", Skipping, "TheIntroDB 手动标记 章节 Intro Skipper API Key"),
            ("弹幕源", Danmaku, "弹幕服务器 添加 danmu_api 地址 token 弹弹play"), ("播放时显示弹幕", Danmaku, "弹幕开关"), ("弹幕数量上限", Danmaku, "密度 数量"),
            ("弹幕字号 / 不透明度 / 显示区域 / 速度", Danmaku, "字号 透明度 区域 速度 大小"), ("顶部 / 底部弹幕、繁简转换、弹幕颜色", Danmaku, "繁简 颜色 固定弹幕"),
            ("弹幕屏蔽词", Danmaku, "屏蔽 关键词 剧透"),
            ("播放 UA", Servers, "User-Agent UA 客户端"), ("客户端名称 / 设备名称", Servers, "Emby Jellyfin 设备"), ("API 与图片请求也使用播放 UA", Servers, "UA"),
            ("参与全局搜索", Servers, "聚合搜索 搜索 服务器"), ("参与同片查找", Servers, "聚合 播放 片源 服务器"), ("本地索引", Servers, "索引 搜索 拼音"), ("压缩本地数据库", Servers, "索引 磁盘 空间 清理 SQLite VACUUM"),
            ("反向代理", Network, "代理 proxy emby-reverse-proxy-go 线路"), ("跟随 Windows 系统代理", Network, "系统代理 Clash VPN proxy"),
            ("TMDB API", Network, "TMDB API Key 元数据 推荐 中文标题"), ("评分", Network, "OMDb Trakt MDBList IMDb 烂番茄"),
            ("在线字幕", Network, "字幕 射手网 assrt OpenSubtitles 下载 token 账号"), ("片头片尾数据库", Network, "TheIntroDB 代理"),
            ("自定义更新地址", Network, "latest.json GitHub 更新"),
            ("发送到电视 / 接收配置", Sync, "扫码 二维码 电视 手机 同步"), ("配置备份", Sync, "导入 导出 备份 文件"), ("WebDAV 同步", Sync, "WebDAV 坚果云 同步 云"),
            ("打开软件时全屏", Display, "全屏 启动"), ("开始播放时全屏", Display, "全屏 播放"), ("桌面图标", Display, "图标 任务栏 快捷方式 日间 夜间"),
            ("左侧导航栏", Display, "导航 紧凑 居中"), ("关闭窗口时最小化到托盘", Display, "托盘 关闭 退出 后台"),
            ("家长控制", Parental, "儿童 分级 PIN 年龄"),
            ("检查更新", About, "版本 更新 升级"), ("启动时自动检查更新", About, "自动更新"), ("检查测试版", About, "测试版 预发布 beta"), ("导出日志", About, "日志 log 反馈 问题"),
            ("打开日志文件夹", About, "日志 log 诊断 闪退 崩溃 内存"),
        ];

        private sealed record Part(string Id, FrameworkElement View, (string Key, Control Target)[] Stops, double Gap);

        private readonly ShellWindow shell;
        private readonly StackPanel _list = new() { Spacing = 8, Padding = new Thickness(22) };
        private readonly ScrollViewer _results;
        private readonly ScrollViewer _tabs;
        private readonly List<Button> _hits = [];
        private readonly List<Action> _paintTabs = [];
        private readonly TextBox _find = new() { PlaceholderText = "搜索设置", IsSpellCheckEnabled = false };
        private readonly List<Button> _entries = [];
        private string _listQuery = "";
        private readonly List<Part> _parts = [];
        private readonly Dictionary<string, StackPanel> _places = [];
        private readonly DispatcherQueueTimer _save;
        private readonly Dictionary<string, Action> _unsaved = [];
        private int _category;
        private string[] _shown = [];

        private EngineTrialSession Engine => shell.Engine;
        private EngineSettings Saved => shell.Engine.Settings;
        private PlaybackOptions Options => shell.Engine.Options;

        public SettingsPage(ShellWindow window) : base(0)
        {
            shell = window;
            Column.Padding = new Thickness(Inset);
            var left = ShellLayout.ContentLeft;
            Scroll.Margin = new Thickness(left + 1, PanelTop + 1, ShellLayout.SafeRight + 1, PlayerUi.SafeV + 1);
            var heading = Words("设置", 40, bold: true);
            heading.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
            var search = SearchBox();
            var header = new Grid
            {
                ColumnSpacing = 32, Height = 54, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(left, ShellLayout.SafeTop, ShellLayout.SafeRight + 242, 0),
                ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() },
                Children = { heading, search },
            };
            SetColumn(search, 1);
            header.SizeChanged += (_, _) => search.Width = Math.Clamp(header.ActualWidth - heading.ActualWidth - header.ColumnSpacing, 0, 376);
            Under(header);

            var items = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Background = PlayerUi.Brush(0) };
            _tabs = Sideways(items);
            BindMouseDrag(_tabs, items);
            _tabs.Height = 58;
            _tabs.VerticalAlignment = VerticalAlignment.Top;
            _tabs.Margin = new Thickness(left, 126, ShellLayout.SafeRight, 0);
            AutomationProperties.SetName(_tabs, "设置分类");
            for (var i = 0; i < Categories.Length; i++)
            {
                var tab = CategoryButton(i);
                _entries.Add(tab);
                items.Children.Add(tab);
            }
            items.SizeChanged += (_, _) => RevealTab();
            _tabs.SizeChanged += (_, _) => RevealTab();
            Under(_tabs);
            _results = new ScrollViewer
            {
                Content = _list, Margin = Scroll.Margin, Visibility = Visibility.Collapsed, IsTabStop = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled,
            };
            Under(_results);
            Under(new Border
            {
                Margin = new Thickness(left, PanelTop, ShellLayout.SafeRight, PlayerUi.SafeV), CornerRadius = new CornerRadius(24),
                BackgroundSizing = BackgroundSizing.OuterBorderEdge,
                Background = PlayerUi.Brush(0x0DFFFFFF), BorderBrush = PlayerUi.Brush(0x12FFFFFF), BorderThickness = new Thickness(1),
            });

            _save = DispatcherQueue.CreateTimer();
            _save.Interval = TimeSpan.FromSeconds(.8);
            _save.IsRepeating = false;
            void Save(DispatcherQueueTimer sender, object args) => Flush();
            Loaded += (_, _) => _save.Tick += Save;
            Unloaded += (_, _) => _save.Tick -= Save;
        }

        protected override void Say(string text) => shell.SayOnHome(text);

        public override void Start()
        {
            Draw();
        }

        public override void Return() => Draw();

        // Called on navigation and before disposing the engine, even if the page
        // was replaced before Loaded (and therefore never receives Unloaded).
        internal void Leave()
        {
            LeaveUpdate();
            StopWatchingWebDav();
            _stopReceiver?.Invoke();
            Flush();
        }

        // ---- the categories and the search ----

        private Border SearchBox()
        {
            EngineForm.Bare(_find, 19);
            var clear = new Button { Content = PlayerIcons.Create(PlayerIcons.Close, 20, PlayerUi.Brush(PlayerUi.TextTertiary)), Style = (Style)Application.Current.Resources["VioraShellChromeButton"], Padding = new Thickness(6), BorderThickness = new Thickness(0), MinWidth = 0, MinHeight = 0, Background = PlayerUi.Brush(0), Visibility = Visibility.Collapsed, IsTabStop = false };
            AutomationProperties.SetName(clear, "清除搜索");
            AutomationProperties.SetName(_find, "搜索设置");
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = PlayerIcons.Create(PlayerIcons.Search, 20, PlayerUi.Brush(PlayerUi.TextTertiary));
            SetColumn(_find, 1);
            SetColumn(clear, 2);
            row.Children.Add(icon);
            row.Children.Add(_find);
            row.Children.Add(clear);
            var box = new Border { Height = 48, CornerRadius = new CornerRadius(10), Background = PlayerUi.Brush(0x0FFFFFFF), BorderThickness = new Thickness(1), BorderBrush = PlayerUi.Brush(0), Padding = new Thickness(15, 0, 10, 0), Width = 376, HorizontalAlignment = HorizontalAlignment.Left, Child = row };
            _find.GotFocus += (_, _) => box.BorderBrush = PlayerUi.Brush(0x66FFFFFF);
            _find.LostFocus += (_, _) => box.BorderBrush = PlayerUi.Brush(0);
            box.Tapped += (_, _) => _find.Focus(FocusState.Pointer);
            _find.TextChanged += (_, _) =>
            {
                clear.Visibility = _find.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                // An explicit category selection or Escape may already have restored
                // the list before WinUI delivers the TextChanged notification.
                if (_listQuery != _find.Text.Trim()) DrawList();
            };
            clear.Click += (_, _) => { _find.Text = ""; _find.Focus(FocusState.Programmatic); };
            return box;
        }

        private void DrawList()
        {
            _list.Children.Clear();
            _hits.Clear();
            _listQuery = _find.Text.Trim();
            var searching = _listQuery.Length != 0;
            Scroll.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            _results.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
            if (!searching) return;
            var words = _listQuery.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var hit in Index.Where(e => words.All($"{e.Title} {Categories[e.Category].Name} {e.Words}".ToLowerInvariant().Contains)))
            {
                var result = HitButton(hit.Title, hit.Category);
                _hits.Add(result);
                _list.Children.Add(result);
            }
            if (_hits.Count == 0)
                _list.Children.Add(Words("没有找到相关设置", 22, PlayerUi.TextTertiary));
            _results.ChangeView(null, 0, null, true);
        }

        private void RevealTab()
        {
            var tab = _entries[_category];
            if (!tab.IsLoaded || _tabs.ViewportWidth <= 0) return;
            var left = tab.TransformToVisual(_tabs).TransformPoint(default).X;
            var right = left + tab.ActualWidth - _tabs.ViewportWidth;
            if (left < 0 || right > 0)
                _tabs.ChangeView(Math.Clamp(_tabs.HorizontalOffset + (left < 0 ? left : right), 0, _tabs.ScrollableWidth), null, null, true);
        }

        private Button CategoryButton(int index)
        {
            var (name, icon) = Categories[index];
            var button = Bare(name);
            var label = Words(name, 20, bold: true);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            var glyph = PlayerIcons.Create(icon, 22, PlayerUi.Brush(0xFFFFFFFF));
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            var line = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center,
                Children = { glyph, label },
            };
            var marker = new Border { Height = 4, Width = 40, CornerRadius = new CornerRadius(2), Background = PlayerUi.Brush(Accent), VerticalAlignment = VerticalAlignment.Bottom };
            var face = new Border
            {
                Height = 56, CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 0, 16, 0),
                Child = new Grid { Children = { line, marker } },
            };
            button.Content = face;
            // Keep the nine icons and their labels together at laptop widths.
            // Very small windows still support drag and keyboard scrolling.
            _tabs.SizeChanged += (_, e) =>
            {
                var compact = e.NewSize.Width < 1420;
                line.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
                line.Spacing = compact ? 0 : 10;
                face.Padding = compact ? new Thickness(8, 0, 8, 0) : new Thickness(16, 0, 16, 0);
                line.Margin = new Thickness(0, 0, 0, compact ? 4 : 0);
            };
            var active = false;
            void Paint()
            {
                var chosen = index == _category;
                AutomationProperties.SetItemStatus(button, chosen ? "已选" : "");
                line.Opacity = chosen || active ? 1 : .66;
                marker.Opacity = chosen ? 1 : 0;
                face.Background = PlayerUi.Brush(active ? 0x26FFFFFFu : chosen ? 0x15FFFFFFu : 0);
            }
            _paintTabs.Add(Paint);
            Watch(button, on => { active = on; Paint(); });
            button.GotFocus += (_, _) =>
            {
                if (button.FocusState == FocusState.Keyboard && index != _category) Choose(index, FocusState.Keyboard);
                else if (index == _category) RevealTab();
            };
            button.Click += (_, _) => Choose(index, FocusState.Programmatic);
            return button;
        }

        private Button HitButton(string title, int category)
        {
            var button = Bare($"{title}，{Categories[category].Name}");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            var name = Words(title, 22, wrap: true);
            var face = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(18, 10, 18, 10),
                Child = new StackPanel { Children = { name, Words(Categories[category].Name, 18, PlayerUi.TextTertiary) } },
            };
            button.Content = face;
            Watch(button, on => face.Background = PlayerUi.Brush(on ? 0x24FFFFFFu : 0x0AFFFFFFu));
            button.Click += (_, _) => Choose(category, button.FocusState == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic);
            return button;
        }

        /// <summary>Shows a category; the keys (or the pointer) are on its name then.</summary>
        internal void Choose(int index, FocusState state = FocusState.Programmatic)
        {
            if (_find.Text.Length > 0) _find.Text = "";
            if (_listQuery.Length > 0) DrawList();
            if (index != _category)
            {
                Flush();
                var previous = _category;
                if (previous == Sync) StopWatchingWebDav();
                if (previous == About) LeaveUpdate();
                _category = index;
                _paintTabs[previous]();
                _paintTabs[index]();
                Draw();
            }
            _entries[index].Focus(state);
            RevealTab();
        }

        // ---- the panel ----

        /// <summary>Everything of the category again, as it is saved now. The same things in the same places keep the focus and the scroll.</summary>
        private void Draw()
        {
            Flush();
            _parts.Clear();
            Put("title", Heading(24, Categories[_category].Name), 0);
            switch (_category)
            {
                case Playback: BuildPlayback(); break;
                case Skipping: BuildSkipping(); break;
                case Danmaku: BuildDanmaku(); break;
                case Servers: BuildServers(); break;
                case Network: BuildNetwork(); break;
                case Sync: BuildSync(); break;
                case Display: BuildDisplay(); break;
                case Parental: BuildParental(); break;
                case About: BuildAbout(); break;
            }
            var ids = _parts.Select(p => p.Id).Prepend(Categories[_category].Name).ToArray();
            var focused = XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control at ? Holder(at) : null;
            if (!ids.SequenceEqual(_shown))
            {
                var moved = _shown.FirstOrDefault() != ids[0];
                _shown = ids;
                Clear();
                _places.Clear();
                foreach (var part in _parts)
                {
                    var place = new StackPanel { Margin = new Thickness(0, part.Gap, 0, 0) };
                    _places[part.Id] = place;
                    Column.Children.Add(place);
                }
                if (moved) Scroll.ChangeView(null, 0, null, true);
            }
            foreach (var part in _parts) base.Put(Placed(part.Id, part.View, part.Stops), _places[part.Id]);
            Order(ids);
            // Things came or went around the one in use: back to its place, or to the first there is.
            if (focused is not null && !FormOpen && XamlRoot is { } now && (FocusManager.GetFocusedElement(now) is not Control still || Holder(still) is null))
                (_parts.FirstOrDefault(p => p.Id == focused && p.Stops.Length > 0) ?? _parts.FirstOrDefault(p => p.Stops.Length > 0))?.Stops[0].Target.Focus(FocusState.Programmatic);
        }

        private string? Holder(DependencyObject at)
        {
            for (var x = at; x is not null; x = VisualTreeHelper.GetParent(x))
                if (x is StackPanel p && _places.FirstOrDefault(e => ReferenceEquals(e.Value, p)).Key is { } id) return id;
            return null;
        }

        private void Put(string id, FrameworkElement view, double gap, params Control[] stops) =>
            _parts.Add(new Part(id, view, stops.Select((s, i) => ($"{i}", s)).ToArray(), gap));

        private static FrameworkElement Heading(double size, string text, string? help = null)
        {
            var words = Words(text, size);
            words.FontWeight = new() { Weight = 600 };
            AutomationProperties.SetHeadingLevel(words, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            return EngineForm.WithHelp(words, help);
        }

        /// <summary>A heading inside the category, with room above.</summary>
        private void Subtitle(string text, string? help = null) => Put("sub:" + text, Heading(21, text, help), 36);

        private void Text(string id, string text, double gap = 16, double size = 18, uint color = PlayerUi.TextTertiary)
        {
            var words = Words(text, size, color, wrap: true);
            words.LineHeight = size * (size == 18 ? 1.6 : 1.45);
            Put(id, words, gap);
        }

        private void Intro(string text) => _parts[0] = _parts[0] with { View = Heading(24, Categories[_category].Name, text) };

        private void Toggle(string label, bool on, Action<bool> set, string? note = null, double gap = 12, string? id = null)
        {
            var toggle = new EngineForm.Toggle(label, on, v => { set(v); Draw(); }, note, compact: true);
            Put(id ?? label, toggle.View, gap, toggle.View);
        }

        private void Pick<T>(string label, IReadOnlyList<(T Value, string Label)> options, T now, Action<T> set, double gap = 20)
        {
            var same = EqualityComparer<T>.Default;
            var text = options.FirstOrDefault(o => same.Equals(o.Value, now)).Label ?? $"{now}";
            var row = EngineForm.Picker(label, text, by => OpenMenu("", () => options.Select(o => new PlayerMenuItem(o.Label, "", () => { set(o.Value); Draw(); })
            {
                Ticked = same.Equals(o.Value, now), ClosesAll = true,
            }).ToList(), by, width: EngineForm.PickerMenuWidth(options.Select(o => o.Label), by.ActualWidth)));
            Put(label, row, gap, row);
        }

        /// <summary>A row with 「设置」 (or another action) at its end, and what else it needs before that.</summary>
        private void Entry(string title, string? note, string? status, Action configure, double gap = 12, string? action = null, string? icon = null, string? id = null, params Control[] more)
        {
            var word = action ?? "设置";
            Control[] controls = [.. more, EngineForm.Small(icon ?? PlayerIcons.Tune, word, word + title, configure)];
            Put(id ?? title, EngineForm.Entry(title, note, status, controls), gap, controls);
        }

        private static Button UpDown(bool up, string name, Action? run) =>
            EngineForm.Small(up ? PlayerIcons.ArrowUpward : PlayerIcons.ArrowDownward, null, (up ? "上移 " : "下移 ") + name, run);

        /// <summary>A box that saves by itself, 0.8 s after the last key and when it is left.</summary>
        private EngineForm.Field Typed(string id, string label, string value, string hint, Action<string> save, string? helper = null)
        {
            var field = new EngineForm.Field(label, value, hint, compact: true, help: helper);
            var kept = value;
            field.Changed = () =>
            {
                if (!shell.Showing(this)) return;
                _unsaved[id] = () =>
                {
                    if (field.Text == kept) return;
                    kept = field.Text;
                    save(field.Text);
                };
                _save.Stop();
                _save.Start();
            };
            field.Input.LostFocus += (_, _) => Flush();
            return field;
        }

        private void Flush()
        {
            _save.Stop();
            if (_unsaved.Count == 0) return;
            var all = _unsaved.Values.ToArray();
            _unsaved.Clear();
            foreach (var save in all)
                try { save(); }
                catch (Exception e) when (e is FormException or EngineException)
                {
                    AppLog.Write($"operation=settings stage=save outcome=failed errorCode={e.GetType().Name}");
                    Say(EngineTrialSession.Describe(e));
                }
        }

        private void Field(string id, EngineForm.Field field, double gap = 16) => Put(id, field.View, gap, field.Stops.ToArray());

        /// <summary>Work that takes a while; what goes wrong is said, and the page shows what is true afterwards.</summary>
        private async void Do(Func<Task> work)
        {
            try { await work(); }
            catch (Exception e) when (e is not OutOfMemoryException) { Say(EngineTrialSession.Describe(e)); }
            if (shell.Showing(this) && !FormOpen) Draw();
        }

        /// <summary>A form in the compact size of this page.</summary>
        private void Form(string title, string? about, string saveLabel, Func<Task<bool>> save, params FormRow[] rows) =>
            OpenFormDialog(title, about, rows, save, saveLabel, () => { if (shell.Showing(this)) Draw(); });

        // ---- keys: search, tabs, then the active category ----

        private bool OnPanel => XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject at && Holder(at) is not null;

        public override bool FocusFirst(FocusState state)
        {
            if (_listQuery.Length > 0) return _hits.Count > 0 && _hits[0].Focus(state) || _find.Focus(state);
            return _entries[_category].Focus(state);
        }

        public override bool Navigate(VirtualKey key)
        {
            if (FormOpen || Busy) return base.Navigate(key);
            var at = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
            if (OnPanel)
            {
                if (key == VirtualKey.Up && _parts.FirstOrDefault(p => p.Stops.Any(s => s.Target.IsEnabled)) is { } first &&
                    first.Stops.Any(s => s.Target == at)) return FocusFirst(FocusState.Keyboard);
                if (base.Navigate(key)) return true;
                return key == VirtualKey.Left && FocusFirst(FocusState.Keyboard);
            }
            if (at == _find)
            {
                if (key == VirtualKey.Down) FocusFirst(FocusState.Keyboard);
                return true;
            }
            if (at is Button hit && _hits.IndexOf(hit) is var row and >= 0)
            {
                if (key == VirtualKey.Up && row == 0) _find.Focus(FocusState.Keyboard);
                else if (key == VirtualKey.Up) _hits[row - 1].Focus(FocusState.Keyboard);
                else if (key == VirtualKey.Down && row + 1 < _hits.Count) _hits[row + 1].Focus(FocusState.Keyboard);
                return key != VirtualKey.Left;
            }
            switch (key)
            {
                case VirtualKey.Left when _category == 0: return false;
                case VirtualKey.Left: Choose(_category - 1, FocusState.Keyboard); break;
                case VirtualKey.Right when _category + 1 < _entries.Count: Choose(_category + 1, FocusState.Keyboard); break;
                case VirtualKey.Up: _find.Focus(FocusState.Keyboard); break;
                case VirtualKey.Down:
                    if (_listQuery.Length > 0) FocusFirst(FocusState.Keyboard);
                    else _parts.SelectMany(p => p.Stops).Select(s => s.Target).FirstOrDefault(t => t.IsEnabled)?.Focus(FocusState.Keyboard);
                    break;
            }
            return true;
        }

        public override bool Dismiss()
        {
            if (base.Dismiss()) return true;
            if (_find.Text.Length > 0)
            {
                _find.Text = "";
                if (_listQuery.Length > 0) DrawList();
                FocusFirst(FocusState.Programmatic);
                return true;
            }
            if (!OnPanel) return false;
            return FocusFirst(FocusState.Keyboard);
        }
    }
}
#endif
