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
    private readonly StackPanel _view = new() { Spacing = 18 };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private ShellPage _selected = ShellPage.Home;
    private PlayerWindow? _playerWindow;
    private Control? _pageFocus;
    private Control? _lastContent;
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
    private static readonly SolidColorBrush Neutral = new(Colors.Transparent);
    private static readonly FontFamily BodyFont = new("ms-appx:///Assets/Fonts/MiSans-400.ttf#MiSans");

    public ShellWindow() : this(SeekPreference.ForPreview(), ProviderDraftStore.ForNative()) { }

    internal ShellWindow(SeekPreference seekPreference, ProviderDraftStore providerDrafts)
    {
        _seekPreference = seekPreference;
        _subtitlePreference = new SubtitlePreference(seekPreference.ProfileDirectory);
        _subtitleChoice = _subtitlePreference.Read().Choice;
        _providerDrafts = providerDrafts;
#if VIORA_RELEASE
        Title = "Viora";
#else
        Title = "Viora · 原生预览";
#endif
        _root.Background = ChromeBackground;
        _root.SizeChanged += (_, _) => Layout();
        _root.Loaded += (_, _) => FocusContent(FocusState.Programmatic);
        _root.PreviewKeyDown += NavigateKeys;
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        _root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => _cancelSettingsPanelEntry?.Invoke()), true);
        _root.PointerMoved += (_, _) => { _cancelSettingsPanelEntry?.Invoke(); if (_keyboard) { _keyboard = false; Layout(); } };
        _view.VerticalAlignment = VerticalAlignment.Top;
        _view.GotFocus += (_, args) =>
        {
            if (args.OriginalSource is Control control) _lastContent = control;
        };
        InitializeChrome();
        InitializeWelcomeBackdrop();
        _root.Children.Add(_welcomeBackdrop);
        _root.Children.Add(_view);
        _root.Children.Add(_railShade);
        _root.Children.Add(_rail);
        _root.Children.Add(_top);
        Content = _root;
        InstallStableTitleBar();
#if VIORA_ENGINE
        InstallCaptionActions();
#endif
        SetStableFirstWindowPlacement();
        ReadSeekStep();
        ReadAppearancePreference();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => UpdateTime();
        _timer.Start();
        UpdateTime();
        Closed += (_, _) =>
        {
            _exiting = true;
            _retireDraftAccountPage?.Invoke();
            _cancelSettingsPanelEntry?.Invoke();
            _cancelHomeDraftHandoff?.Invoke();
#if DEBUG
            CancelPreview();
#endif
            _timer.Stop();
            _playerWindow?.Close();
#if VIORA_ENGINE
            _mpvPage?.Shutdown();
#endif
        };
        Show(ShellPage.Home);
#if VIORA_ENGINE && DEBUG
        StartEngineShots();
