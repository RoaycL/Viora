using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;

namespace Viora.WinUI;

/// <summary>Native preview shell for local playback and settings.</summary>
internal sealed partial class ShellWindow : Window
{
    private readonly Grid _root = new();
    private readonly Border _rail = new();
    private readonly StackPanel _pages = new() { Spacing = 14 };
    private readonly StackPanel _view = new() { Spacing = 18 };
    private readonly StackPanel _top = new() { Orientation = Orientation.Horizontal, Spacing = 16 };
    private readonly TextBlock _clock = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _search = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private readonly List<(ShellPage Page, Button Button, TextBlock Label)> _nav = [];
    private ShellPage _selected = ShellPage.Home;
    private PlayerWindow? _playerWindow;
    private Control? _pageFocus;
    private Control? _lastContent;
    private readonly List<(int Value, Button Button)> _steps = [];
    private readonly List<(int Value, Button Button)> _subtitles = [];
    private readonly SubtitlePreference _subtitlePreference;
    private SubtitleChoice _subtitleChoice;
    private readonly SeekPreference _seekPreference;
    private long _seekStepMs = 10_000;
#if DEBUG
    private System.Threading.CancellationTokenSource? _catalogStop;
    private bool _catalogOpen => _catalogStop is not null || _syntheticCatalog is not null;
    private Button? _catalogCard;
#else
    private const bool _catalogOpen = false;
#endif
    private bool _writingPreference;
    private bool _choosingLibraryFile;
    private Button? _localLibraryAdd;
    private readonly LocalVideoLibrary _library = new();
    private readonly LocalHistory _history = new();
    private Action? _refreshHistory;
    private string? _libraryFeedback;
    private TextBlock? _preferenceNotice;
    private bool _hover, _keyboard = true, _exiting;

    private static readonly SolidColorBrush White = new(Colors.White);
    private static readonly SolidColorBrush Secondary = new(Color.FromArgb(0xC7, 255, 255, 255));
    private static readonly SolidColorBrush Accent = new(Color.FromArgb(255, 0xA9, 0xB6, 0xFF));
    private static readonly SolidColorBrush Active = new(Color.FromArgb(0x26, 255, 255, 255));
    private static readonly SolidColorBrush Neutral = new(Colors.Transparent);
    private static readonly FontFamily BodyFont = new("ms-appx:///Assets/Fonts/MiSans-400.ttf#MiSans");

    public ShellWindow() : this(SeekPreference.ForPreview(), ProviderDraftStore.ForNative()) { }

