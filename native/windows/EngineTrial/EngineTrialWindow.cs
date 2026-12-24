// The media-server window, on the Rust engine: sign in, libraries, items / episodes,
// versions, playback with progress reports, plus 观看记录 / 收藏 / 搜索 modes that the
// main shell opens. Built in code (no XAML); compiled when the engine DLL and its C#
// bindings are passed (-p:VioraEngine=true). Also: Viora.Native.Windows.exe --engine-trial
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using WinMediaSource = Windows.Media.Core.MediaSource;
using Windows.Media.Playback;
using Windows.Security.Credentials;

namespace Viora.WinUI.EngineTrial;

/// <summary>Windows Credential Manager (per user, encrypted by Windows).</summary>
internal sealed class CredentialVault : ISecretVault
{
    private const string Resource = "Viora engine trial";
    private readonly PasswordVault _vault = new();

    public string? Get(string key)
    {
        try
        {
            var credential = _vault.Retrieve(Resource, key);
            credential.RetrievePassword();
            return credential.Password;
        }
        catch (Exception)
        {
            return null; // not saved (Retrieve throws for a missing entry)
        }
    }

    public void Put(string key, string? value)
    {
        try
        {
            try { _vault.Remove(_vault.Retrieve(Resource, key)); } catch (Exception) { }
            if (!string.IsNullOrEmpty(value)) _vault.Add(new PasswordCredential(Resource, key, value));
        }
        catch (Exception e)
        {
            // Only costs the convenience: sign in again next time. Never log the value.
            System.Diagnostics.Debug.WriteLine($"engine trial vault: could not save {key} (0x{e.HResult:X8})");
        }
    }

    public IReadOnlyCollection<string> Keys()
    {
        try
        {
            return _vault.FindAllByResource(Resource).Select(c => c.UserName).ToArray();
        }
        catch (Exception)
        {
            return []; // FindAllByResource throws when nothing is saved
        }
    }
}

/// <summary>What the window shows after sign-in, besides the libraries.</summary>
internal enum EngineMode { Home, Library, History, Favorites, Search, Settings, Downloads, Player }

internal sealed class EngineTrialWindow : Window
{
    public static bool Requested(string[] arguments) =>
        arguments.Contains("--engine-trial") || Environment.GetEnvironmentVariable("VIORA_ENGINE_TRIAL") == "1";

    private const long ReportEveryMs = 10_000;