#endif
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.ShellReady);
#endif
    }

    private void SelectPage(ShellPage page, bool openHomeDraft = false)
    {
        if (_exiting) return;
        _mouseFocusedRail = null; // No stale hover-return when an explicit navigation takes over.
        _cancelSettingsPanelEntry?.Invoke();
        if (!openHomeDraft) _cancelHomeDraftHandoff?.Invoke();
        var change = page != _selected || _catalogOpen;
#if VIORA_ENGINE
        change |= InEngineChild;
#endif
        if (change) Show(page, openHomeDraft);
        var state = _keyboard ? FocusState.Keyboard : FocusState.Programmatic;
        // Empty pages must leave a usable target, not focus an empty container.
        if (_pageFocus is null)
        {
#if VIORA_ENGINE
            // Engine pages take the focus themselves once they are in the tree.
            if (TopRows is not null) return;
#endif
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
        if (_root.XamlRoot is not { } currentRoot) return;
        var prior = FocusManager.GetFocusedElement(currentRoot);
        void RestoreNewPageFocus()
        {
            if (!_exiting && ReferenceEquals(target, _pageFocus) &&
                _root.XamlRoot is { } root && ReferenceEquals(prior, FocusManager.GetFocusedElement(root)))
                FocusContent(state);
        }
        if (target is { IsLoaded: false })
        {
            // Settings mounts controls inside new scroll regions. A queued retry
            // can arrive before they enter the tree and leave the rail overlay open.
            target.Loaded += OnTargetLoaded;
            void OnTargetLoaded(object sender, RoutedEventArgs args)
            {
                target.Loaded -= OnTargetLoaded;
                RestoreNewPageFocus();
            }
        }
        else DispatcherQueue.TryEnqueue(RestoreNewPageFocus);
    }

    private bool FocusContent(FocusState state)
    {
        if (_populatedDetail is null && _populatedHome is { } home) return home.FocusFirstPoster(state);
#if VIORA_ENGINE
        if (_layers.Count > 0) return _layers[^1].View is EngineRowsPage top ? top.FocusLast(state) : FocusManager.FindFirstFocusableElement(_layers[^1].View) is Control first0 && first0.Focus(state);
        if (_enginePage is EngineRowsPage page) return page.FocusLast(state);
        if (_enginePage is null && _engineHome is { } engineHome) return engineHome.FocusLast(state);
#endif
        if (_fullLibraryDraft is { } first && _libraryChrome?.Add is { IsEnabled: false } add &&
            (_lastContent is null || ReferenceEquals(_lastContent, add)) && IsDescendant(first, _view) &&
            first.Focus(state)) return true;
        if (_lastContent is { } last && IsDescendant(last, _view) && last.Focus(state)) return true;
        return _pageFocus?.Focus(state) == true;
    }

    private Button SelectedRailButton() => _nav.Find(x => x.Page == _selected).Button ?? _nav[0].Button;

    private void Show(ShellPage page, bool openHomeDraft = false)
    {
        if (_exiting) return;
#if VIORA_ENGINE
        EngineTrial.AppLog.Page(page.ToString());
#endif
        _retireDraftAccountPage?.Invoke();
        _cancelHomeDraftHandoff?.Invoke();
#if DEBUG
        CancelPreview();
#endif
        ClearPopulatedHome();
#if VIORA_ENGINE
        ClearEnginePage();
#endif
        _selected = page;
        _view.Children.Clear();
        _welcome = null;
        _libraryChrome = null;
        _fullLibraryDraft = null;
        _homeRows = null;
        _settings = null;
        _lastContent = null;
        _localLibraryAdd = null;
        _refreshHistory = null;
        _seekCycle = null;
        _subtitles.Clear();
        _preferenceNotice = null;
        _seekImportButton = null;
        if (page is not (ShellPage.Home or ShellPage.Settings or ShellPage.Library))
            _view.Children.Add(new TextBlock { Text = ShellLayout.Label(page), FontFamily = BodyFont, Foreground = White, FontSize = 40 });
        _pageFocus = null;
        if (page == ShellPage.Home)
        {
#if VIORA_ENGINE
            ShowEngineHome();
#else
            ShowWelcome();
#endif
        }
        else if (page == ShellPage.Library)
        {
#if VIORA_ENGINE
            ShowEngineLibrary();
#else
            ShowLocalLibrary(openHomeDraft);
#endif
        }
#if VIORA_ENGINE
        else if (page == ShellPage.Search)
        {
            ShowEngineSearch();
        }
        else if (page == ShellPage.History)
        {
            ShowEngineHistory();
        }
        else if (page == ShellPage.Favorites)
        {
            ShowEngineFavorites();
        }
        else if (page == ShellPage.Downloads)
        {
            ShowEngineDownloads();
        }
#endif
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
#if VIORA_ENGINE
            ShowEngineSettings();
#else
            ShowPlaybackPreferences();
#endif
        }
        else
        {
            _view.Children.Add(new TextBlock
            {
                Text = "此页尚未接入原生预览；稳定版功能没有变更。",
                FontFamily = BodyFont, Foreground = Secondary, FontSize = 19, TextWrapping = TextWrapping.Wrap,
            });
        }
#if VIORA_ENGINE
        RefreshPins();
#endif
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
        var settings = MountSettings();
        PopulatePlaybackSettings(settings);
    }

    private const string PlaybackPreferenceHint = "仅用于原生预览，下次打开视频时生效。";

    private void PopulatePlaybackSettings(SettingsView settings)
    {
        var subtitle = _subtitlePreference.Read();
        _subtitleChoice = subtitle.Choice;
        bool readable = ReadSeekStep() && subtitle.Readable;
        AddSubtitleChoices("默认字幕",
            [(0, "跟随片源"), (1, "简体中文"), (2, "繁体中文"), (3, "英文"), (4, "不显示")]);
        AddSeekCycle(settings.Section);
        _preferenceNotice = new TextBlock { Foreground = Secondary, FontFamily = BodyFont, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(_preferenceNotice, AutomationLiveSetting.Polite);
        _preferenceNotice.Text = _writingPreference ? "正在保存设置…" :
            readable ? PlaybackPreferenceHint : "部分预览设置无法读取，已使用默认值。";
        settings.Section.Children.Add(_preferenceNotice);
        AddSeekImport(settings.Section);
        RefreshChoices();

        void AddSubtitleChoices(string label, (int Value, string Text)[] options)
        {
            var heading = new TextBlock { Text = label, FontFamily = BodyFont, Foreground = SettingsMuted };
            settings.Section.Children.Add(MountSubtitleHelp(settings, heading));
            var choices = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var (value, text) in options)
            {
                var button = MakeSettingChoice(text, value);
                _subtitles.Add((value, button));
                var choice = (SubtitleChoice)value;
                button.Click += async (_, _) =>
                {
                    if (!_subtitles.Contains((value, button))) return;
                    await SavePlaybackPreferenceAsync(() => _subtitlePreference.Write(choice), () => _subtitleChoice = choice);
                };
                choices.Children.Add(button);
            }
            var scroll = new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = choices,
            };
            settings.Rows.Add((heading, scroll, choices));
            settings.Section.Children.Add(scroll);
        }
    }

    private async Task SavePlaybackPreferenceAsync(Action persist, Action apply)
    {
        if (_writingPreference || _exiting || _preferenceNotice is not { } notice) return;
        _writingPreference = true;
        RefreshChoices();
        notice.Text = "正在保存设置…";
        bool saved = false;
        try
        {
            await Task.Run(persist);
            apply();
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
            if (_selected == ShellPage.Settings && !_exiting && _preferenceNotice is { } current)
            {
                RefreshChoices(); // Refresh the current page without rebuilding or stealing focus.
                current.Text = saved ? PlaybackPreferenceHint : "保存失败，播放仍使用此前的设置。";
            }
        }
    }

    private void RefreshChoices()
    {
        foreach (var (value, button) in _subtitles)
        {
            bool selected = value == (int)_subtitleChoice;
            button.IsEnabled = !_writingPreference;
            PaintSettingChoice(button, selected);
            if (selected) _pageFocus = button;
            AutomationProperties.SetItemStatus(button, selected ? "已选择" : "");
        }
        RefreshSeekCycle();
        if (_seekImportButton is { } importButton) importButton.IsEnabled = !_writingPreference;
    }

    private void ShowLocalLibrary(bool openHomeDraft)
    {
        var add = new Button { Content = "添加本地视频", FontFamily = BodyFont, IsEnabled = !_choosingLibraryFile };
        _pageFocus = MountLibraryChrome(openHomeDraft);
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

        add.Click += async (_, _) => await ChooseLocalVideo(add);
    }

    private async System.Threading.Tasks.Task ChooseLocalVideo(Button add)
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
            if (FocusContent(FocusState.Programmatic) && _selected == ShellPage.Home &&
                _homeRows is { } rows && _lastContent is Control card &&
                (FindCard(rows.Added, card) >= 0 || FindCard(rows.Recent, card) >= 0))
            {
                // Playing adds a Recent shelf above Added. An already-focused
                // card does not automatically scroll back into the viewport.
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_exiting && _playerWindow is null && _selected == ShellPage.Home &&
                        ReferenceEquals(_homeRows, rows) && ReferenceEquals(_lastContent, card) &&
                        _root.XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), card))
                        card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                });
            }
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
        _cancelSettingsPanelEntry?.Invoke();
        if (_exiting || _draftDialogOpen ||
            args.GetCurrentPoint(_root).Properties.PointerUpdateKind != PointerUpdateKind.XButton1Pressed) return;
        _keyboard = false;
        args.Handled = true;
        NavigateBack(false);
    }

    // Back in the title bar, mouse button 4, Esc and Alt+Left take the same route.
    private void NavigateBack(bool repeated)
    {
#if VIORA_ENGINE
        if (_mpvPage is { } player)
        {
            player.Back();
            return;
        }
        // A child may still be loading while focus is on the rail. A visible
        // caption arrow must pop that child on its first click.
        if (!repeated && _populatedDetail is null && EngineBack()) return;
#endif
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
            case ShellDestination.Stay when !repeated && _selected == ShellPage.Home &&
                !_catalogOpen && _populatedDetail is null:
                QueueHomeHeroBack(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
                break;
        }
    }