    internal ShellWindow(SeekPreference seekPreference, ProviderDraftStore providerDrafts)
    {
        _seekPreference = seekPreference;
        _subtitlePreference = new SubtitlePreference(seekPreference.ProfileDirectory);
        _subtitleChoice = _subtitlePreference.Read().Choice;
        _providerDrafts = providerDrafts;
        Title = "Viora · 原生预览";
        _root.Background = new SolidColorBrush(Color.FromArgb(255, 7, 8, 11));
        _root.SizeChanged += (_, _) => Layout();
        _root.Loaded += (_, _) => FocusContent(FocusState.Programmatic);
        _root.PreviewKeyDown += NavigateKeys;
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        _root.PointerMoved += (_, _) => { if (_keyboard) { _keyboard = false; Layout(); } };
        _view.VerticalAlignment = VerticalAlignment.Top;
        _view.GotFocus += (_, args) =>
        {
            if (args.OriginalSource is Control control) _lastContent = control;
        };
        _top.HorizontalAlignment = HorizontalAlignment.Right;
        _top.VerticalAlignment = VerticalAlignment.Top;
        _clock.Foreground = Secondary;
        _clock.FontFamily = BodyFont;
        _clock.FontSize = 19;
        _search.Content = new SymbolIcon(Symbol.Find);
        _search.Foreground = White;
        AutomationProperties.SetName(_search, ShellLayout.Label(ShellPage.Search));
        _search.Click += (_, _) => SelectPage(ShellPage.Search);
        AddAccelerator(_search, VirtualKey.F, VirtualKeyModifiers.Control, () => SelectPage(ShellPage.Search));
        _top.Children.Add(_clock);
        _top.Children.Add(_search);

        _rail.HorizontalAlignment = HorizontalAlignment.Left;
        _rail.Background = new SolidColorBrush(Color.FromArgb(255, 0x14, 0x16, 0x1E));
        _rail.BorderBrush = new SolidColorBrush(Color.FromArgb(0x17, 255, 255, 255));
        _rail.BorderThickness = new Thickness(1);
        _rail.PointerEntered += (_, _) => { _hover = true; Layout(); };
        _rail.PointerExited += (_, _) =>
        {
            _hover = false;
            if (!_exiting && !_keyboard && OnRail()) FocusContent(FocusState.Programmatic);
            Layout();
        };
        _rail.GotFocus += (_, _) => Layout();
        _rail.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(Layout);

        var navGrid = new Grid();
        navGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        navGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _pages.Children.Add(new Image
        {
            Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/Images/app_icon.png")),
            Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 18),
        });
        AddPage(_pages, ShellPage.Home, Symbol.Home);
        AddPage(_pages, ShellPage.Library, Symbol.Library);
        AddPage(_pages, ShellPage.Favorites, Symbol.Favorite);
        AddPage(_pages, ShellPage.History, Symbol.Clock);
        AddPage(_pages, ShellPage.Downloads, Symbol.Download);
        navGrid.Children.Add(new ScrollViewer { Content = _pages, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden });
        var bottom = new StackPanel();
        AddPage(bottom, ShellPage.Settings, Symbol.Setting);
        Grid.SetRow(bottom, 1);
        navGrid.Children.Add(bottom);
        _rail.Child = navGrid;

