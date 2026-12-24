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
internal enum EngineMode { Home, Library, History, Favorites, Search, Settings }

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
    private readonly Button _back = new() { Content = "返回" };
    private readonly Button _sync = new() { Content = "WebDAV 同步" };
    private readonly ListView _settingsList = new() { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true, Visibility = Visibility.Collapsed };
    private readonly TextBox _searchBox = new() { Header = "搜索", PlaceholderText = "片名、拼音或首字母，回车搜索", Visibility = Visibility.Collapsed };
    private readonly EngineMode _mode;
    /// <summary>The history / favorites / search list, to come back to from a series.</summary>
    private MediaItem[]? _modeItems;
    private string _modeTitle = "";
    private readonly Grid _playerLayer = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Black), Visibility = Visibility.Collapsed };
    private readonly MediaPlayerElement _video = new() { AreTransportControlsEnabled = true, Stretch = Stretch.Uniform };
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

    public EngineTrialWindow(EngineMode mode = EngineMode.Library)
    {
        _mode = mode;
        Title = mode switch
        {
            EngineMode.History => "Viora · 观看记录",
            EngineMode.Favorites => "Viora · 收藏",
            EngineMode.Search => "Viora · 搜索",
            EngineMode.Settings => "Viora · 设置",
            EngineMode.Home => "Viora · 首页",
            _ => "Viora · 媒体服务器",
        };
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Viora", "engine-trial");
        Directory.CreateDirectory(dir);
        _trial = new EngineTrialSession(
            Path.Combine(dir, "engine.sqlite"),
            typeof(EngineTrialWindow).Assembly.GetName().Version?.ToString() ?? "0",
            Environment.MachineName,
            new CredentialVault());
        foreach (var (_, label) in Kinds) _kind.Items.Add(label);
        _kind.SelectedIndex = 0;
        Content = Layout();
        Closed += (_, _) =>
        {
            ClosePlayer();
            _trial.Dispose();
        };

        if (mode == EngineMode.Settings) ShowSettings();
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
            if (query.Length > 0) _ = LoadMode($"搜索「{query}」", () => _trial.Search(query));
        };

        var form = new StackPanel { Spacing = 12, Width = 360 };
        foreach (var element in new UIElement[]
                 {
                     new TextBlock { Text = "Rust 引擎负责联网和数据，这个窗口只画界面。密码存在 Windows 凭据管理器，不进引擎数据库；下次打开自动登录。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 },
                     _searchBox,
                     _kind, _address, _username, _password,
                     new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _signIn, _forget, _sync } },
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
        closePlayer.Click += (_, _) => ClosePlayer();
        _playerStatus.VerticalAlignment = VerticalAlignment.Top;
        _playerLayer.Children.Add(_video);
        _playerLayer.Children.Add(_playerStatus);
        _playerLayer.Children.Add(closePlayer);
        _playerLayer.KeyDown += (sender, e) => { if (e.Key == Windows.System.VirtualKey.Escape) ClosePlayer(); };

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
        _heading.Text = "选一个媒体库";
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
        _homeEntries = entries;
        _modeItems = null;
        _library = null;
        _series = null;
        _shown = [];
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
        if (items.Length > 0) _itemList.Focus(FocusState.Programmatic);
    }, _heading);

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
        _shown = items;
        _itemList.ItemsSource = items.Select(Describe).ToList();
        _heading.Text = title;
        _back.Visibility = _series is null ? Visibility.Collapsed : Visibility.Visible;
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

    private Task Choose(MediaItem item) => item.Kind switch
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
                XamlRoot = Content.XamlRoot,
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
        ["反向代理", "播放 User-Agent", "TMDB", "在线字幕（OpenSubtitles / 射手网）", "外部评分（OMDb / Trakt / MDBList）", "儿童模式", "WebDAV 同步"];

    private void ShowSettings()
    {
        _itemList.Visibility = Visibility.Collapsed;
        _settingsList.Visibility = Visibility.Visible;
        var kids = _trial.Settings.Parental();
        _settingsList.ItemsSource = SettingNames
            .Select(n => n == "儿童模式" && kids.Enabled ? $"儿童模式（已开启，{kids.MaxAge} 岁以下）" : n).ToList();
        _heading.Text = "设置（和稳定版相同，WebDAV 同步会带上；密码和 Key 存在 Windows 凭据管理器）";
    }

    private static TextBox Field(string header, string value) => new() { Header = header, Text = value };
    private static PasswordBox Secret(string header, string value) => new() { Header = header, Password = value };

    private async Task<bool> Ask(string title, params UIElement[] fields)
    {
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        foreach (var f in fields) panel.Children.Add(f);
        var dialog = new ContentDialog
        {
            Title = title, Content = panel, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = Content.XamlRoot,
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

    private void StartPlayer(TrialPlayback playback)
    {
        // A URL source can't carry request headers. Emby, Jellyfin and Plex put the
        // token in the URL; fnOS needs an Authorization header (not in this trial yet).
        if (_trial.LastServer()?.Kind == ServerKind.Fnos)
        {
            _heading.Text = $"{playback.Title}\n飞牛的播放地址要带请求头，Windows 的系统播放器暂时带不了；电视版可以播放。";
            return;
        }
        ClosePlayer(sendStop: false);
        var player = new MediaPlayer { AutoPlay = true };
        _player = player;
        _playing = playback;
        _triedTranscode = playback.Url.Contains("master.m3u8") || playback.Url.Contains("start.m3u8");
        var queue = DispatcherQueue;
        player.MediaOpened += (_, _) => queue.TryEnqueue(() =>
        {
            if (_player != player) return;
            if (playback.StartMs > 0) player.PlaybackSession.Position = TimeSpan.FromMilliseconds(playback.StartMs);
            _playerStatus.Text = playback.Title;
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
        player.MediaEnded += (_, _) => queue.TryEnqueue(() => { if (_player == player) ClosePlayer(); });
        _video.SetMediaPlayer(player);
        _playerLayer.Visibility = Visibility.Visible;
        _playerStatus.Text = $"{playback.Title} · 正在打开…";
        player.Source = WinMediaSource.CreateFromUri(new Uri(playback.Url));
        _video.Focus(FocusState.Programmatic);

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
            var tried = _triedTranscode;
            StartPlayer(next);
            _triedTranscode = tried;
        }
        catch (Exception e)
        {
            _playerStatus.Text = $"{playback.Title} · {EngineTrialSession.Describe(e)}";
        }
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
        _video.SetMediaPlayer(null);
        player.Dispose();
        _playerLayer.Visibility = Visibility.Collapsed;
        if (sendStop && playback is not null) _ = Report(ReportKind.Stopped, playback, position, false);
        _itemList.Focus(FocusState.Programmatic);
    }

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