#if VIORA_ENGINE
    private void OpenSearch()
    {
        if (_exiting || _draftDialogOpen || _choosingLibraryFile || _mpvPage is not null || TopRows?.HasOverlay == true) return;
        if (TopRows is SearchPage search)
            search.FocusFirst(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        else SelectPage(ShellPage.Search);
    }
#endif

    private void NavigateKeys(object sender, KeyRoutedEventArgs args)
    {
        static bool ModifierDown(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        _cancelSettingsPanelEntry?.Invoke();
        if (args.Handled || _exiting || _draftDialogOpen) return;
#if VIORA_ENGINE
        if (_mpvPage is { } player)
        {
            if (player.Editing) return;
            if (args.Key == VirtualKey.Left && args.KeyStatus.IsMenuKeyDown && !ModifierDown(VirtualKey.Control) && !ModifierDown(VirtualKey.Shift))
            {
                args.Handled = true;
                if (!args.KeyStatus.WasKeyDown) player.Back();
                return;
            }
            player.OnKey(args);
            return;
        }
        if (args.Key == VirtualKey.F11 && !args.KeyStatus.IsMenuKeyDown &&
            !ModifierDown(VirtualKey.Control) && !ModifierDown(VirtualKey.Shift))
        {
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) ToggleShellFullscreen();
            return;
        }
        // The desktop shortcuts in lib/app/input/intents.dart never take a slash
        // from an editor or page the content behind a popup.
        if (!args.KeyStatus.IsMenuKeyDown && !ModifierDown(VirtualKey.Control) && !ModifierDown(VirtualKey.Shift) &&
            !ModifierDown(VirtualKey.LeftWindows) && !ModifierDown(VirtualKey.RightWindows) &&
            args.Key is (VirtualKey)0xBF or VirtualKey.GamepadY or VirtualKey.PageDown or VirtualKey.PageUp)
        {
            var at = FocusManager.GetFocusedElement(_root.XamlRoot);
            if (args.Key == VirtualKey.GamepadY || args.Key == (VirtualKey)0xBF && at is not (TextBox or PasswordBox))
            {
                args.Handled = true;
                if (!args.KeyStatus.WasKeyDown) OpenSearch();
                return;
            }
            if (args.Key is VirtualKey.PageDown or VirtualKey.PageUp && TopRows is { HasOverlay: false } page &&
                at is DependencyObject target && IsDescendant(target, page) && at is not TextBox { AcceptsReturn: true })
            {
                args.Handled = true;
                _keyboard = true;
                var direction = args.Key == VirtualKey.PageDown ? VirtualKey.Down : VirtualKey.Up;
                for (var step = 0; step < 3; step++)
                {
                    if (!page.Navigate(direction)) break;
                    var next = FocusManager.GetFocusedElement(_root.XamlRoot);
                    if (ReferenceEquals(next, at)) break;
                    at = next;
                }
                Layout();
                return;
            }
        }
#endif
        var key = args.Key;
        if (key is not (VirtualKey.Escape or VirtualKey.GoBack or
            VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)) return;
        if (ModifierDown(VirtualKey.Control) || ModifierDown(VirtualKey.Shift)) return;
        _mouseFocusedRail = null; // A keyboard navigation now owns focus.
        bool alt = args.KeyStatus.IsMenuKeyDown;
        if (!alt && key == VirtualKey.Escape && DismissSubtitleHelp())
        {
            args.Handled = true;
            return;
        }
        // This one native editor owns its caret and IME keys. Do not send
        // its Escape or directional keys through shell navigation.
        if (OwnsSettingsSearchEditor()) return;
        if (!alt && key == VirtualKey.Escape && _populatedDetail is not null)
        {
            args.Handled = true;
            _keyboard = true;
            if (!args.KeyStatus.WasKeyDown) ClosePopulatedDetail();
            Layout();
            return;
        }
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
#if VIORA_ENGINE
        if (key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down && TopRows is { Visibility: Visibility.Visible } rows &&
            focused is DependencyObject onRows && IsDescendant(onRows, rows))
        {
            // In a text box ← → move the caret.
            if (focused is TextBox or PasswordBox && key is VirtualKey.Left or VirtualKey.Right) return;
            // At a page's left edge the key goes on to the navigation; a page over another has none beside it.
            if (rows.Navigate(key) || _layers.Count > 0)
            {
                args.Handled = true;
                Layout();
                return;
            }
        }
#endif
        // Let the mounted native media rail receive horizontal input after shell preview.
        if (key is VirtualKey.Left or VirtualKey.Right &&
            _populatedHome is { } populated && focused is DependencyObject element &&
            IsDescendant(element, populated))
        {
            Layout();
            return;
        }
#if VIORA_ENGINE
        if (key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down && _layers.Count > 0 && _layers[^1].View is EngineRowsPage open)
        {
            // A 详情 covers the navigation: focus lost under it comes back to the page.
            open.FocusLast(FocusState.Keyboard);
            args.Handled = true;
            return;
        }
#endif
        if (OnRail())
        {
            args.Handled = true;
            if (key == VirtualKey.Right) FocusContent(FocusState.Keyboard);
            else if (key is VirtualKey.Up or VirtualKey.Down)
            {
#if VIORA_ENGINE
                var rail = RailButtons();
#else
                var rail = _nav.ConvertAll(x => x.Button);
#endif
                int i = rail.FindIndex(x => ReferenceEquals(x, focused));
                if (i >= 0)
                {
                    int j = Math.Clamp(i + (key == VirtualKey.Up ? -1 : 1), 0, rail.Count - 1);
                    rail[j].Focus(FocusState.Keyboard);
                }
            }
        }
        else if (NavigateWelcome(focused as DependencyObject, key) || NavigateSettings(focused as DependencyObject, key))
        {
            args.Handled = true;
        }
        else if (focused is Button or ListView or ListViewItem)
        {
            int index = _subtitles.FindIndex(x => ReferenceEquals(x.Button, focused));
            bool seek = _seekCycle is { } cycle && ReferenceEquals(cycle.Button, focused);
            if (key is VirtualKey.Left or VirtualKey.Right)
            {
                var target = index < 0
                    ? ShellNavigation.Horizontal(0, 1, key == VirtualKey.Left)
                    : ShellNavigation.Horizontal(index, _subtitles.Count, key == VirtualKey.Left);
                args.Handled = true;
                if (target == ShellDestination.Rail) SelectedRailButton().Focus(FocusState.Keyboard);
                else if (target == ShellDestination.Previous) _subtitles[index - 1].Button.Focus(FocusState.Keyboard);
                else if (target == ShellDestination.Next) _subtitles[index + 1].Button.Focus(FocusState.Keyboard);
            }
            else if (index >= 0 || seek)
            {
                args.Handled = true;
                if (index >= 0 && key == VirtualKey.Down)
                    _seekCycle?.Button.Focus(FocusState.Keyboard);
                else if (seek && key == VirtualKey.Up)
                    _subtitles[(int)_subtitleChoice].Button.Focus(FocusState.Keyboard);
            }
        }
        Layout();
    }

    private void Layout()
    {
        double s = ShellLayout.Scale(_root.ActualWidth), left = ShellLayout.ContentLeft * s;
        LayoutChrome(s, _hover || (_keyboard && OnRail()));
        _view.Margin = new Thickness(left, _welcome is null ? ShellLayout.PageTop * s : 0, ShellLayout.SafeRight * s, 0);
        LayoutWelcome(s);
        LayoutSettings(s);
        LayoutLibraryChrome(s);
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