        _root.Children.Add(_view);
        _root.Children.Add(_rail);
        _root.Children.Add(_top);
        Content = _root;
        ReadSeekStep();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => UpdateTime();
        _timer.Start();
        UpdateTime();
        Closed += (_, _) =>
        {
            _exiting = true;
#if DEBUG
            CancelPreview();
#endif
            _timer.Stop();
            _playerWindow?.Close();
        };
        Show(ShellPage.Home);
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.ShellReady);
#endif
    }

    private void AddPage(Panel parent, ShellPage page, Symbol glyph)
    {
        var label = new TextBlock { Text = ShellLayout.Label(page), FontFamily = BodyFont, FontSize = 20 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.Add(new SymbolIcon(glyph));
        row.Children.Add(label);
        var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, BorderThickness = new Thickness(0) };
        AutomationProperties.SetName(button, label.Text);
        button.Click += (_, _) => SelectPage(page);
        parent.Children.Add(button);
        _nav.Add((page, button, label));
    }

    private void SelectPage(ShellPage page)
    {
        if (page != _selected || _catalogOpen) Show(page);
        var state = _keyboard ? FocusState.Keyboard : FocusState.Programmatic;
        // Empty pages must leave a usable target, not focus an empty container.
        if (_pageFocus is null)
        {
            (page == ShellPage.Search ? _search : SelectedRailButton()).Focus(state);
            return;
        }
#if DEBUG
        if (page == ShellPage.Search) _lastContent = null;
#endif
        if (FocusContent(state)) return;
        // A new page may not be loaded until the next layout. A late callback
        // must not steal focus from a subsequent key press or another page.
        var target = _pageFocus;
        var prior = FocusManager.GetFocusedElement(_root.XamlRoot);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_exiting && target == _pageFocus && ReferenceEquals(prior, FocusManager.GetFocusedElement(_root.XamlRoot)))
                FocusContent(state);
        });
    }

    private bool FocusContent(FocusState state)
    {
        if (_lastContent is { } last && IsDescendant(last, _view) && last.Focus(state)) return true;
        return _pageFocus?.Focus(state) == true;
    }

    private Button SelectedRailButton() => _nav.Find(x => x.Page == _selected).Button ?? _nav[0].Button;

    private void Show(ShellPage page)
    {
#if DEBUG
        CancelPreview();
#endif
        _selected = page;
        foreach (var item in _nav)
        {
            item.Button.Background = item.Page == page ? Active : Neutral;
            item.Button.Foreground = item.Page == page ? White : Secondary;
        }
        _search.Background = page == ShellPage.Search ? Active : Neutral;
        _view.Children.Clear();
        _lastContent = null;
        _localLibraryAdd = null;
        _refreshHistory = null;
        _steps.Clear();
        _subtitles.Clear();
        _preferenceNotice = null;
        _seekImportButton = null;
        _view.Children.Add(new TextBlock { Text = ShellLayout.Label(page), FontFamily = BodyFont, Foreground = White, FontSize = 40 });
        _pageFocus = null;
        if (page == ShellPage.Home)
        {
            _view.Children.Add(new TextBlock { Text = "本地播放", FontFamily = BodyFont, Foreground = Secondary, FontSize = 24 });
            var play = new Button { Content = "打开视频", FontFamily = BodyFont };
            play.Click += (_, _) => OpenPlayer();
            AddAccelerator(play, VirtualKey.O, VirtualKeyModifiers.Control, () => OpenPlayer());
            _view.Children.Add(play);
            _pageFocus = play;
        }
        else if (page == ShellPage.Library)
        {
            ShowLocalLibrary();
        }
#if DEBUG
        else if (page == ShellPage.Search)
        {
            ShowCatalogSearch();
        }
        else if (page == ShellPage.Downloads && DownloadsFixtureDirectory is { } directory)
        {
            ShowDownloadsFixture(directory);
        }
        else if (page == ShellPage.Favorites && ResumeEndpoint() is { } endpoint)
        {
            ShowFavorites(endpoint);
        }
#endif
        else if (page == ShellPage.History)
        {
            ShowHistory();
        }
        else if (page == ShellPage.Settings)
        {
            ShowPlaybackPreferences();
        }
        else
        {
            _view.Children.Add(new TextBlock
            {
                Text = "此页尚未接入原生预览；稳定版功能没有变更。",
                FontFamily = BodyFont, Foreground = Secondary, FontSize = 19, TextWrapping = TextWrapping.Wrap,
            });
        }
        Layout();
    }

    private bool ReadSeekStep()
    {
        try
        {
            var value = _seekPreference.Read();
            long step = SeekPosition.PreferredStepMs(value.Seconds);
            if (step <= 0) return false;
            _seekStepMs = step;
            return value.Readable;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private void ShowPlaybackPreferences()
    {
        const string hint = "仅用于原生预览，下次打开视频时生效。";
        var subtitle = _subtitlePreference.Read();
        _subtitleChoice = subtitle.Choice;
        bool readable = ReadSeekStep() && subtitle.Readable;
        AddChoices("默认字幕", _subtitles,
            [(0, "跟随片源"), (1, "简体中文"), (2, "繁体中文"), (3, "英文"), (4, "不显示")]);
        AddChoices("快进 / 快退步长", _steps, [(5, "5 秒"), (10, "10 秒"), (15, "15 秒"), (30, "30 秒")]);
        _preferenceNotice = new TextBlock { Foreground = Secondary, FontFamily = BodyFont, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(_preferenceNotice, AutomationLiveSetting.Polite);
        _preferenceNotice.Text = _writingPreference ? "正在保存设置…" :
            readable ? hint : "部分预览设置无法读取，已使用默认值。";
        _view.Children.Add(_preferenceNotice);
        AddSeekImport();
        RefreshChoices();

        void AddChoices(string label, List<(int Value, Button Button)> row, (int Value, string Text)[] options)
        {
            _view.Children.Add(new TextBlock { Text = label, FontFamily = BodyFont, Foreground = Secondary, FontSize = 24 });
            var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            foreach (var (value, text) in options)
            {
                var button = new Button { Content = text, FontFamily = BodyFont, AllowFocusWhenDisabled = true };
                row.Add((value, button));
                button.Click += async (_, _) =>
                {
                    if (_writingPreference || _exiting || !row.Contains((value, button))) return;
                    _writingPreference = true;
                    RefreshChoices();
                    _preferenceNotice!.Text = "正在保存设置…";
                    bool saved = false;
                    try
                    {
                        if (row == _subtitles)
                        {
                            var choice = (SubtitleChoice)value;
                            await Task.Run(() => _subtitlePreference.Write(choice));
                            _subtitleChoice = choice;
                        }
                        else
                        {
                            await Task.Run(() => _seekPreference.Write(value));
                            _seekStepMs = value * 1000L;
                        }
                        saved = true;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                        DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
                    {
                        // Keep the previous value on failure.
                    }
                    finally
                    {
                        _writingPreference = false;
                        if (_selected == ShellPage.Settings && !_exiting && _preferenceNotice is not null)
                        {
                            RefreshChoices(); // Refresh the current page without rebuilding or stealing focus.
                            _preferenceNotice.Text = saved ? hint : "保存失败，播放仍使用此前的设置。";
                        }
                    }
                };
                choices.Children.Add(button);
            }
            _view.Children.Add(new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = choices,
            });
        }
    }

    private void RefreshChoices()
    {
        void Refresh(List<(int Value, Button Button)> row, int selected)
        {
            foreach (var (value, button) in row)
            {
                button.IsEnabled = !_writingPreference;
                if (value == selected)
                {
                    button.Background = Active;
                    if (row == _subtitles) _pageFocus = button;
                }
                else button.ClearValue(Control.BackgroundProperty);
                AutomationProperties.SetItemStatus(button, value == selected ? "已选择" : "");
            }
        }
        Refresh(_subtitles, (int)_subtitleChoice);
        Refresh(_steps, (int)(_seekStepMs / 1000));
        if (_seekImportButton is { } importButton) importButton.IsEnabled = !_writingPreference;
    }

    private void ShowLocalLibrary()
    {
        var add = new Button { Content = "添加本地视频", FontFamily = BodyFont, IsEnabled = !_choosingLibraryFile };
        _pageFocus = AddServerDrafts();
        _localLibraryAdd = add;
        _view.Children.Add(add);
        _view.Children.Add(new TextBlock
        {
            Text = _libraryFeedback ?? "本次预览会话有效。不会更改稳定版资源库；服务器资源库尚未接入。",
            FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap,
        });
#if DEBUG
        AddSyntheticLibraryCard();
        if (Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") == "1")
        {
            _catalogCard = new Button { Content = "服务器片库 · 测试预览", FontFamily = BodyFont };
            _catalogCard.Click += async (_, _) => await OpenPreviewCatalogAsync();
            _view.Children.Add(_catalogCard);
        }
#endif
        if (_library.Paths.Count > 0)
        {
            var list = new ListView { MaxHeight = 360, FontFamily = BodyFont, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None };
            AutomationProperties.SetName(list, "本地视频");
            foreach (string path in _library.Paths)
            {
                var row = new TextBlock { Text = Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis };
                list.Items.Add(row);
            }
            list.ItemClick += (_, args) =>
            {
                int index = list.Items.IndexOf(args.ClickedItem);
                if (index >= 0 && index < _library.Paths.Count)
                {
#if VIORA_CI_LOCAL_PLAYER_STAGES
                    LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.LibraryItemClickEnter);
#endif
                    OpenPlayer(_library.Paths[index]);
#if VIORA_CI_LOCAL_PLAYER_STAGES
                    LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.LibraryItemClickReturn);
#endif
                }
            };
            _view.Children.Add(list);
        }

        add.Click += async (_, _) =>
        {
#if DEBUG
            if (_syntheticLaunch is not null) return; // No local file chooser in the hosted HTTPS proof.
#endif
            if (_choosingLibraryFile) return;
            _choosingLibraryFile = true;
            add.IsEnabled = false;
            try
            {
                var picker = new FileOpenPicker(AppWindow.Id);
                foreach (string suffix in LocalVideoLibrary.Extensions) picker.FileTypeFilter.Add(suffix);
                var result = await picker.PickSingleFileAsync();
                if (result is not null)
                    _libraryFeedback = _library.Add(result.Path) switch
                    {
                        AddVideo.Invalid => "无法添加此文件，请选择支持的视频。",
                        AddVideo.Full => "本次会话最多添加 32 个视频。",
                        AddVideo.Duplicate => "此视频已经在列表中。",
                        _ => null
                    };
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                _libraryFeedback = $"无法添加本地视频。 (0x{failure.HResult:X8})";
            }
            finally
            {
                _choosingLibraryFile = false;
                if (!_exiting && _selected == ShellPage.Library)
                {
                    Show(ShellPage.Library);
                    _localLibraryAdd?.Focus(FocusState.Programmatic);
                }
            }
        };
    }

#if DEBUG
    private void CancelPreview()
    {
        RetireSyntheticLibrary();
        if (_selected == ShellPage.Downloads && DownloadsTransfer is { State: not DownloadRangeLoopback.Phase.Paused } transfer)
            transfer.Cancel();
        _clearSearch = null;
        _searchScroll = null;
        CancelSearchOpening();
        CheckSearchBinding();
        _favorites = null;
        _favoriteStop?.Cancel();
        _favoriteStop?.Dispose();
        _favoriteStop = null;
        _reloadResume = null;
        _resumeStop?.Cancel();
        _resumeStop?.Dispose();
        _resumeStop = null;
        var previous = _catalogStop;
        _catalogStop = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private async Task OpenPreviewCatalogAsync()
    {
        if (_catalogOpen || _selected != ShellPage.Library || _exiting) return;
        _searchCatalog = null; // Refresh is fail-closed, including cancellation or failure on a later page.
        _catalogStop = new System.Threading.CancellationTokenSource();
        var cancel = _catalogStop.Token;
        var endpoint = Environment.GetEnvironmentVariable("VIORA_DEBUG_PROVIDER");
        _view.Children.Clear();
        _lastContent = null;
        _view.Children.Add(new TextBlock
        {
            Text = "服务器片库 · 测试预览", FontFamily = BodyFont, Foreground = White, FontSize = 40,
        });
        var close = new Button { Content = "返回资源库", FontFamily = BodyFont };
        close.Click += (_, _) => ClosePreviewCatalog();
        _pageFocus = close;
        _view.Children.Add(close);
        var notice = new TextBlock
        {
            Text = "正在读取测试片库…", FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        _view.Children.Add(notice);
        close.Focus(FocusState.Programmatic);

        bool opening = false;
        var rows = new StackPanel { Spacing = 12 };
        void AddRow(string title, Func<Task<ProviderPreview.Sample>>? load)
        {
            if (load is null)
            {
                rows.Children.Add(new TextBlock { Text = title, FontFamily = BodyFont, Foreground = Secondary,
                    TextTrimming = TextTrimming.CharacterEllipsis });
                return;
            }
            var play = new Button { Content = title, FontFamily = BodyFont };
            string summary = notice.Text;
            play.Click += async (_, _) =>
            {
                if (opening || cancel.IsCancellationRequested) return;
                opening = true;
                notice.Text = "正在读取测试样片…";
                try
                {
                    if ((_playerWindow?.CatalogStopReport ?? _catalogStopReport) is { } report)
                        await report.WaitAsync(cancel);
                    var sample = await load();
                    if (cancel.IsCancellationRequested) return;
                    notice.Text = summary;
                    PlaySample(sample);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!cancel.IsCancellationRequested)
                        notice.Text = ex is InvalidDataException && endpoint is not null ? ex.Message :
                            $"无法打开测试样片，请返回重试。 (0x{ex.HResult:X8})";
                }
                finally { opening = false; }
            };
            rows.Children.Add(play);
        }

        try
        {
            if (endpoint is not null)
            {
                var login = _catalogSmokeReturning ? ProviderDiscovery.FixtureLogin.ReturningClient :
                    ProviderDiscovery.FixtureLogin.Primary;
                var items = await Task.Run(() => ProviderPreview.LoadAsync(endpoint, cancel, login), cancel);
                if (cancel.IsCancellationRequested) return;
                if (endpoint != SearchEndpoint()) throw new InvalidDataException("测试服务已更改，请重新加载片库。");
                _searchCatalog = CatalogSearch.Capture(endpoint, items);
                notice.Text = items.Count == 0 ? "已确认测试片库为空。" :
                    $"模拟服务器返回 {items.Count} 项 · 最多展示 20 项。仅指定版本可播放，关闭时可同步测试进度。";
                foreach (var item in System.Linq.Enumerable.Take(items, CatalogPreview.VisibleRows))
                {
                    if (ProviderPreview.CanPlay(item))
                        AddRow($"{item.Name} · 播放样片（版本 2）",
                            () => Task.Run(() => ProviderPreview.ReadSampleAsync(item, cancel), cancel));
                    else AddRow(item.Name, null);
                }
            }
            else
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Viora.Native.Windows", "DebugCatalogFixture");
                var result = await Task.Run(() => CatalogPreview.Read(folder, CatalogPreview.Scope), cancel);
                if (cancel.IsCancellationRequested) return;
                notice.Text = result.Status switch
                {
                    CatalogPreview.State.Missing => "未找到已保存的测试片库。",
                    CatalogPreview.State.Unreadable => "测试片库无法读取，未将其视为空库。",
                    _ when result.Total == 0 => "已确认测试片库为空。",
                    _ => $"已保存 {result.Total} 项测试内容 · 最多展示 20 项。仅指定样片可播放，不记录进度。",
                };
                foreach (var row in result.Rows)
                {
                    if (!CatalogPreview.IsSample(row)) AddRow(row.Title, null);
                    else AddRow($"{row.Title} · 播放内置样片", () =>
                    {
                        using var clip = typeof(CatalogPreview).Assembly.GetManifestResourceStream("Viora.Debug.Loopback.mp4");
                        var bytes = CatalogPreview.ReadSample(row, Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG"), clip);
                        return Task.FromResult(new ProviderPreview.Sample(bytes, ResumeTicks: 0));
                    });
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!cancel.IsCancellationRequested)
            {
                _searchCatalog = null;
                notice.Text = ex is InvalidDataException && endpoint is not null ? ex.Message :
                    $"测试片库读取失败，请返回重试。 (0x{ex.HResult:X8})";
            }
            return;
        }
        if (rows.Children.Count > 0)
        {
            var list = new ScrollViewer { Content = rows, MaxHeight = 380 };
            AutomationProperties.SetName(list, "测试片库");
            _view.Children.Add(list);
        }
    }

    private void PlaySample(ProviderPreview.Sample sample, bool fromSearch = false)
    {
        var window = _playerWindow ?? CreatePlayerWindow();
        window.CatalogSmokeFrame = _catalogSmokeFrame;
        window.CatalogSmokeResume = _catalogSmokeResume;
        window.Activate();
        window.PlayCatalogSample(sample, fromSearch);
    }

    private void ClosePreviewCatalog()
    {
        Show(ShellPage.Library);
        _catalogCard?.Focus(FocusState.Programmatic);
    }
#endif

    private void ShowHistory()
    {
        var note = new TextBlock { FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap };
        var list = new ListView
        {
            MaxHeight = 360, FontFamily = BodyFont, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
        };
        AutomationProperties.SetName(list, "本次会话的本地观看记录");
        list.ItemClick += (_, args) =>
        {
            // Bind to the original item, not an index that can change while playback starts.
            if (args.ClickedItem is TextBlock { Tag: LocalHistory.Video video }) OpenPlayer(replay: video);
        };
        Panel body = _view;
        Button? resume = null;
#if DEBUG
        if (ResumeEndpoint() is { } endpoint)
        {
            body = new StackPanel { Spacing = 14, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
            _view.Children.Add(new ScrollViewer { Content = body, MaxHeight = 380 });
            resume = AddResumeSection(body, endpoint);
        }
#endif
        body.Children.Add(note);
        body.Children.Add(list);
        _refreshHistory = () =>
        {
            list.Items.Clear();
            foreach (var video in _history.Recent)
                list.Items.Add(new TextBlock { Text = video.Title, Tag = video, TextTrimming = TextTrimming.CharacterEllipsis });
            bool empty = list.Items.Count == 0;
            note.Text = empty ? "本次会话还没有本地观看记录。" : "仅显示本次会话播放过的本地视频，选择后可重新打开。";
            list.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            _pageFocus = empty ? resume : list;
        };
        _refreshHistory();
    }

    private void Remember(LocalHistory.Video? video)
    {
        if (_exiting || !_history.Remember(video) || _refreshHistory is not { } refresh) return;
        // Avoid rebuilding the shell or refreshing a page that has since been replaced.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_exiting && ReferenceEquals(refresh, _refreshHistory)) refresh();
        });
    }

    private void OpenPlayer(string? path = null, LocalHistory.Video? replay = null)
    {
#if DEBUG
        if (_syntheticLaunch is not null) return; // Local playback uses the ordinary resume store.
#endif
        var window = _playerWindow ?? CreatePlayerWindow();
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.ActivateEnter);
#endif
        window.Activate();
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.ActivateReturn);
#endif
        // Check readiness on delivery, not before another queued open can start.
#if VIORA_CI_LOCAL_PLAYER_STAGES
        bool queued =
#endif
            window.DispatcherQueue.TryEnqueue(async () => await window.OpenFromShellAsync(path, replay));
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(queued ? LocalPlayerCrashStages.Stage.DispatchAccepted :
            LocalPlayerCrashStages.Stage.DispatchRejected);
#endif
    }

    private PlayerWindow CreatePlayerWindow()
    {
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.WindowCreateEnter);
#endif
        var window = new PlayerWindow(() => _seekStepMs, Remember, () => _subtitleChoice);
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.WindowCreateReturn);
#endif
        _playerWindow = window;
        window.Closed += (_, _) =>
        {
#if DEBUG
            _catalogStopReport = window.CatalogStopReport ?? _catalogStopReport;
#endif
            _playerWindow = null;
            if (_exiting) return;
#if DEBUG
            if (window.CatalogStopReport is not null) _reloadResume?.Invoke();
#endif
            Activate();
            FocusContent(FocusState.Programmatic);
        };
        return window;
    }

    private bool OnRail() =>
        _root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject node &&
        IsDescendant(node, _rail);

    private static bool IsDescendant(DependencyObject? node, DependencyObject root)
    {
        while (node is not null)
        {
            if (node == root) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_exiting || _draftDialogOpen ||
            args.GetCurrentPoint(_root).Properties.PointerUpdateKind != PointerUpdateKind.XButton1Pressed) return;
        _keyboard = false;
        args.Handled = true;
        NavigateBack(false);
    }

    private void NavigateBack(bool repeated)
    {
        switch (ShellNavigation.Back(_selected, OnRail(), _catalogOpen, repeated))
        {
            case ShellDestination.Content:
                FocusContent(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
                break;
#if DEBUG
            case ShellDestination.Parent:
                if (_syntheticCatalog is not null) CloseSyntheticLibrary();
                else ClosePreviewCatalog();
                break;
#endif
            case ShellDestination.Home:
                SelectPage(ShellPage.Home);
                break;
        }
    }

    private void NavigateKeys(object sender, KeyRoutedEventArgs args)
    {
        static bool ModifierDown(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        if (args.Handled || _exiting || _draftDialogOpen) return;
        var key = args.Key;
        if (key is not (VirtualKey.Escape or VirtualKey.GoBack or
            VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)) return;
        if (ModifierDown(VirtualKey.Control) || ModifierDown(VirtualKey.Shift)) return;
        bool alt = args.KeyStatus.IsMenuKeyDown;
        if (alt ? key == VirtualKey.Left : key is VirtualKey.Escape or VirtualKey.GoBack)
        {
            args.Handled = true;
            _keyboard = true;
            NavigateBack(args.KeyStatus.WasKeyDown);
            return;
        }
        if (alt) return;
        _keyboard = true;
        var focused = FocusManager.GetFocusedElement(_root.XamlRoot);
        if (OnRail())
        {
            args.Handled = true;
            if (key == VirtualKey.Right) FocusContent(FocusState.Keyboard);
            else if (key is VirtualKey.Up or VirtualKey.Down)
            {
                int i = _nav.FindIndex(x => ReferenceEquals(x.Button, focused));
                if (i >= 0)
                {
                    int j = Math.Clamp(i + (key == VirtualKey.Up ? -1 : 1), 0, _nav.Count - 1);
                    _nav[j].Button.Focus(FocusState.Keyboard);
                }
            }
        }
        else if (focused is Button or ListView or ListViewItem)
        {
            int index = _subtitles.FindIndex(x => ReferenceEquals(x.Button, focused));
            var row = index >= 0 ? _subtitles : _steps;
            if (index < 0) index = _steps.FindIndex(x => ReferenceEquals(x.Button, focused));
            if (key is VirtualKey.Left or VirtualKey.Right)
            {
                var target = index < 0
                    ? ShellNavigation.Horizontal(0, 1, key == VirtualKey.Left)
                    : ShellNavigation.Horizontal(index, row.Count, key == VirtualKey.Left);
                args.Handled = true;
                if (target == ShellDestination.Rail) SelectedRailButton().Focus(FocusState.Keyboard);
                else if (target == ShellDestination.Previous) row[index - 1].Button.Focus(FocusState.Keyboard);
                else if (target == ShellDestination.Next) row[index + 1].Button.Focus(FocusState.Keyboard);
            }
            else if (index >= 0)
            {
                args.Handled = true;
                if (row == _subtitles && key == VirtualKey.Down)
                    _steps.Find(x => x.Value * 1000L == _seekStepMs).Button?.Focus(FocusState.Keyboard);
                else if (row == _steps && key == VirtualKey.Up)
                    _subtitles[(int)_subtitleChoice].Button.Focus(FocusState.Keyboard);
            }
        }
        Layout();
    }

    private void Layout()
    {
        double s = ShellLayout.Scale(_root.ActualWidth), left = ShellLayout.ContentLeft * s;
        var expanded = _hover || (_keyboard && _root.XamlRoot is not null && OnRail());
        _rail.Width = (expanded ? ShellLayout.RailExpanded : ShellLayout.RailCollapsed) * s;
        _rail.Margin = new Thickness(ShellLayout.RailLeft * s, ShellLayout.SafeTop * s, 0, ShellLayout.SafeTop * s);
        _rail.Padding = new Thickness(16 * s, 28 * s, 16 * s, 28 * s);
        _rail.CornerRadius = new CornerRadius(24 * s);
        foreach (var item in _nav) item.Label.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _view.Margin = new Thickness(left, ShellLayout.PageTop * s, ShellLayout.SafeRight * s, 0);
        _top.Margin = new Thickness(0, ShellLayout.SafeTop * s, ShellLayout.SafeRight * s, 0);
#if DEBUG
        if (_searchScroll is { } search)
            search.MaxHeight = Math.Max(100, _root.ActualHeight - _view.Margin.Top - 285);
        // The surrounding StackPanel is not a scrolling viewport. Keep GridView virtualized.
        if (_favorites is { } favorites)
            favorites.MaxHeight = Math.Max(130, _root.ActualHeight - _view.Margin.Top - 210);
#endif
    }

    private void UpdateTime()
    {
        _clock.Text = DateTime.Now.ToString("HH:mm");
#if DEBUG
        CheckSearchBinding();
#endif
    }

    private static void AddAccelerator(UIElement control, VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) => { action(); args.Handled = true; };
        control.KeyboardAccelerators.Add(accelerator);
    }
}