    private readonly EngineTrialSession _trial;
    private readonly ComboBox _kind = new() { Header = "服务器类型", MinWidth = 240 };
    private readonly TextBox _address = new() { Header = "地址", PlaceholderText = "http://192.168.1.10:8096" };
    private readonly TextBox _username = new() { Header = "用户名" };
    private readonly PasswordBox _password = new() { Header = "密码" };
    private readonly Button _signIn = new() { Content = "登录" };
    private readonly Button _forget = new() { Content = "忘记保存的密码" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Microsoft.UI.Colors.Salmon) };
    private readonly ListView _libraryList = new() { SelectionMode = ListViewSelectionMode.Single };
    private readonly TextBlock _heading = new() { FontSize = 22, TextWrapping = TextWrapping.Wrap };
    private readonly ListView _itemList = new() { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
    /// <summary>Titles as a poster wall (virtualized; posters load in a second pass, see OnPosterContainer).</summary>
    private readonly GridView _posterGrid = new()
    {
        SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, Visibility = Visibility.Collapsed,
        ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(PosterTemplate),
    };
    private const string PosterTemplate =
        "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
        "<Grid Width=\"160\" RowSpacing=\"6\" Margin=\"4\"><Grid.RowDefinitions><RowDefinition Height=\"240\"/><RowDefinition Height=\"40\"/></Grid.RowDefinitions>" +
        "<Border CornerRadius=\"6\" Background=\"#26FFFFFF\"><Image Stretch=\"UniformToFill\"/></Border>" +
        "<TextBlock Grid.Row=\"1\" FontSize=\"13\" TextWrapping=\"Wrap\" MaxLines=\"2\" TextTrimming=\"CharacterEllipsis\"/>" +
        "</Grid></DataTemplate>";
    private const uint PosterWidth = 320; // 160 px cards at up to 200% scaling
    private PosterCache? _posters;
    private readonly Button _back = new() { Content = "返回" };
    private readonly Button _sync = new() { Content = "WebDAV 同步" };
    private readonly Button _lines = new() { Content = "线路测速" };
    private readonly ListView _settingsList = new() { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, Visibility = Visibility.Collapsed };
    private readonly TextBox _searchBox = new() { Header = "搜索", PlaceholderText = "片名、拼音或首字母，回车搜索", Visibility = Visibility.Collapsed };
    private readonly EngineMode _mode;
    /// <summary>The history / favorites / search list, to come back to from a series.</summary>
    private MediaItem[]? _modeItems;
    private string _modeTitle = "";
    private readonly Grid _playerLayer = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Black), Visibility = Visibility.Collapsed };
    private readonly MediaPlayerElement _video = new() { AreTransportControlsEnabled = true, Stretch = Stretch.Uniform };
    private readonly DanmakuLayer _danmaku = new();
    private readonly TextBlock _playerStatus = new() { Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), Margin = new Thickness(16) };

    private static readonly (ServerKind Kind, string Label)[] Kinds =
        [(ServerKind.Emby, "Emby"), (ServerKind.Jellyfin, "Jellyfin"), (ServerKind.Fnos, "飞牛影视"), (ServerKind.Plex, "Plex")];

    private MediaLibrary[] _libraries = [];
    private MediaItem[] _shown = [];
    private MediaItem[] _libraryItems = [];
    private MediaLibrary? _library;
    private MediaItem? _series;
    private bool _busy;

    private MediaPlayer? _player;
    private TrialPlayback? _playing;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _reporter;
    private bool _triedTranscode;

    /// <summary>The shell's session: used as is, not closed with this window.</summary>
    private readonly bool _shared;

    public EngineTrialWindow(EngineMode mode = EngineMode.Library) : this(mode, null) { }

    internal EngineTrialWindow(EngineMode mode, EngineTrialSession? shared)
    {
        _mode = mode;
        Title = mode switch
        {
            EngineMode.History => "Viora · 观看记录",
            EngineMode.Favorites => "Viora · 收藏",
            EngineMode.Search => "Viora · 搜索",
            EngineMode.Settings => "Viora · 设置",
            EngineMode.Home => "Viora · 首页",
            EngineMode.Downloads => "Viora · 下载",
            _ => "Viora · 媒体服务器",
        };
        _shared = shared is not null;
        _trial = shared ?? NewSession();
        foreach (var (_, label) in Kinds) _kind.Items.Add(label);
        _kind.SelectedIndex = 0;
        Content = Layout();
        Closed += (_, _) =>
        {
            ClosePlayer();
            _trial.Downloads(DownloadDir).SetListener(null);
            if (!_shared) _trial.Dispose();
        };

        if (mode == EngineMode.Downloads) ShowDownloads();
        if (mode == EngineMode.Settings) ShowSettings();
        else if (mode == EngineMode.Player) { }
        else if (_trial.LastServer() is { } saved)
        {
            _kind.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, k => k.Kind == saved.Kind));
            _address.Text = saved.Address;
            _username.Text = saved.Username;
            _ = Run("正在用保存的登录信息登录…", async () =>
            {
                if (await _trial.Resume() is { } found) ShowLibraries(found);
                else _status.Text = "";
            });
        }
    }

    private UIElement Layout()
    {
        _signIn.Click += (_, _) => _ = SignIn();
        _password.KeyDown += (sender, e) => { if (e.Key == Windows.System.VirtualKey.Enter) _ = SignIn(); };
        _forget.Click += (_, _) =>
        {
            _trial.ForgetCurrent();
            _password.Password = "";
            _libraryList.ItemsSource = null;
            _itemList.ItemsSource = null;
            _status.Text = "已删除这台服务器保存的密码和登录状态";
        };
        _libraryList.SelectionChanged += (_, _) =>
        {
            if (_libraryList.SelectedIndex is var i and >= 0 && i < _libraries.Length) _ = OpenLibrary(_libraries[i]);
        };
        _itemList.ItemClick += (sender, e) =>
        {
            var i = _itemList.Items.IndexOf(e.ClickedItem);
            if (_downloadEntries is { } downloads)
            {
                if (i >= 0 && i < downloads.Length) _ = ChooseDownload(downloads[i]);
                return;
            }
            if (_homeEntries is { } home && _series is null)
            {
                if (i < 0 || i >= home.Count) return;
                switch (home[i])
                {
                    case HomeEntry.Item item: _ = Choose(item.Value); break;
                    case HomeEntry.Card { OnServer: { } onServer }: _ = Choose(onServer); break;
                    case HomeEntry.Card card: _heading.Text = $"这个服务器上没有《{card.Value.Title}》"; break;
                }
                return;
            }
            if (i >= 0 && i < _shown.Length) _ = Choose(_shown[i]);
        };
        _posterGrid.ItemClick += (_, e) => { if (e.ClickedItem is MediaItem item) _ = Choose(item); };
        _posterGrid.RightTapped += (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is MediaItem item) _ = ItemActions(item);
        };
        _posterGrid.ContainerContentChanging += OnPosterContainer;
        _itemList.RightTapped += (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not { } row) return;
            var i = _itemList.Items.IndexOf(row);
            if (_downloadEntries is { } downloads) { if (i >= 0 && i < downloads.Length) _ = RemoveDownload(downloads[i]); }
            else if (_homeEntries is null && i >= 0 && i < _shown.Length) _ = ItemActions(_shown[i]);
        };
        _lines.Click += (_, _) => _ = OpenLines();
        _back.Click += (_, _) => Back();
        _sync.Click += (_, _) => _ = EditWebDav();
        _settingsList.ItemClick += (_, e) =>
        {
            var i = _settingsList.Items.IndexOf(e.ClickedItem);
            if (i >= 0) _ = OpenSetting(i);
        };
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            var query = _searchBox.Text.Trim();
            if (query.Length > 0) _ = LoadMode($"搜索「{query}」", async () =>
            {
                var found = await _trial.Search(query);
                _status.Text = _trial.SearchMissed.Count > 0 ? $"没连上：{string.Join("、", _trial.SearchMissed)}，结果里没有它们" : "";
                return found;
            });
        };

        var form = new StackPanel { Spacing = 12, Width = 360 };
        foreach (var element in new UIElement[]
                 {
                     new TextBlock { Text = "Rust 引擎负责联网和数据，这个窗口只画界面。密码存在 Windows 凭据管理器，不进引擎数据库；下次打开自动登录。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 },
                     _searchBox,
                     _kind, _address, _username, _password,
                     new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _signIn, _forget, _sync, _lines } },
                     _status,
                     new TextBlock { Text = "媒体库", FontSize = 18, Margin = new Thickness(0, 12, 0, 0) },
                 })
            form.Children.Add(element);
        var left = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
        left.Children.Add(form);
        Grid.SetRow(_libraryList, 1);
        left.Children.Add(_libraryList);

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { _back, _heading } };
        _back.Visibility = Visibility.Collapsed;
        var right = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
        right.Children.Add(header);
        Grid.SetRow(_itemList, 1);
        right.Children.Add(_itemList);
        Grid.SetRow(_posterGrid, 1);
        right.Children.Add(_posterGrid);
        Grid.SetRow(_settingsList, 1);
        right.Children.Add(_settingsList);

        var browse = new Grid
        {
            Padding = new Thickness(32),
            ColumnSpacing = 32,
            ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() },
        };
        browse.Children.Add(left);
        Grid.SetColumn(right, 1);
        browse.Children.Add(right);

        var closePlayer = new Button { Content = "关闭播放", Margin = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        closePlayer.Click += (_, _) => LeavePlayer();
        _playerStatus.VerticalAlignment = VerticalAlignment.Top;
        _playerLayer.Children.Add(_video);
        _playerLayer.Children.Add(_danmaku);
        _playerLayer.Children.Add(_playerStatus);
        _playerLayer.Children.Add(closePlayer);
        var subtitles = new Button { Content = "在线字幕", Margin = new Thickness(16, 16, 128, 16), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        subtitles.Click += (_, _) => _ = OpenOnlineSubtitles();
        _playerLayer.Children.Add(subtitles);
        _skip.Click += (_, _) => SkipCurrent();
        _playerLayer.Children.Add(_skip);
        _playerLayer.KeyDown += (sender, e) => { if (e.Key == Windows.System.VirtualKey.Escape) LeavePlayer(); };

        var root = new Grid();
        root.Children.Add(browse);
        root.Children.Add(_playerLayer);
        return root;
    }

    /// <summary>One step at a time; failures land in the status line in Chinese.</summary>
    private async Task Run(string busyText, Func<Task> step, TextBlock? target = null)
    {
        if (_busy) return;
        var line = target ?? _status;
        _busy = true;
        _signIn.IsEnabled = false;
        line.Text = busyText;
        try
        {
            await step();
        }
        catch (Exception e)
        {
            line.Text = EngineTrialSession.Describe(e);
        }
        finally
        {
            _busy = false;
            _signIn.IsEnabled = true;
        }
    }

    private Task SignIn() => Run("正在登录…", async () =>
    {
        var kind = Kinds[Math.Max(0, _kind.SelectedIndex)].Kind;
        var found = await _trial.SignIn(kind, _address.Text, _username.Text, _password.Password);
        _password.Password = "";
        ShowLibraries(found);
    });

    private void ShowLibraries(MediaLibrary[] found)
    {
        _libraries = found;
        _libraryList.ItemsSource = found.Select(l => l.Name).ToList();
        _status.Text = found.Length == 0 ? "登录成功，但这个账号看不到任何媒体库" : $"已登录，{found.Length} 个媒体库";
        if (_downloadEntries is not null) return; // the downloads page stays; signing in only lets paused ones resume
        _heading.Text = "选一个媒体库";
        TextList();
        _itemList.ItemsSource = null;
        if (found.Length > 0) _libraryList.Focus(FocusState.Programmatic);
        // Called inside Run (sign-in); start the list once that step has finished.
        switch (_mode)
        {
            case EngineMode.Home:
                DispatcherQueue.TryEnqueue(() => _ = Run("首页 · 正在读取…", async () => ShowHome(await _trial.Home()), _heading));
                break;
            case EngineMode.History:
                DispatcherQueue.TryEnqueue(() => _ = LoadMode("观看记录", _trial.History));
                break;
            case EngineMode.Favorites:
                DispatcherQueue.TryEnqueue(() => _ = LoadMode("收藏", _trial.Favorites));
                break;
            case EngineMode.Search:
                _searchBox.Visibility = Visibility.Visible;
                _heading.Text = "输入片名、拼音或首字母，回车搜索";
                _searchBox.Focus(FocusState.Programmatic);
                break;
        }
    }

    /// <summary>Home lines (headers, server items, TMDB cards); null when another list is shown.</summary>
    private List<HomeEntry>? _homeEntries;

    private void ShowHome(List<HomeEntry> entries)
    {
        _downloadEntries = null;
        _homeEntries = entries;
        _modeItems = null;
        _library = null;
        _series = null;
        _shown = [];
        TextList();
        _itemList.ItemsSource = entries.Select(e => e switch
        {
            HomeEntry.Header h => $"—— {h.Text} ——",
            HomeEntry.Item i => Describe(i.Value),
            HomeEntry.Card c => $"{c.Value.Title}{(c.Value.Year is { } y ? $" · {y}" : "")}" +
                                $"{(c.Value.Rating is double r && r > 0 ? $" · ★{r:0.0}" : "")}" +
                                (c.OnServer is null ? " · 服务器上没有" : " · 服务器上有"),
            _ => "",
        }).ToList();
        _heading.Text = entries.Count == 0 ? "首页 · 还没有内容" : "首页";
        _back.Visibility = Visibility.Collapsed;
        if (entries.Count > 0) _itemList.Focus(FocusState.Programmatic);
    }

    private Task LoadMode(string title, Func<Task<MediaItem[]>> read) => Run($"{title} · 正在读取…", async () =>
    {
        var items = await read();
        _modeItems = items;
        _homeEntries = null;
        _modeTitle = title;
        _library = null;
        _series = null;
        Show(items, items.Length == 0 ? $"{title} · 没有内容" : $"{title} · {items.Length} 项");
        if (items.Length > 0) _posterGrid.Focus(FocusState.Programmatic);
    }, _heading);

    /// <summary>A search result from another server: that server becomes the current one, then the title opens.</summary>
    private async Task SwitchThenChoose(string serverId, MediaItem item)
    {
        var switched = false;
        await Run($"切换到「{_trial.ServerName(serverId)}」…", async () =>
        {
            var found = await _trial.SwitchTo(serverId);
            _libraries = found;
            _libraryList.ItemsSource = found.Select(l => l.Name).ToList();
            _status.Text = $"已切换，{found.Length} 个媒体库";
            switched = true;
        }, _heading);
        if (!switched) return;
        if (_modeItems is { } items) Show(items, $"{_modeTitle} · {items.Length} 项");
        await Choose(item);
    }

    private Task OpenLibrary(MediaLibrary library) => Run($"{library.Name} · 正在读取…", async () =>
    {
        var items = await _trial.Items(library.Id);
        _library = library;
        _modeItems = null;
        _homeEntries = null;
        _libraryItems = items;
        _series = null;
        Show(items, $"{library.Name} · {items.Length} 项");
    }, _heading);

    private void Show(MediaItem[] items, string title)
    {
        _downloadEntries = null;
        _shown = items;
        _itemList.ItemsSource = null;
        _itemList.Visibility = Visibility.Collapsed;
        _posterGrid.Visibility = Visibility.Visible;
        _posterGrid.ItemsSource = items;
        _heading.Text = title;
        _back.Visibility = _series is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Home, downloads and the like are text rows: the poster wall steps aside.</summary>
    private void TextList()
    {
        _posterGrid.ItemsSource = null;
        _posterGrid.Visibility = Visibility.Collapsed;
        if (_settingsList.Visibility != Visibility.Visible) _itemList.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Phase 0: the caption at once (fast scrolling shows names); phase 1: the poster,
    /// from disk or the server, set only if the card still shows that title.
    /// </summary>
    private void OnPosterContainer(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Grid card || args.Item is not MediaItem item) return;
        var image = (Image)((Border)card.Children[0]).Child;
        if (args.InRecycleQueue) { image.Source = null; return; }
        if (args.Phase == 0)
        {
            image.Source = null;
            ((TextBlock)card.Children[1]).Text = Describe(item) + (_trial.ServerOf(item) is { } on ? $" · 在「{_trial.ServerName(on)}」" : "");
            args.RegisterUpdateCallback(1, OnPosterContainer);
            return;
        }
        _posters ??= new PosterCache(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Viora", "EngineTrial", "posters"),
            _trial.PosterRequest);
        var container = args.ItemContainer;
        _ = LoadPoster(container, image, item);
    }

    private async Task LoadPoster(Microsoft.UI.Xaml.Controls.Primitives.SelectorItem container, Image image, MediaItem item)
    {
        var path = await _posters!.File(item, PosterWidth);
        if (path is null || !ReferenceEquals(container.Content, item)) return;
        image.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = (int)PosterWidth, UriSource = new Uri(path) };
    }

    private static string Describe(MediaItem item)
    {
        var mark = item.Kind switch { ItemKind.Series => "剧集", ItemKind.Episode => "", _ => "" };
        var progress = item.UserData is { Played: false, PositionMs: > 0 } d ? $" · 看到 {TimeSpan.FromMilliseconds(d.PositionMs):h\\:mm\\:ss}" : "";
        var played = item.UserData is { Played: true } ? " · 已看完" : "";
        return $"{EngineTrialSession.Caption(item)}{(mark.Length > 0 ? " · " + mark : "")}{progress}{played}";
    }

    private void Back()
    {
        if (_series is null) return;
        _series = null;
        if (_homeEntries is { } home) ShowHome(home);
        else if (_modeItems is { } items) Show(items, $"{_modeTitle} · {items.Length} 项");
        else if (_library is { } library) Show(_libraryItems, $"{library.Name} · {_libraryItems.Length} 项");
    }

    private Task Choose(MediaItem item) => _trial.ServerOf(item) is { } elsewhere ? SwitchThenChoose(elsewhere, item) : item.Kind switch
    {
        ItemKind.Series => Run($"{item.Name} · 正在读取分集…", async () =>
        {
            var episodes = await _trial.Episodes(item);
            _series = item;
            Show(episodes, $"{item.Name} · {episodes.Length} 集");
        }, _heading),
        ItemKind.Movie or ItemKind.Episode => Play(item),
        _ => Task.CompletedTask,
    };

    private Task Play(MediaItem item) => Run($"{item.Name} · 正在打开…", async () =>
    {
        var info = await _trial.Versions(item);
        var source = info.Sources[0];
        if (info.Sources.Length > 1)
        {
            var list = new ListView { ItemsSource = info.Sources.Select(VersionCaption).ToList(), SelectedIndex = 0 };
            var dialog = new ContentDialog
            {
                Title = "选择版本", Content = list, PrimaryButtonText = "播放", CloseButtonText = "取消",
                XamlRoot = DialogRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) { _heading.Text = item.Name; return; }
            source = info.Sources[Math.Max(0, list.SelectedIndex)];
        }
        var playback = await _trial.Open(item, info, source);
        _heading.Text = _series is { } s ? s.Name : _library?.Name ?? "";
        StartPlayer(playback);
    }, _heading);

    // ---- 设置（EngineMode.Settings）: the stable app's sections, one dialog each. ----

    private static readonly string[] SettingNames =
        ["反向代理", "播放 User-Agent", "TMDB", "在线字幕（OpenSubtitles / 射手网）", "外部评分（OMDb / Trakt / MDBList）", "儿童模式", "弹幕", "WebDAV 同步", "检查更新", "从稳定版导入", "片头片尾数据源", "局域网接收配置（手机扫码 / 别的设备发来）", "发送配置到局域网里的设备"];

    private void ShowSettings()
    {
        _itemList.Visibility = Visibility.Collapsed;
        _posterGrid.Visibility = Visibility.Collapsed;
        _settingsList.Visibility = Visibility.Visible;
        var kids = _trial.Settings.Parental();
        _settingsList.ItemsSource = SettingNames
            .Select(n => n == "儿童模式" && kids.Enabled ? $"儿童模式（已开启，{kids.MaxAge} 岁以下）" : n).ToList();
        _heading.Text = "设置（和稳定版相同，WebDAV 同步会带上；密码和 Key 存在 Windows 凭据管理器）";
    }

    private XamlRoot? _dialogRoot;
    private Action<string>? _say;
    private XamlRoot DialogRoot => _dialogRoot ?? Content.XamlRoot;

    /// <summary>
    /// The shell's 设置 page opens these same dialogs over its own window; this window stays
    /// hidden and what it would say in its status lines goes to <paramref name="say"/>.
    /// </summary>
    internal Task OpenSettingFor(int index, XamlRoot root, Action<string> say)
    {
        if (_dialogRoot is null)
        {
            _heading.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => { if (_heading.Text.Length > 0) _say?.Invoke(_heading.Text); });
            _status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => { if (_status.Text.Length > 0) _say?.Invoke(_status.Text); });
        }
        _dialogRoot = root;
        _say = say;
        return OpenSetting(index);
    }

    private static TextBox Field(string header, string value) => new() { Header = header, Text = value };
    private static PasswordBox Secret(string header, string value) => new() { Header = header, Password = value };

    /// <summary>Open while the dialog is: a phone page and an entry other Viora apps send to.</summary>
    private async Task OpenLanReceive()
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 16, Text = "正在打开…" };
        var dialog = new ContentDialog { Title = "接收配置", Content = text, CloseButtonText = "关闭", XamlRoot = DialogRoot };
        LanReceiver? receiver = null;
        void Render()
        {
            if (receiver is not { } r) return;
            if (!r.IsRunning()) { text.Text = r.ClosedByTimeout() ? "5 分钟没有操作，已自动关闭" : "已关闭"; return; }
            var url = r.Url();
            text.Text = $"配对码  {r.Code()}\n\n"
                + (url is null ? "没找到这台电脑的局域网地址，确认已连上网络。\n\n" : $"手机和电脑连同一个网络，用手机浏览器打开：\n{url}\n\n")
                + "也可以在电视或另一台电脑的 Viora 里选「发送配置」，找到这台后输入配对码。（Windows 防火墙可能会询问，选允许专用网络）";
        }
        var showing = dialog.ShowAsync();
        try
        {
            receiver = await _trial.LanReceive(
                () => DispatcherQueue.TryEnqueue(Render),
                summary => DispatcherQueue.TryEnqueue(() => _heading.Text = summary));
            Render();
        }
        catch (Exception e)
        {
            text.Text = EngineTrialSession.LanMessage(e);
        }
        await showing;
        receiver?.Stop();
    }

    /// <summary>Finds devices with 接收配置 open (or takes an address), then sends with their code.</summary>
    private async Task OpenLanSend()
    {
        _heading.Text = "正在找局域网里开着「接收配置」的设备…";
        LanTarget[] found;
        try { found = await _trial.LanDiscover(); }
        catch (Exception) { found = []; }
        var targets = new ComboBox
        {
            Header = found.Length == 0 ? "没找到设备（对方要先打开「接收配置」），请填地址" : "发送到",
            ItemsSource = found.Select(t => $"{t.Name} · {t.Host}").Append("手动输入地址").ToList(), SelectedIndex = 0,
        };
        var address = Field("对方的地址（手动输入时），例如 192.168.1.20", "");
        var code = Field("对方屏幕上的 4 位配对码", "");
        _heading.Text = "";
        if (!await Ask("发送配置", targets, address, code)) return;
        var where = targets.SelectedIndex >= 0 && targets.SelectedIndex < found.Length
            ? $"{found[targets.SelectedIndex].Host}:{found[targets.SelectedIndex].Port}" : address.Text;
        _heading.Text = "正在发送…";
        try { _heading.Text = "已发送：" + await _trial.LanSend(where, code.Text); }
        catch (Exception e) { _heading.Text = EngineTrialSession.LanMessage(e); }
    }

    private static StackPanel Stack(IEnumerable<UIElement> fields)
    {
        var panel = new StackPanel { Spacing = 12 };
        foreach (var f in fields) panel.Children.Add(f);
        return panel;
    }

    private async Task<bool> Ask(string title, params UIElement[] fields)
    {
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        foreach (var f in fields) panel.Children.Add(f);
        var dialog = new ContentDialog
        {
            Title = title, Content = panel, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = DialogRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task OpenSetting(int index)
    {
        var settings = _trial.Settings;
        try
        {
            switch (index)
            {
                case 0:
                {
                    var url = Field("完整地址，例如 https://proxy.example.com/proxy/（留空不用）", settings.ProxyBase);
                    if (await Ask("反向代理", url)) settings.ProxyBase = url.Text;
                    break;
                }
                case 1:
                {
                    var ua = Field("留空用 Viora 自己的", settings.UserAgent);
                    if (await Ask("播放 User-Agent", ua)) settings.UserAgent = ua.Text;
                    break;
                }
                case 2:
                {
                    var current = settings.Tmdb;
                    var key = Secret("TMDB API Key（v3 或 v4 读访问令牌；留空用内置的）", current.ApiKey);
                    var proxy = new CheckBox { Content = "通过反向代理访问 TMDB", IsChecked = current.UseProxy };
                    if (await Ask("TMDB", key, proxy)) settings.Tmdb = new TmdbSettings(key.Password, proxy.IsChecked == true);
                    break;
                }
                case 3:
                {
                    var current = settings.Subtitles;
                    var user = Field("OpenSubtitles 用户名", current.OsUsername);
                    var pass = Secret("OpenSubtitles 密码", current.OsPassword);
                    var assrt = Secret("射手网 token", current.AssrtToken);
                    if (await Ask("在线字幕", user, pass, assrt)) settings.Subtitles = new SubtitleSettings(user.Text, pass.Password, assrt.Password);
                    break;
                }
                case 4:
                {
                    var keys = settings.RatingKeys();
                    var boxes = EngineSettings.RatingIds.Select(r => (r.Id, Box: Secret($"{r.Id.ToUpperInvariant()} Key（留空用内置的）", keys[r.Id]))).ToList();
                    var sync = new CheckBox { Content = "同步时带上这些 Key", IsChecked = settings.RatingsSyncKeys() };
                    var fields = boxes.Select(b => (UIElement)b.Box).Append(sync).ToArray();
                    if (await Ask("外部评分", fields))
                        settings.SaveRatings(boxes.ToDictionary(b => b.Id, b => b.Box.Password), sync.IsChecked == true);
                    break;
                }
                case 5:
                {
                    var kids = settings.Parental();
                    if (kids.Enabled)
                    {
                        var pin = Secret("输入 4 位 PIN 退出儿童模式", "");
                        if (await Ask("退出儿童模式", pin))
                            _heading.Text = settings.DisableParental(pin.Password) ? "已退出儿童模式" : "PIN 不对，儿童模式仍然开启";
                    }
                    else
                    {
                        int[] ages = [7, 12, 16];
                        var age = new ComboBox { Header = "允许的年龄分级", ItemsSource = ages.Select(a => $"{a} 岁以下").ToList(),
                            SelectedIndex = Math.Max(0, Array.IndexOf(ages, kids.MaxAge)) };
                        var unrated = new CheckBox { Content = "没有分级的片子也隐藏", IsChecked = kids.BlockUnrated };
                        var pin = Secret("设一个 4 位 PIN（退出时要输入）", "");
                        if (await Ask("开启儿童模式", age, unrated, pin))
                            settings.EnableParental(ages[Math.Max(0, age.SelectedIndex)], pin.Password, unrated.IsChecked == true);
                    }
                    break;
                }
                case 6:
                {
                    var current = settings.Danmaku;
                    var enabled = new CheckBox { Content = "播放时显示弹幕", IsChecked = current.Enabled };
                    var servers = new TextBox
                    {
                        Header = "自己的 danmu_api 地址（一行一个，最多 3 个；地址里的 token 存在凭据管理器）",
                        Text = string.Join("\n", current.Servers), AcceptsReturn = true, MinHeight = 96,
                    };
                    var builtin = new CheckBox
                    {
                        Content = VioraEngineMethods.DanmakuBuiltinAvailable() ? "也用内置的弹弹play" : "也用内置的弹弹play（这个版本没有内置 Key）",
                        IsChecked = current.UseBuiltin,
                    };
                    if (await Ask("弹幕", enabled, servers, builtin))
                    {
                        var list = servers.Text.Split('\n', '\r').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                        settings.Danmaku = new DanmakuSettings(enabled.IsChecked == true, list, builtin.IsChecked == true);
                        if (settings.Danmaku.Servers.FirstOrDefault() is { } first)
                        {
                            _heading.Text = "正在测试第一个弹幕服务器…";
                            await VioraEngineMethods.DanmakuTest(first);
                            _heading.Text = "弹幕服务器能用";
                        }
                    }
                    break;
                }
                case 8:
                    await OpenUpdate();
                    break;
                case 11:
                    await OpenLanReceive();
                    break;
                case 12:
                    await OpenLanSend();
                    break;
                case 10:
                {
                    var current = settings.Segments();
                    var order = new System.Collections.ObjectModel.ObservableCollection<string>(current.Sources.Select(p => p.Label));
                    var list = new ListView
                    {
                        Header = "查询顺序（拖动排序，从上到下，查到就停）", ItemsSource = order,
                        CanReorderItems = true, AllowDrop = true, CanDragItems = true, SelectionMode = ListViewSelectionMode.Single,
                    };
                    var boxes = current.Sources.ToDictionary(p => p.Id, p => new CheckBox { Content = "使用 " + p.Label, IsChecked = p.Enabled });
                    var keys = current.Sources.ToDictionary(p => p.Id, p => Secret($"{p.Label} 个人 Key（可不填）", p.ApiKey));
                    var markers = new CheckBox { Content = "先用媒体服务器自带的标记（优先级最高）", IsChecked = current.ServerMarkers };
                    var chapters = new CheckBox { Content = "都没有时按章节名识别（OP / ED / 片头 / 片尾）", IsChecked = current.ChapterNames };
                    var proxy = new CheckBox
                    {
                        Content = settings.ProxyBase.Length == 0 ? "经反向代理访问（先在「反向代理」里填地址）" : "经反向代理访问", IsChecked = current.UseProxy,
                    };
                    var fields = new List<UIElement> { markers, list };
                    fields.AddRange(boxes.Values);
                    fields.AddRange(keys.Values);
                    fields.Add(chapters);
                    fields.Add(proxy);
                    if (!await Ask("片头片尾数据源", new ScrollViewer { Content = Stack(fields), MaxHeight = 560 })) break;
                    var byLabel = current.Sources.ToDictionary(p => p.Label);
                    settings.SaveSegments(new SegmentSettings(
                        order.Select(label => byLabel[label]).Select(p => p with { Enabled = boxes[p.Id].IsChecked == true, ApiKey = keys[p.Id].Password }).ToArray(),
                        markers.IsChecked == true, chapters.IsChecked == true, proxy.IsChecked == true));
                    _heading.Text = "片头片尾设置已保存";
                    break;
                }
                case 9:
                {
                    var path = Field("稳定版的设置文件", EngineTrialSession.StablePrefsPath);
                    var note = new TextBlock
                    {
                        Text = "导入服务器、设置、播放时间，已有的不覆盖，稳定版的文件只读不改。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8,
                    };
                    if (!await Ask("从稳定版导入", note, path)) break;
                    if (!File.Exists(path.Text.Trim())) { _heading.Text = "没找到这个文件：电脑上可能没装过稳定版"; break; }
                    _heading.Text = _trial.ImportStable(path.Text.Trim());
                    if (_trial.LastServer() is { } saved)
                    {
                        _kind.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, k => k.Kind == saved.Kind));
                        _address.Text = saved.Address;
                        _username.Text = saved.Username;
                    }
                    break;
                }
                default:
                    await EditWebDav();
                    break;
            }
        }
        catch (Exception e)
        {
            _heading.Text = EngineTrialSession.Describe(e);
        }
        if (_mode == EngineMode.Settings) ShowSettings();
    }

    /// <summary>检查更新: a latest.json address (none yet for this app), then download, check SHA-256 and run the installer.</summary>
    private async Task OpenUpdate()
    {
        var note = new TextBlock
        {
            Text = $"当前版本 {_trial.AppVersion}。新版 Windows 应用还没有正式的发布渠道：GitHub 上的安装包是稳定版（Flutter）应用，" +
                   "版本号对不上，不能拿来更新这个应用。有 latest.json 地址时填在这里。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8,
        };
        var manifest = Field("更新地址（latest.json）", _trial.UpdateManifest);
        var beta = new CheckBox { Content = "也接收测试版", IsChecked = _trial.UpdateBeta };
        if (!await Ask("检查更新", note, manifest, beta)) return;
        _trial.UpdateManifest = manifest.Text;
        _trial.UpdateBeta = beta.IsChecked == true;
        if (_trial.UpdateManifest.Length == 0) { _heading.Text = "没有更新地址，没检查"; return; }
        _heading.Text = "正在检查更新…";
        var info = await _trial.CheckUpdate();
        if (info is null) { _heading.Text = "已经是最新版"; return; }
        var notes = new TextBlock { Text = string.IsNullOrWhiteSpace(info.Notes) ? "（没有更新说明）" : info.Notes, TextWrapping = TextWrapping.Wrap };
        if (!await Ask($"新版本 {info.Label}（下载并安装）", new ScrollViewer { Content = notes, MaxHeight = 360 })) { _heading.Text = ""; return; }
        var queue = DispatcherQueue;
        var path = await _trial.DownloadUpdate(info, Path.Combine(Path.GetTempPath(), "Viora", "update"), (received, total) =>
            queue.TryEnqueue(() => _heading.Text = total is long t && t > 0
                ? $"正在下载新版本… {received * 100 / t}%" : $"正在下载新版本… {received / 1_048_576} MB"));
        _heading.Text = "下载完成，校验通过，正在打开安装程序…";
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        Close();
    }

    private async Task EditWebDav()
    {
        var current = _trial.WebDav();
        var url = Field("WebDAV 地址，例如 https://dav.jianguoyun.com/dav/", current.Url);
        var path = Field("文件路径", current.Path);
        var user = Field("WebDAV 用户名", current.Username);
        var pass = Secret("WebDAV 密码（应用密码）", current.Password);
        var phrase = Secret("加密口令（和其他设备一致；不加密就留空）", current.Passphrase);
        if (!await Ask("WebDAV 同步（服务器和设置）", url, path, user, pass, phrase)) return;
        await Run("正在同步…", async () =>
        {
            var outcome = await _trial.Sync(new WebDavConfig(url.Text, path.Text, user.Text, pass.Password, phrase.Password));
            _status.Text = EngineTrialSession.Describe(outcome);
        });
    }

    private static string VersionCaption(MediaSource source)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(source.Name)) parts.Add(source.Name!);
        parts.Add(source.Container.ToUpperInvariant());
        if (source.Size is { } size) parts.Add($"{size / 1_000_000_000.0:0.0} GB");
        return string.Join(" · ", parts);
    }

    /// <param name="triedTranscode">Carried over when the same title restarts (transcode, subtitle).</param>
    private void StartPlayer(TrialPlayback playback, bool? triedTranscode = null) => _ = StartPlayerAsync(playback, triedTranscode);

    private async Task StartPlayerAsync(TrialPlayback playback, bool? triedTranscode)
    {
        ClosePlayer(sendStop: false);
        // A URL source can't send request headers (fnOS needs Authorization): the engine
        // relays such a stream on 127.0.0.1 and adds them.
        string url;
        try
        {
            url = await _trial.PlayerUrl(playback);
        }
        catch (Exception e)
        {
            _heading.Text = $"{playback.Title} · {EngineTrialSession.Describe(e)}";
            return;
        }
        var player = new MediaPlayer { AutoPlay = true };
        _player = player;
        _playing = playback;
        _triedTranscode = triedTranscode ?? (playback.Offline || playback.Url.Contains("master.m3u8") || playback.Url.Contains("start.m3u8"));
        var queue = DispatcherQueue;
        player.MediaOpened += (_, _) => queue.TryEnqueue(() =>
        {
            if (_player != player) return;
            if (playback.StartMs > 0) player.PlaybackSession.Position = TimeSpan.FromMilliseconds(playback.StartMs);
            _playerStatus.Text = playback.Title;
            _ = WatchSegments(playback, player);
        });
        player.MediaFailed += (sender, args) => queue.TryEnqueue(() =>
        {
            if (_player != player) return;
            // Windows can't decode it (or the container): let the server transcode, once.
            if (!_triedTranscode)
            {
                _triedTranscode = true;
                var at = (long)player.PlaybackSession.Position.TotalMilliseconds;
                _playerStatus.Text = $"{playback.Title} · Windows 解不了原文件（{args.Error}），正在让服务器转码…";
                _ = Transcode(playback, at > 0 ? at : playback.StartMs);
                return;
            }
            _playerStatus.Text = $"{playback.Title} · 播放失败：{args.Error} 0x{args.ExtendedErrorCode?.HResult ?? 0:X8}";
        });
        player.MediaEnded += (_, _) => queue.TryEnqueue(() => { if (_player == player) LeavePlayer(); });
        _video.SetMediaPlayer(player);
        _playerLayer.Visibility = Visibility.Visible;
        _playerStatus.Text = $"{playback.Title} · 正在打开…";
        var media = WinMediaSource.CreateFromUri(new Uri(url));
        // Windows shows SRT / WebVTT / TTML itself. One track is turned on: a downloaded online
        // subtitle, else the server's default one; the others are in the player's CC menu.
        var tracks = new List<string>();
        if (playback.SubtitlePath is { } downloaded) tracks.Add(downloaded);
        var shown = playback.SubtitlePath is null ? -1 : 0;
        foreach (var sub in playback.Subtitles ?? [])
        {
            try
            {
                if (shown < 0 && sub.IsDefault) shown = tracks.Count;
                tracks.Add(await _trial.PlayerSubtitleUrl(sub));
            }
            catch (Exception e)
            {
                System.Diagnostics.Debug.WriteLine($"subtitle relay: {e.GetType().Name}");
            }
        }
        if (_player != player) return;
        if (tracks.Count > 0)
        {
            foreach (var t in tracks) media.ExternalTimedTextSources.Add(Windows.Media.Core.TimedTextSource.CreateFromUri(new Uri(t)));
            var withSubtitles = new MediaPlaybackItem(media);
            var on = (uint)Math.Max(0, shown);
            var choose = shown >= 0;
            withSubtitles.TimedMetadataTracksChanged += (item, change) =>
            {
                if (choose && on < item.TimedMetadataTracks.Count)
                    item.TimedMetadataTracks.SetPresentationMode(on, TimedMetadataTrackPresentationMode.PlatformPresented);
            };
            player.Source = withSubtitles;
        }
        else player.Source = media;
        _video.Focus(FocusState.Programmatic);
        _danmaku.Clock = () => _player == player ? (long)player.PlaybackSession.Position.TotalMilliseconds : null;
        _ = LoadDanmaku(playback, player);

        _ = Report(ReportKind.Start, playback, playback.StartMs, false);
        _reporter = queue.CreateTimer();
        _reporter.Interval = TimeSpan.FromMilliseconds(ReportEveryMs);
        _reporter.Tick += (_, _) =>
        {
            if (_player != player) return;
            var session = player.PlaybackSession;
            _ = Report(ReportKind.Progress, playback, (long)session.Position.TotalMilliseconds,
                session.PlaybackState != MediaPlaybackState.Playing);
        };
        _reporter.Start();
    }

    private async Task Transcode(TrialPlayback playback, long atMs)
    {
        try
        {
            var next = await _trial.Transcoded(playback, atMs);
            if (_playing != playback) return;
            StartPlayer(next, _triedTranscode);
        }
        catch (Exception e)
        {
            _playerStatus.Text = $"{playback.Title} · {EngineTrialSession.Describe(e)}";
        }
    }

    /// <summary>The viewer is done: back to the list, or, opened from the shell just to play, the window closes.</summary>
    private void LeavePlayer()
    {
        ClosePlayer();
        if (_mode == EngineMode.Player) Close();
    }

    private void ClosePlayer(bool sendStop = true)
    {
        if (_player is not { } player) return;
        var playback = _playing;
        var position = (long)player.PlaybackSession.Position.TotalMilliseconds;
        _reporter?.Stop();
        _reporter = null;
        _player = null;
        _playing = null;
        _danmaku.Clock = null;
        _danmaku.Comments = [];
        ShowSkip(null);
        _dismissed.Clear();
        _video.SetMediaPlayer(null);
        player.Dispose();
        _trial.ReleaseRelay();
        _playerLayer.Visibility = Visibility.Collapsed;
        if (sendStop && playback is not null) _ = Report(ReportKind.Stopped, playback, position, false);
        if (_posterGrid.Visibility == Visibility.Visible) _posterGrid.Focus(FocusState.Programmatic); else _itemList.Focus(FocusState.Programmatic);
    }

    // ---- 片头片尾: looked up once the length is known; a button while inside one. ----

    private readonly Button _skip = new()
    {
        Margin = new Thickness(32, 32, 32, 96), HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed, FontSize = 18,
    };
    private SkipSegment? _currentSegment;
    private readonly HashSet<SkipSegment> _dismissed = [];

    private async Task WatchSegments(TrialPlayback playback, MediaPlayer player)
    {
        var duration = (long)player.PlaybackSession.NaturalDuration.TotalMilliseconds;
        if (duration <= 0) return;
        SkipSegment[] segments;
        try
        {
            segments = await _trial.Segments(playback, duration);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"segments: {e.GetType().Name}");
            return;
        }
        if (segments.Length == 0 || _player != player) return;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += (_, _) =>
        {
            if (_player != player) { timer.Stop(); ShowSkip(null); return; }
            var at = (long)player.PlaybackSession.Position.TotalMilliseconds;
            var inside = segments.FirstOrDefault(s => at >= s.StartMs && at < s.EndMs && !_dismissed.Contains(s));
            if (inside == _currentSegment) return;
            if (_currentSegment is { } left) _dismissed.Add(left);
            ShowSkip(inside);
        };
        timer.Start();
    }

    private void ShowSkip(SkipSegment? segment)
    {
        _currentSegment = segment;
        _skip.Visibility = segment is null ? Visibility.Collapsed : Visibility.Visible;
        if (segment is not null) _skip.Content = EngineTrialSession.SkipLabel(segment.Kind);
    }

    private void SkipCurrent()
    {
        if (_currentSegment is not { } segment || _player is not { } player) return;
        _dismissed.Add(segment);
        var end = Math.Min(segment.EndMs, (long)player.PlaybackSession.NaturalDuration.TotalMilliseconds);
        player.PlaybackSession.Position = TimeSpan.FromMilliseconds(end);
        ShowSkip(null);
        _video.Focus(FocusState.Programmatic);
    }

    /// <summary>Finds this episode's danmaku in the background; playback never waits for it.</summary>
    private async Task LoadDanmaku(TrialPlayback playback, MediaPlayer player)
    {
        if (playback.Offline) return;
        try
        {
            if (await _trial.Danmaku(playback) is not { } found || _player != player) return;
            _danmaku.ShiftMs = found.ShiftMs;
            _danmaku.Comments = found.Track.Comments;
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"danmaku: {e.GetType().Name}");
        }
    }

    // ---- 在线字幕: OpenSubtitles / 射手网 for what is playing, then the same spot with the subtitle on. ----

    private async Task OpenOnlineSubtitles()
    {
        if (_playing is not { } playback || _player is not { } player) return;
        _playerStatus.Text = $"{playback.Title} · 正在找字幕…";
        try
        {
            var found = await _trial.OnlineSubtitles(playback);
            if (_playing != playback) return;
            if (found.Subtitles.Length == 0)
            {
                _playerStatus.Text = $"{playback.Title} · 没找到字幕" + (found.Errors.Length > 0 ? "（" + string.Join("；", found.Errors) + "）" : "");
                return;
            }
            var list = new ListView
            {
                ItemsSource = found.Subtitles.Select(o =>
                    $"{o.Name} · {o.Provider}{(o.Language is { } l ? " · " + l : "")}{(o.Format is { } f ? " · " + f : "")}").ToList(),
                SelectedIndex = 0, MaxHeight = 420,
            };
            var dialog = new ContentDialog
            {
                Title = "在线字幕", Content = list, PrimaryButtonText = "使用", CloseButtonText = "取消", XamlRoot = DialogRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _playing != playback) { _playerStatus.Text = playback.Title; return; }
            var chosen = found.Subtitles[Math.Max(0, list.SelectedIndex)];
            _playerStatus.Text = $"{playback.Title} · 正在下载字幕…";
            var dir = Path.Combine(DataDir, "subtitles");
            Directory.CreateDirectory(dir);
            var path = await _trial.DownloadSubtitle(chosen, dir);
            if (_playing != playback || _player != player) return;
            if (Path.GetExtension(path).ToLowerInvariant() is ".ass" or ".ssa")
            {
                _playerStatus.Text = $"{playback.Title} · 这条是 ASS 特效字幕，Windows 系统播放器显示不了，换一条 SRT 的试试";
                return;
            }
            var at = (long)player.PlaybackSession.Position.TotalMilliseconds;
            StartPlayer(playback with { StartMs = at, SubtitlePath = new Uri(path).AbsoluteUri }, _triedTranscode);
        }
        catch (Exception e)
        {
            _playerStatus.Text = $"{playback.Title} · {EngineTrialSession.Describe(e)}";
        }
    }

    // ---- 线路测速: every line of the current server, then pin one or go automatic. ----

    private Task OpenLines() => Run("正在测每条线路…", async () =>
    {
        if (await _trial.ProbeServerLines() is not { } probed)
        {
            _status.Text = "先登录一个服务器";
            return;
        }
        var (record, lines) = probed;
        _status.Text = "";
        var labels = new List<string> { "自动（用最快的）" + (record.ActiveLineId is null ? " · 当前" : "") };
        labels.AddRange(lines.Select(l =>
            $"{(string.IsNullOrEmpty(l.Name) ? l.Url : l.Name)} · {(l.LatencyMs is { } ms ? $"{ms} ms" : "连不上")}" +
            (l.Proxied ? " · 走反代" : "") + (l.Id == record.ActiveLineId ? " · 当前" : "")));
        var list = new ListView { ItemsSource = labels, SelectedIndex = 0 };
        var dialog = new ContentDialog
        {
            Title = $"线路（{(string.IsNullOrEmpty(record.Name) ? record.Username : record.Name)}）", Content = list,
            PrimaryButtonText = "使用", CloseButtonText = "取消", XamlRoot = DialogRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var pick = list.SelectedIndex;
        _trial.ChooseLine(pick <= 0 ? null : lines[pick - 1].Id);
        if (_trial.LastServer() is { } saved) _address.Text = saved.Address;
        _status.Text = "已保存，下次登录用这条线路";
    });

    // ---- 下载（EngineMode.Downloads）: the engine downloads in the background, the list follows it. ----

    /// <summary>The engine session on this PC's store and credential vault.</summary>
    internal static EngineTrialSession NewSession()
    {
        Directory.CreateDirectory(DataDir);
        return new EngineTrialSession(
            Path.Combine(DataDir, "engine.sqlite"),
            typeof(EngineTrialWindow).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            Environment.MachineName,
            new CredentialVault());
    }

    /// <summary>Plays a title the shell's pages chose (a movie, an episode), in this window.</summary>
    internal Task PlayFromShell(MediaItem item) => Choose(item);

    internal static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Viora", "engine-trial");
    internal static string DownloadDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Viora");

    /// <summary>The downloads list while it is shown; null on any other list.</summary>
    private DownloadEntry[]? _downloadEntries;

    private sealed class Listener(EngineTrialWindow window) : DownloadListener
    {
        public void Changed() => window.DispatcherQueue.TryEnqueue(() =>
        {
            if (window._downloadEntries is not null) window.RenderDownloads();
        });
    }

    private void ShowDownloads()
    {
        _homeEntries = null;
        _modeItems = null;
        _library = null;
        _series = null;
        _shown = [];
        _back.Visibility = Visibility.Collapsed;
        Directory.CreateDirectory(DownloadDir);
        _trial.Downloads(DownloadDir).SetListener(new Listener(this));
        RenderDownloads();
    }

    private void RenderDownloads()
    {
        var entries = _trial.Downloads(DownloadDir).Entries();
        _downloadEntries = entries;
        TextList();
        _itemList.ItemsSource = entries.Select(EngineTrialSession.DownloadCaption).ToList();
        _heading.Text = entries.Length == 0
            ? "下载 · 还没有。在片子上点右键就能下载"
            : $"下载 · {entries.Length} 项（点一下播放或暂停/继续，右键删除）";
    }

    private async Task ChooseDownload(DownloadEntry entry)
    {
        try
        {
            switch (entry.State)
            {
                case DownloadState.Done:
                    StartPlayer(EngineTrialSession.Offline(entry));
                    break;
                case DownloadState.Downloading or DownloadState.Queued:
                    _trial.Downloads(DownloadDir).Pause(entry.Id);
                    break;
                default:
                    await _trial.ResumeDownload(entry, DownloadDir);
                    break;
            }
        }
        catch (Exception e)
        {
            _heading.Text = EngineTrialSession.Describe(e);
        }
    }

    private async Task RemoveDownload(DownloadEntry entry)
    {
        var dialog = new ContentDialog
        {
            Title = "删除下载", Content = $"删除《{EngineTrialSession.Caption(entry.Item)}》和已下载的文件？",
            PrimaryButtonText = "删除", CloseButtonText = "取消", XamlRoot = DialogRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _trial.Downloads(DownloadDir).Remove(entry.Id);
        RenderDownloads();
    }

    /// <summary>Right click: download (movies and episodes), favorite, watched.</summary>
    private async Task ItemActions(MediaItem item)
    {
        var playable = item.Kind is ItemKind.Movie or ItemKind.Episode;
        if (!playable && item.Kind != ItemKind.Series) return;
        var favorite = item.UserData?.Favorite == true;
        var played = item.UserData?.Played == true;
        var actions = new List<(string Label, Func<Task> Run)> { ("详情", () => ShowDetail(item)) };
        if (playable) actions.Add(("下载", () => OfferDownload(item)));
        var data = item.UserData ?? new UserData(0, false, false);
        actions.Add((favorite ? "取消收藏" : "加入收藏", () => ChangeItem(item, item with { UserData = data with { Favorite = !favorite } },
            favorite ? "已取消收藏" : "已加入收藏", () => _trial.SetFavorite(item, !favorite))));
        actions.Add((played ? "标记为未看" : "标记为已看", () => ChangeItem(item, item with { UserData = data with { Played = !played, PositionMs = 0 } },
            played ? "已标记为未看" : "已标记为已看", () => _trial.SetPlayed(item, !played))));
        var list = new ListView { ItemsSource = actions.Select(a => a.Label).ToList(), SelectedIndex = 0 };
        var dialog = new ContentDialog
        {
            Title = EngineTrialSession.Caption(item), Content = list, PrimaryButtonText = "确定", CloseButtonText = "取消", XamlRoot = DialogRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await actions[Math.Max(0, list.SelectedIndex)].Run();
    }

    private Task ShowDetail(MediaItem item) => Run($"{item.Name} · 正在读取详情…", async () =>
    {
        var (title, lines) = await _trial.Detail(item);
        _heading.Text = _series?.Name ?? _library?.Name ?? _modeTitle;
        var body = new TextBlock { Text = lines.Count == 0 ? "没有更多信息" : string.Join("\n\n", lines), TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            Title = title, Content = new ScrollViewer { Content = body, MaxHeight = 480 },
            PrimaryButtonText = item.Kind == ItemKind.Series ? "看分集" : "播放", CloseButtonText = "关闭", XamlRoot = DialogRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            DispatcherQueue.TryEnqueue(() => _ = Choose(item)); // Run is still busy until this step returns
    }, _heading);

    /// <summary>One change on the server; the lists then show <paramref name="updated"/> (an unfavorited title leaves 收藏).</summary>
    private Task ChangeItem(MediaItem item, MediaItem updated, string done, Func<Task> change) => Run($"{item.Name} · 正在更新…", async () =>
    {
        await change();
        var gone = _mode == EngineMode.Favorites && updated.UserData?.Favorite == false;
        MediaItem[] Swap(MediaItem[] list) => list.Where(x => x.Id != item.Id || !gone).Select(x => x.Id == item.Id ? updated : x).ToArray();
        _libraryItems = Swap(_libraryItems);
        if (_modeItems is { } mode) _modeItems = Swap(mode);
        Show(Swap(_shown), $"{EngineTrialSession.Caption(item)}：{done}");
    }, _heading);

    /// <summary>Right click on a movie or episode: pick a version and download it.</summary>
    private Task OfferDownload(MediaItem item) => item.Kind is not (ItemKind.Movie or ItemKind.Episode)
        ? Task.CompletedTask
        : Run($"{item.Name} · 正在读取版本…", async () =>
        {
            var info = await _trial.Versions(item);
            var list = new ListView { ItemsSource = info.Sources.Select(VersionCaption).ToList(), SelectedIndex = 0 };
            var dialog = new ContentDialog
            {
                Title = $"下载《{EngineTrialSession.Caption(item)}》", Content = list,
                PrimaryButtonText = "下载", CloseButtonText = "取消", XamlRoot = DialogRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) { _heading.Text = item.Name; return; }
            Directory.CreateDirectory(DownloadDir);
            await _trial.Download(item, info, info.Sources[Math.Max(0, list.SelectedIndex)], DownloadDir);
            _heading.Text = $"{item.Name} · 已开始下载，在「下载」页看进度";
        }, _heading);

    private async Task Report(ReportKind kind, TrialPlayback playback, long positionMs, bool paused)
    {
        try
        {
            await _trial.Report(kind, playback, positionMs, paused);
        }
        catch (Exception e)
        {
            // Progress is best effort here; the engine already logged the request.
            System.Diagnostics.Debug.WriteLine($"engine trial report {kind} failed: {e.GetType().Name}");
        }
    }
}
