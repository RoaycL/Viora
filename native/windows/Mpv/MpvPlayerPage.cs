#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Windows.Foundation;

namespace Viora.WinUI.Mpv;

/// <summary>What the page needs from the window it plays in.</summary>
/// <param name="Frame">(caption buttons shown, small window): the window's own chrome follows the player.</param>
internal sealed record PlayerHost(AppWindow Window, IntPtr Handle, Func<double> SeekSeconds, Action<bool, bool> Frame, Action Closed);

/// <summary>
/// A media-server title on libmpv (the stable app's Windows player engine), inside the main
/// window, with the stable player's controls (lib/features/player): laid out on its 2240-wide
/// design canvas and scaled with the window. Menus are in MpvPlayerPage.Menus.cs, keys and the
/// small window in MpvPlayerPage.Input.cs. The engine side comes in as a <see cref="ServerStream"/>.
/// </summary>
internal sealed partial class MpvPlayerPage : Grid
{
    private const double OsdSeconds = 5, SkipButtonSeconds = 3;
    private const int CountdownSeconds = 3;

    /// <summary>libmpv and ANGLE ship next to the app (CI copies media_kit's builds there).</summary>
    public static bool Available =>
        Environment.GetEnvironmentVariable("VIORA_SYSTEM_PLAYER") != "1" &&
        new[] { "libmpv-2.dll", "libEGL.dll", "libGLESv2.dll" }.All(f => File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, f)));

    private readonly PlayerHost _host;
    private readonly EngineTrialSession _engine;
    private readonly PlayerPreferences _prefs;

    // The picture fills the window; everything else sits on the design canvas over it.
    private readonly SwapChainPanel _video = new();
    private readonly DanmakuLayer _danmaku = new() { IsHitTestVisible = false, DesignWidth = ShellLayout.Width };
    private readonly Grid _hit = new() { Background = PlayerUi.Brush(0) };
    private readonly Canvas _stage = new();
    private readonly Grid _design = new();
    private readonly ScaleTransform _scale = new();

    private readonly Grid _osd = new() { OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(250) } };
    private readonly GradientStop _shadeStop = new() { Color = PlayerUi.Argb(0), Offset = 0.62 };
    private readonly TextBlock _title = PlayerUi.Text(32, bold: true);
    private readonly TextBlock _download = PlayerUi.Text(20, color: 0xD9FFFFFF, tabular: true);
    // 「已缓冲 5 分 38 秒」 as an icon and 5:38; the speed while downloading. The words stay in the tooltip.
    private readonly Border _downloadIcon = new() { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _downloadView = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    private string? _downloadGlyph;
    private readonly TextBlock _clock = PlayerUi.Text(22, color: 0xD9FFFFFF, tabular: true);
    private readonly TextBlock _positionText = PlayerUi.Text(24, bold: true, tabular: true);
    private readonly TextBlock _durationText = PlayerUi.Text(24, color: PlayerUi.TextSecondary, tabular: true);
    private readonly PlayerSeekBar _seekBar = new();
    private readonly PlayerSlider _volumeSlider = new(150, 44, 5, 16, upright: true);
    private readonly TextBlock _volumeText = PlayerUi.Text(17, bold: true, tabular: true);
    private Border _volumePop = null!;
    /// <summary>The source's resolution in the 片源 button's frame (「4K」「1080P」), empty when unknown.</summary>
    private string _qualityLabel = "";
    private readonly PlayerUi.IconButton _danmakuButton, _danmakuSetup, _smallButton, _fullButton, _audioButton, _subtitleButton, _moreButton, _playButton, _nextButton, _muteButton;
    private readonly PlayerUi.IconButton _qualityButton, _episodesButton, _rateButton;
    private readonly Grid _row = new() { Height = 76 };
    private readonly Border _panelHost = new() { Visibility = Visibility.Collapsed };
    private Border _bar = null!;

    private readonly ProgressRing _ring = new()
    {
        Width = 72, Height = 72, Foreground = PlayerUi.Brush(0xFFFFFFFF), IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _seekText = PlayerUi.Text(44, bold: true, tabular: true);
    private readonly Border _seekGlass;
    private readonly PreviewThumb _seekThumb = new(400);
    private PlayerPreview? _preview;
    /// <summary>What <see cref="LoadExtras"/> last asked for: one file on one server.</summary>
    private PlayerContext? _extrasOf;
    private List<(double Start, string Name)> _chapters = [];
    private readonly Grid _skipHost = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly PlaybackJournal _journal = new(AppLog.Write);
    private int _mediaTurn;
    private long _loadStarted, _seekStarted, _bufferStarted;
    private readonly Border _info;
    private readonly StackPanel _infoRows = new() { Spacing = 8, Margin = new Thickness(0, 16, 0, 0) };
    private readonly List<(TextBlock Key, TextBlock Value)> _infoFields = [];
    private readonly Border _error;
    private readonly TextBlock _errorText = PlayerUi.Text(22, color: 0xFFFF6B6B);
    private readonly Border _toast;
    private readonly TextBlock _toastText = PlayerUi.Text(20);
    private readonly Border _toastMark = new() { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
    private readonly PlayerMenu _menu = new() { OverVideo = true };
    private PlayerAdjuster? _adjuster;

    private readonly DispatcherQueueTimer _tick, _report, _toastTimer, _seekTimer, _countdownTimer, _volumeTimer;

    private MpvPlayer? _mpv;
    private MpvRenderer? _renderer;
    private ServerStream? _stream;
    private PlaybackStartup? _startup;
    private PlayerContext? _context;
    private bool _transcoded, _closed, _switching, _finished;
    private TaskCompletionSource<bool>? _openingMedia;
    private bool _candidateLoaded;
    private int? _deferredError;
    private double _positionS, _durationS, _cacheS, _rate = 1;
    private bool _paused, _buffering, _loaded, _clockReady;
    private readonly PlaybackSeek _seek = new();
    private double _volume;
    private bool _muted;

    private bool _osdShown = true, _hoverControls;
    private DateTime _osdUntil = DateTime.UtcNow.AddSeconds(OsdSeconds);
    private DateTime _slowTick;
    private PlayerPanel? _panel;

    private readonly DanmakuLoad _comments = new();
    private DanmakuTrack? _danmakuTrack => _comments.Track;
    private int _danmakuSearch;

    private IReadOnlyList<SkipSegment> _found = [], _segments = [];
    private bool _segmentsAsked;
    private ManualMark _mark = new();
    private SegmentSession? _segmentSession;
    private bool _neighboursPending;
    private SkipAction? _skip;
    private DateTime _skipSince;
    private int? _countdown;
    private bool _sleepStopped;

    private Task<EpisodeQueue>? _episodes;
    private EpisodeQueue? _episodesSoFar;
    private CancellationTokenSource? _episodeStop;
    private QueueEpisode? _next, _previous, _retryEpisode, _afterGap;
    private SourceSearch? _elsewhere;

    public MpvPlayerPage(PlayerHost host, EngineTrialSession engine)
    {
        _host = host;
        _engine = engine;
        _prefs = engine.Player;
        // The stable app's IndexSyncGate: background index sync waits while a video plays.
        VioraEngineMethods.HoldIndexSync();
        (_volume, _muted) = (_prefs.Volume, _prefs.Muted);

        _danmakuButton = new("", "弹幕：关", ToggleDanmaku, draw: (_, hover) => PlayerUi.DanmakuGlyph(DanmakuOn, hover));
        _danmakuButton.View.RightTapped += (_, e) => { e.Handled = true; OpenDanmakuMenu(); };
        _danmakuSetup = new("", "弹幕设置", () => OpenDanmakuMenu(), draw: (_, hover) => PlayerUi.DanmakuSettingsGlyph(hover));
        _smallButton = new(PlayerIcons.PictureInPictureAlt, "小窗播放", ToggleMini, 30);
        _fullButton = new(PlayerIcons.Fullscreen, "全屏", ToggleFullscreen, 40);
        _audioButton = new(PlayerIcons.GraphicEq, "音轨", () => OpenAudioMenu());
        _subtitleButton = new(PlayerIcons.SubtitlesOutlined, "字幕", () => OpenSubtitleMenu(), 30);
        _moreButton = new(PlayerIcons.Settings, "播放设置", () => OpenMoreMenu(), 34);
        _playButton = new(PlayerIcons.Pause, "暂停", TogglePause, 50, 76);
        _nextButton = new(PlayerIcons.SkipNext, "下一集", () => PlayNeighbour(1), 40);
        _muteButton = new(PlayerIcons.VolumeUp, "静音", ToggleMute, 34);
        // The words as before (USER 2026-12-31), but without frames: plain text that lights up like the icons.
        _qualityButton = new("", "切换资源", OpenSources, draw: (_, hover) => PlayerUi.WordGlyph(_qualityLabel.Length > 0 ? _qualityLabel : "片源", hover));
        _episodesButton = new("", "选集", OpenEpisodes, draw: (_, hover) => PlayerUi.WordGlyph("选集", hover));
        _rateButton = new("", "倍速", () => OpenRateMenu(),
            draw: (_, hover) => PlayerUi.WordGlyph(Math.Abs(_rate - 1) < 0.001 ? "倍速" : PlayerRules.Rate(_rate) + "x", hover));
        foreach (var words in new[] { _qualityButton, _episodesButton, _rateButton })
        {
            words.View.Width = double.NaN;
            words.View.Padding = new Thickness(16, 0, 16, 0);
        }

        _seekGlass = PlayerUi.Frost(PlayerUi.Glass(24, new Thickness(36, 20, 36, 20), new StackPanel { Spacing = 16, Children = { _seekThumb, _seekText } }));
        _seekText.HorizontalAlignment = HorizontalAlignment.Center;
        _info = BuildInfo();
        _seekBar.InfoPanel = _info;
        _error = BuildError();
        _toast = PlayerUi.Frost(PlayerUi.Note(_toastText, _toastMark));

        DispatcherQueueTimer Timer(double ms, Action run, bool repeat)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(ms);
            timer.IsRepeating = repeat;
            timer.Tick += (_, _) => { if (!_closed) run(); };
            return timer;
        }
        _tick = Timer(250, Tick, true);
        _report = Timer(2_000, Report, true);
        _toastTimer = Timer(2_000, () => Motion.NoteOut(_toast, () => _toast.Visibility = Visibility.Collapsed), false);
        _seekTimer = Timer(PlaybackSeek.PreviewMs, CommitSeek, false);
        _countdownTimer = Timer(1_000, Countdown, true);
        _volumeTimer = Timer(800, SaveVolume, false);

        Build();
        WireInput();
        // Layout runs whenever a frosted surface appears, moves or goes: keep the blur under them.
        LayoutUpdated += (_, _) => UpdateBlur();
        ShowVolume();
        ApplyDanmakuStyle();
        Loaded += (_, _) => Focus(FocusState.Programmatic);
    }

    private bool IsEpisode => _context?.Item.Kind == ItemKind.Episode;
    private bool DanmakuOn => _danmakuTrack is not null && _danmaku.Visibility == Visibility.Visible;

    // ---- layout ----

    private void Build()
    {
        Background = PlayerUi.Brush(0xFF000000);
        IsTabStop = true;
        _video.SizeChanged += (_, _) => ResizeVideo();
        _video.CompositionScaleChanged += (_, _) => ResizeVideo();
        Children.Add(_video);
        Children.Add(_danmaku);
        Children.Add(_secondLine);
        Children.Add(_hit);
        Children.Add(_stage);
        _design.RenderTransform = _scale;
        _stage.Children.Add(_design);
        SizeChanged += (_, _) => Rescale();

        BuildOsd();
        _design.Children.Add(_ring);
        Middle(_seekGlass);
        _design.Children.Add(_seekGlass);
        _design.Children.Add(_osd);
        _skipHost.Margin = new Thickness(0, 0, PlayerUi.SafeH, 250);
        _design.Children.Add(_skipHost);
        _info.HorizontalAlignment = HorizontalAlignment.Right;
        _info.VerticalAlignment = VerticalAlignment.Top;
        _info.Visibility = Visibility.Collapsed;
        _design.Children.Add(_info);
        Middle(_error);
        _error.IsHitTestVisible = true;
        _design.Children.Add(_error);
        _design.Children.Add(BuildMini());
        _menu.Closed += () => MarkOpen(null);
        _design.Children.Add(_menu);
        _toast.HorizontalAlignment = HorizontalAlignment.Center;
        _toast.VerticalAlignment = VerticalAlignment.Bottom;
        _toast.IsHitTestVisible = false;
        _toast.Visibility = Visibility.Collapsed;
        _design.Children.Add(_toast);

        static void Middle(Border view)
        {
            view.HorizontalAlignment = HorizontalAlignment.Center;
            view.VerticalAlignment = VerticalAlignment.Center;
            view.IsHitTestVisible = false;
            view.Visibility = Visibility.Collapsed;
        }
    }

    private void BuildOsd()
    {
        _osd.Children.Add(new Rectangle
        {
            IsHitTestVisible = false,
            Fill = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = PlayerUi.Argb(0xB3000000), Offset = 0 },
                    new GradientStop { Color = PlayerUi.Argb(0), Offset = 0.2 },
                    _shadeStop,
                    new GradientStop { Color = PlayerUi.Argb(0x80000000), Offset = 1 },
                },
            },
        });

        // Top: back, title, download, clock. Every other button is in the bottom bar (USER 2026-12-31).
        var top = new Grid
        {
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(PlayerUi.SafeH, PlayerUi.SafeV, PlayerUi.SafeH, 0),
            Background = PlayerUi.Brush(0),
        };
        var close = new PlayerUi.IconButton(PlayerIcons.ArrowBack, "返回", Close);
        _title.Margin = new Thickness(16, 0, 24, 0);
        _downloadView.Margin = new Thickness(0, 0, 24, 0);
        _downloadView.Children.Add(_downloadIcon);
        _downloadView.Children.Add(_download);
        _clock.Margin = new Thickness(20, 0, 0, 0);
        Line(top, 1, close.View, _title, _downloadView, _clock);
        HoverKeepsOsd(top);
        _osd.Children.Add(top);

        // Bottom: the times over the timeline; below it the buttons or the episodes. The stable app puts
        // these on frosted glass; the user had it removed here (2026-12-25) because it covers the subtitles.
        _positionText.Text = _durationText.Text = "00:00";
        var slash = PlayerUi.Text(24, color: PlayerUi.TextSecondary);
        slash.Text = "/";
        var time = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _positionText, slash, _durationText } };
        Line(_row, 5, _playButton.View, _nextButton.View, PlayerUi.Separator(), _danmakuButton.View, _danmakuSetup.View, new Grid(),
            _episodesButton.View, _rateButton.View, _qualityButton.View, _subtitleButton.View, _audioButton.View, _muteButton.View,
            PlayerUi.Separator(), _moreButton.View, _smallButton.View, _fullButton.View);
        _row.Margin = new Thickness(-12, 6, -12, 0); // the icons, not their hover discs, line up with the timeline
        _panelHost.Margin = new Thickness(0, 14, 0, 0);
        var column = new StackPanel { Children = { time, _seekBar, _row, _panelHost } };
        _bar = new Border { Padding = new Thickness(28, 18, 28, 12), Child = column, Background = PlayerUi.Brush(0) };
        _bar.VerticalAlignment = VerticalAlignment.Bottom;
        _bar.Margin = new Thickness(PlayerUi.SafeH - 28, 0, PlayerUi.SafeH - 28, PlayerUi.SafeV - 12 - 12);
        _bar.SizeChanged += (_, _) => { PlaceSubtitles(); PlaceRightOverlays(); };
        HoverKeepsOsd(_bar);
        _osd.Children.Add(_bar);
        BuildVolume();

        _seekBar.DragStarted += CancelPreviewSeek;
        _seekBar.KeyboardStep = Math.Max(1, _host.SeekSeconds());
        _seekBar.GotFocus += (_, _) => ShowOsd();
        _seekBar.Seek += SeekTo;
        _volumeSlider.Moved += f => SetVolume(f, unmute: true);
        _volumeSlider.Wheel += way => SetVolume((_muted ? 0 : _volume) + way * 0.05, unmute: true);
    }

    /// <summary>One row of children; column <paramref name="star"/> takes the free width.</summary>
    private void ShowDownload(double? speed, double ahead)
    {
        var words = PlayerRules.DownloadStatus(speed, ahead);
        _downloadView.Visibility = words is null ? Visibility.Collapsed : Visibility.Visible;
        if (words is null) return;
        var buffered = words.StartsWith("已缓冲", StringComparison.Ordinal);
        _download.Text = buffered ? PlayerRules.Clock(Math.Floor(ahead)) : words;
        var glyph = buffered ? PlayerIcons.DownloadDone : PlayerIcons.Downloading;
        if (glyph != _downloadGlyph)
        {
            _downloadGlyph = glyph;
            _downloadIcon.Child = PlayerIcons.Create(glyph, 22, PlayerUi.Brush(0xD9FFFFFF));
        }
        ToolTipService.SetToolTip(_downloadView, buffered ? words : "下载速度 " + words);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_downloadView, buffered ? words : "下载速度 " + words);
    }

    private static void Line(Grid row, int star, params FrameworkElement[] children)
    {
        for (int i = 0; i < children.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = i == star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            SetColumn(children[i], i);
            row.Children.Add(children[i]);
        }
    }

    private void HoverKeepsOsd(FrameworkElement controls)
    {
        controls.PointerEntered += (_, _) => _hoverControls = true;
        controls.PointerExited += (_, _) => { _hoverControls = false; KeepOsd(); };
        // Clicks between the buttons don't pause.
        controls.Tapped += (_, e) => e.Handled = true;
        controls.DoubleTapped += (_, e) => e.Handled = true;
    }

    private Border BuildInfo()
    {
        var title = PlayerUi.Text(28, bold: true);
        title.Text = "媒体信息";
        var copy = PlayerUi.Pill("复制故障摘要", false, CopyPlaybackReport);
        copy.HorizontalAlignment = HorizontalAlignment.Right;
        title.VerticalAlignment = VerticalAlignment.Center;
        var heading = new Grid { Children = { title, copy } };
        var body = new StackPanel { Children = { heading, _infoRows } };
        var scroll = new ScrollViewer
        {
            Content = body, IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var glass = PlayerUi.Frost(PlayerUi.Glass(24, new Thickness(28), scroll));
        glass.Width = 620;
        HoverKeepsOsd(glass);
        return glass;
    }

    private void CopyPlaybackReport()
    {
        try
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(_journal.Summary());
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            Toast("已复制本次播放的脱敏摘要");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Fault("Player.CopyReport", error);
            Toast("剪贴板暂不可用，请重试");
        }
    }

    private Border BuildError()
    {
        var title = PlayerUi.Text(36, bold: true);
        title.Text = "无法播放";
        _errorText.TextWrapping = TextWrapping.Wrap;
        var advice = PlayerUi.Text(20, color: PlayerUi.TextSecondary);
        advice.Text = "可能是线路不通或格式不受支持：可以在「播放资源」里换一个版本，或在资源库里对这台服务器测速 / 切换线路后重试。";
        advice.TextWrapping = TextWrapping.Wrap;
        var glass = PlayerUi.Frost(PlayerUi.Glass(24, new Thickness(44), new StackPanel
        {
            Spacing = 16,
            Children =
            {
                title, _errorText, advice,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 24, Margin = new Thickness(0, 12, 0, 0),
                    Children = { PlayerUi.Pill("重试", true, Retry), PlayerUi.Pill("换片源", false, OpenSources),
                        PlayerUi.Pill("复制故障摘要", false, CopyPlaybackReport), PlayerUi.Pill("返回", false, Close) },
                },
            },
        }));
        glass.MaxWidth = 900;
        return glass;
    }

    /// <summary>The stable app's rule: a 2240-wide canvas, never drawn below 60% (the small window excepted).</summary>
    private void Rescale()
    {
        if (ActualWidth < 1 || ActualHeight < 1) return;
        var k = _mini ? ActualWidth / ShellLayout.Width : ShellLayout.Scale(ActualWidth);
        _scale.ScaleX = _scale.ScaleY = k;
        _design.Width = ActualWidth / k;
        _design.Height = ActualHeight / k;
        _toastText.MaxWidth = Math.Max(0, _design.Width - 2 * PlayerUi.SafeH - 100);
        _info.MaxWidth = Math.Max(0, _design.Width - 2 * PlayerUi.SafeH);
        _toast.Margin = new Thickness(0, 0, 0, Math.Max(0, (_design.Height - 58) * 0.07));
        _menu.CloseAll();
        ShowVolumePop(false);
        PlaceSubtitles();
    }

    private Rect RectOf(FrameworkElement view) =>
        view.TransformToVisual(_design).TransformBounds(new Rect(0, 0, view.ActualWidth, view.ActualHeight));

    /// <summary>Where a bar button's panel stands: centred over the button, above the times and the timeline.</summary>
    private Rect Over(PlayerUi.IconButton button)
    {
        var at = RectOf(button.View);
        var top = Math.Min(at.Top, RectOf(_positionText).Top);
        return new Rect(at.X, top, at.Width, Math.Max(1, at.Bottom - top));
    }

    // ---- the upright volume slider over its button, while the pointer or the keyboard is there ----

    private bool _overMute, _overVolume;

    private void BuildVolume()
    {
        _volumeText.HorizontalAlignment = HorizontalAlignment.Center;
        _volumeSlider.HorizontalAlignment = HorizontalAlignment.Center;
        _volumeSlider.EnableVolumeKeys();
        _volumePop = PlayerUi.Frost(PlayerUi.Popup(20, new Thickness(0, 14, 0, 18),
            new StackPanel { Spacing = 14, Children = { _volumeText, _volumeSlider } }));
        _volumePop.Width = 64;
        _volumePop.HorizontalAlignment = HorizontalAlignment.Left;
        _volumePop.VerticalAlignment = VerticalAlignment.Bottom;
        _volumePop.Visibility = Visibility.Collapsed;
        HoverKeepsOsd(_volumePop);
        _osd.Children.Add(_volumePop);

        // A moment to cross from the button to the slider and back.
        var leave = DispatcherQueue.CreateTimer();
        leave.IsRepeating = false;
        leave.Interval = TimeSpan.FromMilliseconds(250);
        void Leave()
        {
            leave.Stop();
            leave.Start();
        }
        leave.Tick += (_, _) =>
        {
            if (!_closed && !_overMute && !_overVolume && !_volumeSlider.Dragging && _volumeSlider.FocusState != FocusState.Keyboard) ShowVolumePop(false);
        };
        // Its own tooltip would cover the slider.
        ToolTipService.SetPlacement(_muteButton.View, Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Bottom);
        _muteButton.View.PointerEntered += (_, _) => { _overMute = true; ShowVolumePop(true); };
        _muteButton.View.PointerExited += (_, _) => { _overMute = false; Leave(); };
        _volumePop.PointerEntered += (_, _) => _overVolume = true;
        _volumePop.PointerExited += (_, _) => { _overVolume = false; Leave(); };
        _volumeSlider.Released += Leave;
        _volumeSlider.GotFocus += (_, _) => ShowOsd();
        _volumeSlider.LostFocus += (_, _) => Leave();
        _muteButton.View.PointerWheelChanged += (_, e) =>
        {
            e.Handled = true;
            SetVolume((_muted ? 0 : _volume) + PlayerUi.Wheel(e, _muteButton.View) * 0.05, unmute: true);
        };
    }

    private void ShowVolumePop(bool show)
    {
        if (!show)
        {
            _overMute = _overVolume = false;
            if (_volumeSlider.FocusState == FocusState.Keyboard) Focus(FocusState.Programmatic);
            _volumePop.Visibility = Visibility.Collapsed;
            return;
        }
        if (_mini || _row.Visibility != Visibility.Visible || _volumePop.Visibility == Visibility.Visible) return;
        var at = RectOf(_muteButton.View);
        _volumePop.Margin = new Thickness(at.X + (at.Width - _volumePop.Width) / 2, 0, 0, Math.Max(0, _design.Height - at.Top + 2));
        _volumePop.Visibility = Visibility.Visible;
        _osd.UpdateLayout(); // the keyboard can only enter what is laid out
    }

    // ---- opening ----

    /// <summary>Plays <paramref name="stream"/>: a new title, another version, or the same one transcoded.</summary>
    public async void Open(ServerStream stream, bool transcoded = false, bool paused = false)
    {
        if (!ReferenceEquals(_stream?.Recorder, stream.Recorder)) StopReporting(ended: false);
        try
        {
            _journal.Record(PlayStep.Open, PlayResult.Start);
            Adopt(stream, transcoded);
            var intro = StartupIntro(stream);
            await EnsurePlayer();
            var skipped = await intro;
            if (_closed || !ReferenceEquals(_stream, stream) || _mpv is null) return;
            Buffer(_mpv);
            var start = skipped?.EndMs ?? stream.StartMs;
            _segmentSession?.Start(start, skipped);
            LoadMedia(_mpv, stream, paused, start);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (_closed || !ReferenceEquals(_stream, stream)) return;
            AppLog.Fault("Player.Open", e);
            if (_mpv is not null) ReleasePlayer(clear: false);
            Fail("播放器未能打开视频：" + EngineTrialSession.Describe(e));
        }
    }

    private void Adopt(ServerStream stream, bool transcoded)
    {
        CancelGestures();
        CancelPreload();
        var newViewing = !ReferenceEquals(_stream?.Recorder, stream.Recorder);
        _review.Clear();
        if (!newViewing) UpdateReviewMarks();
        stream.Recorder.Looping = false;
        _stream = stream;
        _transcoded = transcoded;
        _loaded = _clockReady = _finished = _buffering = false;
        _subtitleRequest++;
        _pendingAudio = null;
        _secondLine.Hide();
        var playback = stream.Context?.Playback;
        _subtitles.BeginFile(stream.Context is { } owner
            ? (owner.ServerId, (object?)playback?.Session?.Account ?? playback?.Download?.Account,
                owner.Item.SeriesId is { Length: > 0 } series ? "series/" + series : "item/" + owner.Item.Id)
            : null, verifiedNext: VerifiedNext(stream.Context));
        CancelPreviewSeek();
        _seekBar.CancelDrag();
        _seek.Reset();
        _error.Visibility = Visibility.Collapsed;
        _title.Text = _miniTitle.Text = stream.Title;
        if (newViewing) Reset(stream);
        ShowOsd();
        _tick.Start();
        _report.Start();
        _danmaku.Clock = () => _mpv is null || !_loaded ? null : (long)(_positionS * 1000);
    }

    private EpisodeQueue? CurrentQueue => _episodes is { IsCompletedSuccessfully: true } ready ? ready.Result : _episodesSoFar;

    private bool VerifiedNext(PlayerContext? to) =>
        to is not null && _context is { } from && _engine.VerifiedNext(CurrentQueue, from.Playback, to.Playback);

    private async Task<SkipSegment?> StartupIntro(ServerStream stream)
    {
        try
        {
            if (stream.StartMs != 0 || stream.Context is not { } context) return null;
            return await _engine.StartupIntro(context.Playback);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            MpvTrace.Write($"intro: {e.GetType().Name}");
            return null;
        }
        finally
        {
            if (stream.Recorder.Startup is { } startup) startup.IntroReady = Environment.TickCount64;
        }
    }

    private void LoadMedia(MpvPlayer mpv, ServerStream stream, bool paused, long startMs)
    {
        _subtitleRequest++;
        _displayEpoch++;
        DisableMask();
        StopTranslation();
        ResetSecondLine(mpv);
        ApplyGraphic(mpv, 1, null);
        _graphicRejected = false;
        _decoderWarning = false;
        _renderer?.OnNextPresentation(null);
        MpvTrace.Write("loading");
        if (_engine.Local(SystemProxy.Key)) SystemProxy.Apply(true);
        mpv.Set("http-proxy", SystemProxy.ForPlayer(stream.Url));
        _journal.Record(PlayStep.Source, stream.Context?.Playback.Download is not null ? PlayResult.Local :
            stream.Url.IsFile ? PlayResult.Local : _transcoded && _openingMedia is null ? PlayResult.Transcode : PlayResult.Direct);
        _loadStarted = Environment.TickCount64;
        Interlocked.Increment(ref _mediaTurn);
        _startup = stream.Recorder.Startup;
        var issued = mpv.Load(stream.Url.AbsoluteUri, stream.Context?.UserAgent is { Length: > 0 } agent ? new Dictionary<string, string> { ["User-Agent"] = agent } : null,
            startMs, stream.Subtitles.Select(u => u.IsFile ? u.LocalPath : u.AbsoluteUri), paused);
        _startup?.Load(issued);
    }

    private PlayerBuffer? _bufferMode;

    private void Buffer(MpvPlayer mpv)
    {
        PlayerBuffer result;
        try
        {
            result = PlayerBuffer.Apply(_engine.Options.BufferMb, PlaybackOptions.MemoryLimitMb,
                () => PlayerBuffer.WritableDirectory(PlaybackCache.Dir), mpv.Set, mpv.Get);
        }
        catch (InvalidOperationException)
        {
            _bufferMode = null;
            _journal.Record(PlayStep.Buffer, PlayResult.Rejected);
            throw;
        }
        if (result.Failure is not null && result != _bufferMode)
        {
            AppLog.Write($"operation=playback stage=buffer outcome=fallback reason={result.Failure} requestedMb={result.Requested} limitMb={result.Limit}");
            Toast("播放缓冲调整失败，" + result.Summary);
        }
        _journal.Record(PlayStep.Buffer, result.Failure is null ? PlayResult.Ready : PlayResult.Fallback, code: result.Limit);
        _bufferMode = result;
    }

    // ---- 默认字幕 ----

    private readonly SubtitleSession _subtitles = new();
    private int _subtitleRequest;

    /// <summary>设置 → 默认字幕, until the viewer picks one. The server's own files arrive after the video's tracks, so this runs again for them.</summary>
    private void PickSubtitle()
    {
        if (!_loaded || _mpv is not { } mpv || _subtitles.PickedHere) return;
        var tracks = mpv.Tracks().Where(t => t.Type == "sub").ToList();
        var pick = SubtitlePick.Pick(tracks.Select(t => (t.Id, t.Title, t.Language, t.External)), _engine.Options.Subtitle);
        var current = mpv.Subtitles;
        var next = _subtitles.Restore(tracks, current, pick.Change ? pick.Id : current.Main);
        if (_engine.Options.Subtitle != SubtitleDefault.Off && _context?.Playback is { Offline: true, Subtitles: { Count: > 0 } saved })
        {
            // libmpv can add the two files in separate track-list notifications.
            long? Local(bool primary) => saved.FirstOrDefault(s => s.IsDefault == primary) is { } file
                ? mpv.ExternalSubtitle(new Uri(file.Url).LocalPath) : null;
            var main = Local(true);
            var second = Local(false);
            if (main.HasValue || second.HasValue) next = new(main, second);
        }
        if (current == next) return;
        if (next.Apply(() => mpv.Subtitles, mpv.Set)) StopTranslation();
        else AppLog.Write("operation=playback stage=subtitleSelection outcome=failed reason=unconfirmed");
    }

    // ---- 「还在观看吗？」 ----

    private const int StreakAsks = 3;
    private int _streak;
    private bool _goingOn;
    private Border? _still;

    /// <summary>A key or a click: somebody is there.</summary>
    private void SomebodyThere() => _streak = 0;

    /// <summary>Three episodes went by themselves: stop, and ask. Closing the question any other way leaves it paused.</summary>
    private void AskStillWatching()
    {
        if (_streak < StreakAsks || _still is not null || !_engine.Options.AskStillWatching) return;
        CancelGestures();
        if (_mpv is { } mpv) mpv.Paused = true;
        var title = PlayerUi.Text(32, bold: true);
        title.Text = "还在观看吗？";
        var message = PlayerUi.Text(20, color: PlayerUi.TextSecondary);
        message.Text = $"已经连续自动播放了 {_streak} 集";
        message.Margin = new Thickness(0, 12, 0, 32);
        _still = PlayerUi.Frost(PlayerUi.Glass(24, new Thickness(40, 36, 40, 32), new StackPanel
        {
            Children =
            {
                title, message,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { PlayerUi.Pill("退出播放", false, Close), PlayerUi.Pill("继续观看", true, () => AnswerStill(true)) },
                },
            },
        }));
        (_still.Width, _still.HorizontalAlignment, _still.VerticalAlignment) = (640, HorizontalAlignment.Center, VerticalAlignment.Center);
        _design.Children.Add(_still);
        ShowOsd();
    }

    private void AnswerStill(bool goOn)
    {
        if (_still is not { } asked) return;
        _still = null;
        _design.Children.Remove(asked);
        SomebodyThere();
        if (goOn && _mpv is { } mpv) mpv.Paused = false;
    }

    /// <summary>The window went to the notification area.</summary>
    public void PauseHidden()
    {
        CancelGestures();
        if (_mpv is { } mpv && _loaded)
        {
            mpv.Paused = true;
            Report();
        }
    }

    private void Reset(ServerStream stream)
    {
        _streak = _goingOn ? _streak + 1 : 0;
        _goingOn = false;
        if (!_goingRound) _tried.Clear();
        _goingRound = false;
        AnswerStill(false);
        ClosePanel();
        _menu.CloseAll();
        var previous = _episodes is { IsCompletedSuccessfully: true } ready &&
            _context?.Playback.Offline == stream.Context?.Playback.Offline ? ready.Result : null;
        _context = stream.Context;
        _positionS = stream.StartMs / 1000.0;
        _durationS = _cacheS = 0;
        _found = _segments = [];
        _segmentsAsked = false;
        _segmentSession?.Dispose();
        _segmentSession = _prefs.Skips.Session(_context?.Item);
        _mark = new();
        StopCountdown();
        ClearEpisodeRetry();
        ShowSkip(null);
        _sleepStopped = false;
        PlayerSleep.EndOfItem = false;
        _seekBar.Mark([]);
        if (_extrasOf is not null && !ReferenceEquals(_extrasOf, _context))
        {
            _extrasOf = null;
            _chapters = [];
            DropPreview();
        }
        _elsewhere?.Cancel();
        _elsewhere = null;
        _episodeStop?.Cancel();
        _episodeStop?.Dispose();
        _episodeStop = null;
        _episodes = null;
        _episodesSoFar = null;
        _next = _previous = _afterGap = null;
        _neighboursPending = IsEpisode;
        _nextWarm = new();
        _nextCheck = 0;
        _comments.Reset();
        _danmakuSearch++;
        _danmaku.Comments = [];
        _danmaku.ShiftMs = 0;
        ShowDanmaku(_engine.Settings.Danmaku.Enabled);
        _qualityButton.View.Visibility = _context is null ? Visibility.Collapsed : Visibility.Visible;
        _nextButton.View.Visibility = _episodesButton.View.Visibility = IsEpisode ? Visibility.Visible : Visibility.Collapsed;
        _nextButton.View.IsEnabled = false;
        if (_context is not { } context) return;
        var resolution = PlayerRules.Resolution(context.Source);
        _qualityLabel = resolution == "未知" ? "" : resolution;
        _qualityButton.Set("", _qualityLabel.Length > 0 ? $"切换资源（当前 {_qualityLabel}）" : "切换资源");
        _qualityButton.Draw();
        if (_danmakuWanted && (_engine.DanmakuReady || EngineTrialSession.HasComments(context.Playback)))
        {
            var target = VioraEngineMethods.DanmakuTarget(context.ServerId, context.Item);
            _ = LoadDanmaku(context, target, () => _engine.InitialDanmaku(context.Playback, target), announce: false);
        }
        if (IsEpisode)
        {
            _episodeStop = new();
            _episodes = _engine.PlaybackQueue(context.Playback, _episodeStop.Token, previous, q => EarlyEpisodes(context, q));
            _ = FindNeighbours(context);
        }
    }

    // The panel, preloading and auto-advance share the same account-bound choice.
    private Task<EpisodeQueue> Episodes(PlayerContext context)
    {
        if (_episodes is null || _episodes.IsFaulted)
        {
            _episodeStop ??= new();
            _episodes = _engine.PlaybackQueue(context.Playback, _episodeStop.Token, early: q => EarlyEpisodes(context, q));
        }
        return _episodes;
    }

    // This server's own episodes arrive long before a slow or offline library gives up.
    private void EarlyEpisodes(PlayerContext context, EpisodeQueue sofar) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || !ReferenceEquals(_context, context)) return;
        _episodesSoFar = sofar;
        if (_panel is PlayerEpisodesPanel panel) panel.Early(sofar);
        // Like the stable app, the next episode on this server is enough to continue:
        // credits skip and auto-play don't wait for every other library to answer.
        if (_neighboursPending && sofar.Next is { } next && next.ServerId == context.ServerId)
        {
            (_next, _previous) = (next, sofar.Previous);
            _nextButton.View.IsEnabled = true;
            _neighboursPending = false;
        }
    });

    private async Task FindNeighbours(PlayerContext context)
    {
        try
        {
            var all = await Episodes(context);
            if (_closed || !ReferenceEquals(_context, context)) return;
            (_next, _previous, _afterGap) = (all.Next, all.Previous, all.AfterGap);
            _nextButton.View.IsEnabled = _next is not null || _afterGap is not null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { MpvTrace.Write($"episodes: {e.GetType().Name}"); }
        finally { if (ReferenceEquals(_context, context)) _neighboursPending = false; }
    }

    private async Task EnsurePlayer()
    {
        if (_renderer is { } existing) { await existing.Ready; return; }
        // The page may have been added a moment ago: the picture needs its size.
        if (!IsLoaded)
        {
            var ready = new TaskCompletionSource();
            void OnLoaded(object sender, RoutedEventArgs e) => ready.TrySetResult();
            Loaded += OnLoaded;
            await ready.Task;
            Loaded -= OnLoaded;
        }
        if (_closed) return;
        if (_renderer is { } loaded) { await loaded.Ready; return; }
        var sharp = _engine.Local(SharpScale);
        var hdr = _engine.Local(MapHdr);
        _autoHdr = _engine.Local(AutoHdr);
        _superResolution = _engine.Local(SuperResolution);
        _interpolate = _engine.Local(Interpolation);
        _avoidPeople = _engine.Local(AvoidPeople);
        _refreshFailed = false;
        var hwnd = _host.Handle;
        double hz = _interpolate ? await Task.Run(() => WindowsHdr.RefreshRate(hwnd)) : 0;
        if (_closed) return;
        // Another open may have started a renderer during refresh-rate detection.
        if (_renderer is { } pending) { await pending.Ready; return; }
        _enhanced = sharp || hdr || _interpolate;
        var mpv = _mpv = new MpvPlayer("Viora", sharp, hdr);
        try
        {
            if (hz > 0)
            {
                _refreshFailed = !mpv.Interpolate(hz);
                _journal.Record(PlayStep.Interpolation, _refreshFailed ? PlayResult.Rejected : PlayResult.Selected);
            }
            var renderer = _renderer = new MpvRenderer(mpv, Math.Max(16, (int)(_video.ActualWidth * _video.CompositionScaleX)),
                Math.Max(16, (int)(_video.ActualHeight * _video.CompositionScaleY)), _enhanced);
            _blurAreas = [];
            renderer.HdrFailed += () => DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || !ReferenceEquals(renderer, _renderer)) return;
                SetOutput(renderer, false, false);
                _ = _display.UpdateAsync(0, false);
                Toast("当前设备无法输出 HDR10，已恢复 SDR", 4);
            });
            renderer.RenderFailed += hr => DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || !ReferenceEquals(renderer, _renderer)) return;
                _journal.Record(PlayStep.Display, PlayResult.Failed, code: hr);
                AppLog.Write($"operation=playback stage=render path={renderer.PathName} outcome=failed hresult=0x{hr:X8}");
                _openingMedia?.TrySetResult(false);
                _loaded = _clockReady = false;
                ReleasePlayer(clear: false);
                Fail($"视频画面输出失败（0x{hr:X8}），请重试以重新初始化显卡。");
            });
            SetSwapChain(_video, renderer.SwapChain.NativePointer);
            ResizeVideo();
            Hook(mpv);
            if (mpv.ScaleRejected || mpv.MappingRejected) ResetPicture(mpv);
            mpv.Set("hwdec", _prefs.HardwareDecoding ? "auto-safe" : "no");
            if (!SetAudioDelay(mpv, _prefs.AudioDelayMs / 1000.0)) Toast("未能应用音画同步设置");
            ApplyVolume();
            StyleSubtitles();
            await renderer.Ready;
            AppLog.Write($"operation=playback stage=render path={renderer.PathName} device={renderer.Device} outcome=ready");
        }
        catch
        {
            if (ReferenceEquals(_mpv, mpv)) ReleasePlayer(clear: false);
            throw;
        }
    }

    private static string Number(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private void Hook(MpvPlayer mpv)
    {
        void Ui(Action a)
        {
            var stream = _stream;
            var opening = _openingMedia;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && ReferenceEquals(_mpv, mpv) && ReferenceEquals(_stream, stream) &&
                    ReferenceEquals(opening, _openingMedia)) a();
            });
        }
        mpv.PositionChanged += s => { if (ReferenceEquals(_mpv, mpv)) _positionS = s; }; // read by the danmaku clock and the 250 ms tick
        mpv.PrimaryTextChanged += text => Ui(() => _ = TranslateLine(text));
        mpv.DurationChanged += s => Ui(() => { _durationS = s; _durationText.Text = PlayerRules.Clock(s); });
        mpv.CacheChanged += s => { if (ReferenceEquals(_mpv, mpv)) _cacheS = s; };
        mpv.PausedChanged += p => Ui(() => { _paused = p; ShowPlaying(); if (p) ShowOsd(); Report(); });
        // Capture on mpv's event thread, before any dispatcher delay.
        void Timed(Action<long, ulong> action)
        {
            var at = Environment.TickCount64;
            var ticket = _seek.Ticket;
            Ui(() => action(at, ticket));
        }
        mpv.SeekRejected += (ticket, code) => Ui(() =>
        {
            if (_seek.Finish(ticket)) SeekFailed(code);
        });
        mpv.PlaybackRestarted += () => Timed((at, ticket) =>
        {
            if (_openingMedia is null && _startup?.StartDelay(at) is long delay && _context is { } context)
                _engine.SampleLine(context.Playback, delay);
            _startup?.Restarted(at);
            if (_openingMedia is { } opening)
            {
                if (_candidateLoaded) opening.TrySetResult(true);
                return;
            }
            if (_seek.Finish(ticket)) _journal.Record(PlayStep.Seek, PlayResult.Confirmed, at - _seekStarted);
            _clockReady = true;
            UpdateMask();
            Report();
        });
        mpv.BufferingChanged += b => Ui(() =>
        {
            if (b && !_buffering && _clockReady && _loaded && !_paused && !_switching && !_seek.Waiting && _seek.Preview is null && _context is { } playing)
                _engine.SampleLine(playing.Playback, null);
            if (b != _buffering)
            {
                if (b) _bufferStarted = Environment.TickCount64;
                _journal.Record(PlayStep.Buffer, b ? PlayResult.Waiting : PlayResult.Recovered,
                    b ? null : Environment.TickCount64 - _bufferStarted);
            }
            _buffering = b;
            if (b) CancelPreload();
        });
        mpv.SpeedChanged += s => Ui(() =>
        {
            _rate = s;
            _rateButton.Set("", Math.Abs(s - 1) < 0.001 ? "倍速" : $"倍速 {PlayerRules.Rate(s)}x");
            _rateButton.Draw();
        });
        // Arm on the mpv thread. A busy dispatcher can miss the only frame of a paused open.
        var queue = DispatcherQueue;
        mpv.FileLoaded += () =>
        {
            var at = Environment.TickCount64;
            var timing = _startup;
            Ui(() =>
            {
                timing?.FileLoaded(at);
                if (_openingMedia is null) LoadedMedia(mpv);
                else _candidateLoaded = true;
            });
            var turn = Volatile.Read(ref _mediaTurn);
            if (!ReferenceEquals(mpv, _mpv) || _renderer is not { } renderer) return;
            renderer.OnNextPresentation(when => queue.TryEnqueue(() =>
            {
                if (_closed || turn != _mediaTurn || !ReferenceEquals(renderer, _renderer)) return;
                if (ReferenceEquals(timing, _startup)) timing?.Presented(when);
                _journal.Record(PlayStep.FirstFrame, PlayResult.Ready, when - _loadStarted);
                _journal.Record(PlayStep.Decode, mpv.Get("hwdec-current") switch
                {
                    null or "" => PlayResult.Unknown,
                    "no" => PlayResult.Software,
                    _ => PlayResult.Hardware,
                });
            }));
        };
        mpv.VideoChanged += () => Ui(VideoChanged);
        mpv.TracksChanged += () => Ui(() => { PickSubtitle(); if (_loaded) StyleSubtitles(); });
        mpv.SecondTextChanged += text => Ui(() =>
        {
            if (!_loaded || !_watchingSecond) return;
            _secondText = text;
            if (TranslationText is null) PlaceSubtitles();
        });
        mpv.EndFile += (reason, error) => Ui(() => OnEnd(reason, error));
        mpv.Finished += () => Ui(() =>
        {
            if (!_loaded || _finished || mpv.Get("eof-reached") != "yes") return;
            if (_review.Wrap(null, eof: true) is long start)
            {
                if (SubmitSeek(start / 1000d, exact: true)) mpv.Paused = false;
                return;
            }
            _finished = true;
            StopOutput();
            _ = OnFinished();
        });
        mpv.Log += message =>
        {
            MpvTrace.Write(message);
            if (message.Contains("Could not find subtitle decoder for format", StringComparison.Ordinal))
                Ui(() =>
                {
                    if (_decoderWarning) return;
                    _decoderWarning = true;
                    AppLog.Write("operation=playback stage=subtitleDecode outcome=unsupported");
                    Toast("当前播放内核无法解码这条字幕，请切换文字字幕或导入本地字幕", 5);
                });
            if (message.StartsWith("libmpv_render", StringComparison.Ordinal) &&
                (message.Contains("shader compile log (status=0)") || message.Contains("shader link log (status=0)")))
                Ui(() =>
                {
                    if (_graphicGain >= 1) { ResetPicture(mpv); return; }
                    _graphicRejected = true;
                    StyleSubtitles();
                    _menu.RefreshPanel(SubtitlePanel);
                    AppLog.Write("operation=playback stage=subtitleExposure outcome=fallback reason=shader");
                    Toast("字幕亮度调节未能生效，本次播放已恢复原样");
                });
        };
        mpv.FileLoaded += () => MpvTrace.Write("file loaded");
        mpv.EndFile += (reason, error) => MpvTrace.Write($"end file {reason} {error}");
    }

    private void LoadedMedia(MpvPlayer mpv)
    {
        _loaded = true;
        VideoChanged();
        if (!ReferenceEquals(_mpv, mpv)) return;
        UpdateMask();
        _paused = mpv.Paused;
        ShowPlaying();
        if (_subtitles.HasAudioChoice && _subtitles.AudioFor(mpv.Tracks()) is { } audio) PickAudio(audio, remember: false);
        PickSubtitle();
        StyleSubtitles();
        if (_sleepStopped) mpv.Paused = true;
        AskStillWatching();
        LoadExtras();
    }

    private void DropPreview()
    {
        _seekBar.Preview = _seekThumb.Source = null;
        _preview?.Dispose();
        _preview = null;
    }

    /// <summary>The timeline's pictures and the server's chapters, once it plays: neither may hold up the start.</summary>
    private async void LoadExtras()
    {
        if (_context is not { } context) return;
        // A new route can have the same version key while old requests are
        // still in flight. Only the context that started them can reuse them.
        if (ReferenceEquals(_extrasOf, context)) return;
        _extrasOf = context;
        bool Same() => !_closed && ReferenceEquals(context, _context);
        async Task Pictures()
        {
            if (PlayerPreview.UnderPressure() || context.Previews is null || await context.Previews() is not { } found) return;
            if (!Same() || PlayerPreview.UnderPressure()) { found.Dispose(); return; }
            DropPreview();
            _seekBar.Preview = _seekThumb.Source = _preview = new PlayerPreview(found);
            MpvTrace.Write("previews: ready");
        }
        async Task Names()
        {
            if (context.Chapters is null) return;
            var found = await context.Chapters();
            if (Same()) _chapters = found.Select(c => (c.StartMs / 1000.0, c.Name)).ToList();
        }
        foreach (var part in new[] { Pictures(), Names() })
        {
            try { await part; }
            catch (Exception e) when (e is not OutOfMemoryException) { MpvTrace.Write($"extras: {e.GetType().Name}"); }
        }
    }

    private void OnEnd(int reason, int error)
    {
        if (reason != MpvNative.EndFileError) return;
        _journal.Record(PlayStep.Source, PlayResult.Failed, Environment.TickCount64 - _loadStarted, error);
        if (_openingMedia is { } opening) { opening.TrySetResult(false); return; }
        if (_switching) { _deferredError = error; return; }
        HandleSourceError(error);
    }

    private void HandleSourceError(int error)
    {
        StopOutput();
        var message = "这个片源播放失败：" + MpvNative.Error(error);
        if (_context is not { Reopen: not null } context) { Fail(message); return; }
        _loaded = false;
        if (RateLimited(context)) return;
        // mpv format/codec errors won't improve by changing a network route.
        if (error is -17 or -18 or -19)
        {
            if (!TryTranscode()) _ = Another(message);
        }
        else _ = RecoverRoute(context, message);
    }

    private bool RateLimited(PlayerContext context)
    {
        var seconds = context.Playback.Session?.RetrySeconds(context.Playback.Url, _transcoded) ?? 0;
        if (seconds == 0) return false;
        _journal.Record(PlayStep.Source, PlayResult.Limited);
        AppLog.Write($"operation=playback stage=relay outcome=rateLimited retrySeconds={seconds}");
        Fail($"片源请求受限，请在 {seconds} 秒后重试，也可以改选其他片源。");
        return true;
    }

    private async Task RecoverRoute(PlayerContext context, string message)
    {
        var key = context.VersionKey;
        var current = context.Playback.Session?.LineId;
        if (current is not null) _tried.Add($"line/{key}/{current}");
        var lines = _engine.Record(context.ServerId)?.Lines ?? [];
        var alternatives = lines.Where(l => l.Id != current).OrderBy(l => l.LatencyMs ?? int.MaxValue)
            .Select(l => (string?)l.Id).Prepend(null);
        foreach (var id in alternatives)
        {
            if (!_tried.Add(id is null ? $"refresh/{key}" : $"line/{key}/{id}")) continue;
            Toast(id is null ? "正在刷新当前版本的播放地址…" : "正在尝试同一服务器的备用线路…", 4);
            _goingRound = true;
            var route = id ?? (context.Playback.Session?.Route is not null ? current : null);
            var missing = false;
            var opened = await HandOver(() => context.Reopen!(route), sameTitle: true, quiet: true,
                unavailable: () => missing = true);
            _goingRound = false;
            if (opened || _closed || _switching || !ReferenceEquals(context, _context)) return;
            if (missing && id is null)
            {
                if (context.Playback.Session?.ExplicitVersion == true) Fail("所选版本已不可用，请在片源面板重新选择");
                else await Another("当前版本已下架，没有找到兼容的片源。", skipCurrentItem: true);
                return;
            }
        }
        if (!TryTranscode()) await Another(message);
    }

    private void Fail(string message)
    {
        _journal.Record(PlayStep.Open, PlayResult.Failed);
        ClearEpisodeRetry();
        // The mini overlay owns the whole hit area, including the retry and back buttons.
        LeaveMini();
        StopOutput();
        _errorText.Text = message;
        _error.Visibility = Visibility.Visible;
        ShowOsd();
    }

    private void Retry()
    {
        if (_switching || _stream is not { } stream) return;
        if (_retryEpisode is { } episode) { _ = GoTo(episode); return; }
        if (_context is { } context && RateLimited(context)) return;
        _tried.Clear();
        _error.Visibility = Visibility.Collapsed;
        var at = _finished ? 0 : RecoveryPosition(stream);
        _loaded = false;
        _ = HandOver(() => stream.Replay(at), notice: "正在重新加载…");
    }

    /// <summary>The original can't be played here: once, ask the server to transcode and go on from the same spot.</summary>
    private bool TryTranscode()
    {
        if (_switching || _stream is not { Transcode: { } transcode } stream || _transcoded) return false;
        if (_context is { } context && !_tried.Add("transcode/" + context.VersionKey)) return false;
        var at = RecoveryPosition(stream);
        _loaded = false;
        Toast("这个片源放不了，正在改用服务器转码…", 5);
        _ = Switch();
        return true;

        async Task Switch()
        {
            Uri? url = null;
            try { url = await transcode(at); }
            catch (Exception e) when (e is not OutOfMemoryException) { MpvTrace.Write($"transcode: {e.GetType().Name}"); }
            if (_closed || _switching || !ReferenceEquals(_stream, stream)) return;
            if (url is null) await Another("这个片源放不了，服务器也没法转码。");
            else Open(stream with { Url = url, StartMs = at }, transcoded: true);
        }
    }

    private const int OthersSeconds = 15;
    /// <summary>The versions of this title that would not open, so that two of them don't take turns.</summary>
    private readonly HashSet<string> _tried = [];
    private bool _goingRound;

    private IReadOnlyList<PlayerSource> KnownSources(PlayerContext context)
    {
        var listed = context.Listed?.Invoke(context.VersionKey) ?? [];
        var selected = listed.FirstOrDefault(s => s.VersionKey == context.VersionKey);
        if (selected is null || !_engine.SourceAllowed(selected, context.ServerId)) return context.Sources;
        return context.Sources.Concat(listed.Where(o => selected.SharesTimeline(o) && _engine.SourceAllowed(o, context.ServerId)))
            .DistinctBy(o => o.VersionKey).ToArray();
    }

    // Try known versions before starting network work. One shared deadline for
    // new arrivals, never another full timeout for each slow server.
    private async Task Another(string message, bool skipCurrentItem = false)
    {
        if (_stream is not { } stream || _context is not { } context) { Fail(message); return; }
        if (context.Playback.Session is { ExplicitVersion: true })
        {
            Fail(message + " 已保留手选版本，可在片源面板改选。");
            return;
        }
        _tried.Add(context.VersionKey);
        var at = RecoveryPosition(stream);
        var deadline = Environment.TickCount64 + OthersSeconds * 1000;
        Toast("当前版本无法播放，正在尝试其他版本…", 5);
        while (!_closed && !_switching && ReferenceEquals(_stream, stream))
        {
            var options = KnownSources(context).Concat(_elsewhere?.Current.Options ?? [])
                .Where(o => !_tried.Contains(o.VersionKey) && _engine.SourceAllowed(o, context.ServerId)
                    && (!skipCurrentItem || o.ServerId != context.ServerId || o.Item.Id != context.Item.Id)
                    && VioraEngineMethods.CompatibleResume(at, Runtime(context), o.RuntimeMs))
                .DistinctBy(o => o.VersionKey).ToList();
            var next = _engine.Ranked(options, context.ServerId)
                .OrderByDescending(o => o.ServerId == context.ServerId).FirstOrDefault();
            if (next is null)
            {
                if (_elsewhere is null) { _elsewhere = new(_engine, context.Playback); continue; }
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0 || _elsewhere.Finished)
                {
                    Fail(message + (_elsewhere.Current.Missed.Length > 0 ? " 部分服务器未响应，可在片源面板重试。" : ""));
                    return;
                }
                try { await _elsewhere.Changed.WaitAsync(TimeSpan.FromMilliseconds(remaining)); }
                catch (TimeoutException) { }
                continue;
            }
            _tried.Add(next.VersionKey);
            _goingRound = true;
            var opened = await HandOver(() => context.PrepareSource(next), sameTitle: true, quiet: true);
            _goingRound = false;
            if (opened) return;
        }
    }

    /// <summary>The last frame: stop for the sleep timer, else on to the next episode, else back to where the title was opened.</summary>
    private async Task OnFinished()
    {
        if (_stream is null) return;
        var context = _context;
        StopCountdown();
        ClearEpisodeRetry();
        StopReporting(ended: true);
        if (_switching) return;
        bool Sleeping()
        {
            if (!PlayerSleep.EndOfItem && !_sleepStopped) return false;
            if (PlayerSleep.EndOfItem) Toast("睡眠定时：本集已播完，已停止播放", 5);
            PlayerSleep.Clear();
            return true;
        }
        if (Sleeping()) return;
        // The next episode may already be known from this server's own list.
        if (context is not null && IsEpisode && _next is null) await FindNeighbours(context);
        if (_closed || _switching || !_finished || !ReferenceEquals(_context, context) || Sleeping()) return;
        if (_next is { } next) { _goingOn = true; await GoTo(next); }
        else if (_afterGap is not null) ConfirmGap();
        else if (_episodes is { IsCompletedSuccessfully: true, Result.Incomplete: true })
        {
            ShowOsd();
            Toast("分集列表未加载完整，请打开选集重试", 5);
        }
        else Close();
    }

    private long? Runtime(PlayerContext context) => _durationS > 0 ? (long)(_durationS * 1000)
        : context.Source.RuntimeMs is > 0 ? context.Source.RuntimeMs : context.Item.RuntimeMs;

    private sealed record EpisodeFailure(string Code, string Reason);

    // Keep playing and reporting throughout resolution. Once mpv must replace
    // the file, retain the old relay and recorder until the new clock starts.
    private async Task<bool> HandOver(Func<Task<ServerStream?>> prepare, bool sameTitle = false, bool quiet = false,
        string? notice = null, Action<EpisodeFailure>? episodeFailed = null, Action? unavailable = null)
    {
        if (_closed || _switching || _stream is not { } old) return false;
        _switching = true;
        CancelGestures();
        CancelPreviewSeek();
        ClosePanel();
        StopCountdown();
        CancelPreload();
        if (!quiet) Toast(notice ?? (sameTitle ? "正在切换片源…" : "正在打开视频…"), 5);
        ServerStream? candidate = null;
        var started = Environment.TickCount64;
        _journal.Record(PlayStep.Switch, PlayResult.Start);
        var paused = false;
        var at = 0L;
        var previousDuration = 0L;
        bool Live() => _loaded && !_finished && !_deferredError.HasValue && !old.Recorder.Closed;
        try
        {
            candidate = await prepare();
            if (_closed || !ReferenceEquals(_stream, old)) return false;
            if (candidate is null)
            {
                _journal.Record(PlayStep.Switch, PlayResult.Unavailable, Environment.TickCount64 - started);
                episodeFailed?.Invoke(new("noStream", "服务器没有返回这一集的播放地址"));
                return false;
            }
            if (_goingRound && candidate.Context?.Playback.Session is { } fallback)
            {
                fallback.RememberChoice = false;
                fallback.ExplicitVersion = _context?.Playback.Session?.ExplicitVersion == true;
            }
            at = RecoveryPosition(old);
            var restart = false;
            var differs = false;
            if (sameTitle && _context is { } from && candidate.Context is { } to)
            {
                var runtime = to.Source.RuntimeMs is > 0 ? to.Source.RuntimeMs : to.Item.RuntimeMs;
                differs = !VioraEngineMethods.CompatibleResume(at, Runtime(from), runtime);
                if (differs && quiet)
                {
                    _journal.Record(PlayStep.Switch, PlayResult.Incompatible, Environment.TickCount64 - started);
                    return false;
                }
                // A version picked by hand keeps the current time even when its length
                // differs; only a position past its end has nowhere to go.
                restart = differs && !PlayerRules.FitsIn(at, runtime);
                candidate = candidate with { StartMs = restart ? 0 : at };
            }

            if (_mpv is not { } mpv || episodeFailed is null && !Live())
            {
                // Replays and source changes keep automatic decoder fallback.
                _journal.Record(PlayStep.Switch, PlayResult.Selected, Environment.TickCount64 - started);
                candidate.Activate?.Invoke();
                Open(candidate);
                candidate = null;
                return true;
            }

            var skipped = await StartupIntro(candidate);
            if (_closed || !ReferenceEquals(_stream, old) || !ReferenceEquals(_mpv, mpv)) return false;
            // A rejected budget must leave the current file, clock and recorder intact.
            Buffer(mpv);
            var start = skipped?.EndMs ?? candidate.StartMs;
            paused = mpv.Paused;
            previousDuration = (long)(_durationS * 1000);
            Report();
            _loaded = _clockReady = false;
            _candidateLoaded = false;
            _openingMedia = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (sameTitle) candidate.Recorder.Startup = null; // Already timed by stage=switch.
            LoadMedia(mpv, candidate, sameTitle && paused, start);
            if (!await _openingMedia.Task.WaitAsync(TimeSpan.FromSeconds(30)))
                throw new FormException("新片源无法播放");
            if (_closed || !ReferenceEquals(_stream, old)) return false;
            candidate.Activate?.Invoke();
            _openingMedia = null;
            if (!old.Recorder.Closed) _ = old.Recorder.Stop(at, ended: false, durationMs: previousDuration);
            var active = candidate;
            candidate = null;
            Adopt(active, transcoded: false);
            _segmentSession?.Start(start, skipped);
            _positionS = mpv.GetDouble("time-pos") ?? active.StartMs / 1000.0;
            _durationS = mpv.GetDouble("duration") ?? 0;
            _durationText.Text = PlayerRules.Clock(_durationS);
            LoadedMedia(mpv);
            _clockReady = true;
            UpdateMask();
            Report();
            _journal.Record(PlayStep.Switch, PlayResult.Confirmed, Environment.TickCount64 - started);
            AppLog.Write($"operation=playback stage=switch outcome=ok elapsedMs={Environment.TickCount64 - started} restart={restart} lengthDiffers={differs}");
            if (sameTitle && active.Context is { } context)
                Toast(restart ? "当前进度超出此版本时长，已从头播放"
                    : differs ? $"已切换到 {PlayerRules.Resolution(context.Source)} · {_engine.ServerName(context.ServerId)}，版本时长不同，进度可能略有偏差"
                    : $"已切换到 {PlayerRules.Resolution(context.Source)} · {_engine.ServerName(context.ServerId)}");
            else _toast.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (_closed || !ReferenceEquals(_stream, old)) return false;
            var loading = _openingMedia is not null;
            _journal.Record(PlayStep.Switch, e is TimeoutException ? PlayResult.Timeout :
                e is VersionUnavailable ? PlayResult.Unavailable : PlayResult.Failed, Environment.TickCount64 - started, e.HResult);
            if (!loading && Live()) _journal.Record(PlayStep.Source, PlayResult.KeptOriginal);
            if (e is VersionUnavailable) unavailable?.Invoke();
            if (loading && episodeFailed is not null && candidate is { } next)
            {
                // The viewer is moving on: never fall back to the old episode's credits. Open the
                // episode the ordinary way so transcoding and the other versions still get a turn.
                AppLog.Write($"operation=playback stage=nextEpisode outcome=reopen elapsedMs={Environment.TickCount64 - started} errorCode={e.GetType().Name}");
                _openingMedia = null;
                if (!old.Recorder.Closed) _ = old.Recorder.Stop(at, ended: false, durationMs: previousDuration);
                candidate = null;
                next.Activate?.Invoke();
                Open(next);
                return true;
            }
            if (episodeFailed is null)
                AppLog.Write($"operation=playback stage=switch outcome=failed rollback={loading} elapsedMs={Environment.TickCount64 - started} errorCode={e.GetType().Name}");
            if (loading)
            {
                _openingMedia = null;
                _journal.Record(PlayStep.Retry, PlayResult.Restoring);
                Open(old with { StartMs = at }, _transcoded, paused);
                Toast("切换失败，正在恢复原视频", 4);
            }
            if (episodeFailed is not null) episodeFailed(new("prepare", EngineTrialSession.Describe(e)));
            else if (!loading && !quiet && !_deferredError.HasValue)
            {
                if (Live()) Toast(e is VersionUnavailable ? "所选版本已不可用，继续播放原视频" : "切换失败，继续播放原视频", 4);
                else Fail(EngineTrialSession.Describe(e));
            }
            return false;
        }
        finally
        {
            candidate?.Recorder.Dispose();
            _openingMedia = null;
            _switching = false;
            if (_deferredError is { } error)
            {
                _deferredError = null;
                if (!_closed && ReferenceEquals(_stream, old)) HandleSourceError(error);
            }
        }
    }

    private void ConfirmGap()
    {
        OpenEpisodes();
        Toast("集号不连续或存在冲突，请手动选择下一集", 5);
    }

    private async Task GoTo(QueueEpisode episode)
    {
        if (_closed || _switching || _context is not { } context) return;
        if (_retryEpisode is not null) _error.Visibility = Visibility.Collapsed;
        ClearEpisodeRetry();
        var local = context.Playback.Offline;
        EpisodeFailure? failure = null;
        var copies = CurrentQueue?.CopiesFor(episode) ?? [episode];
        async Task<ServerStream?> Prepare()
        {
            for (int index = 0; index < copies.Length; index++)
            {
                if (_closed || !ReferenceEquals(context, _context)) return null;
                var copy = copies[index];
                try
                {
                    var stream = await context.PrepareEpisode(copy);
                    if (stream is null) continue;
                    if (index > 0 && stream.Context?.Playback.Session is { } alternate) alternate.RememberChoice = false;
                    return stream;
                }
                catch (Exception e) when (index + 1 < copies.Length && e is not (OperationCanceledException or OutOfMemoryException))
                {
                    AppLog.Write($"operation=playback stage=nextEpisode outcome=tryCopy attempt={index + 1} errorCode={e.GetType().Name}");
                }
            }
            return null;
        }
        var opened = await HandOver(Prepare, quiet: local,
            notice: PlayerRules.Switching(episode.Item, context.Item), episodeFailed: local ? null : error => failure = error);
        if (opened || _closed || _switching || !ReferenceEquals(context, _context)) return;
        if (local && _finished) Close();
        else if (failure is not null) NextEpisodeFailed(episode, failure);
    }

    private void NextEpisodeFailed(QueueEpisode episode, EpisodeFailure failure)
    {
        _goingOn = false;
        AppLog.Write($"operation=playback stage=nextEpisode outcome=failed finished={_finished} reason={failure.Code}");
        var label = PlayerRules.EpisodeShort(episode.Item, _context?.Item) + "打不开";
        var message = $"{label}：{failure.Reason}";
        _toast.Visibility = Visibility.Collapsed;
        ShowSkip(null);
        if (_finished || !_loaded || _error.Visibility == Visibility.Visible)
        {
            Fail(message);
            _retryEpisode = episode;
            return;
        }
        _retryEpisode = episode;
        _skipHost.Children.Add(SkipPill(label + " · 重试", PlayerIcons.Refresh, null, Retry));
        PlaceRightOverlays();
        Toast(message, 6);
    }

    private void ClearEpisodeRetry()
    {
        if (_retryEpisode is null) return;
        _retryEpisode = null;
        _skipHost.Children.Clear();
        PlaceRightOverlays();
    }

    private void PlayNeighbour(int step)
    {
        if ((step > 0 ? _next : _previous) is { } episode) _ = GoTo(episode);
        else if (step > 0 && _afterGap is not null) ConfirmGap();
        else if (IsEpisode) Toast(step > 0 ? "已经是最后一集" : "已经是第一集");
    }

    // ---- the picture ----

    private static readonly Guid SwapChainPanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325");

    /// <summary>ISwapChainPanelNative::SetSwapChain on the WinUI panel.</summary>
    private static unsafe void SetSwapChain(SwapChainPanel panel, IntPtr swapChain)
    {
        var unknown = ((WinRT.IWinRTObject)panel).NativeObject.ThisPtr;
        var iid = SwapChainPanelNative;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out var native));
        try
        {
            var vtable = *(IntPtr**)native;
            var set = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
            Marshal.ThrowExceptionForHR(set(native, swapChain));
        }
        finally
        {
            Marshal.Release(native);
        }
    }

    private IReadOnlyList<MpvBlur.Area> _blurAreas = [];

    /// <summary>Tells the renderer where the frosted surfaces are, in swap chain pixels, when that changed.</summary>
    private void UpdateBlur()
    {
        if (_renderer is not { } renderer || _closed) return;
        var areas = new List<MpvBlur.Area>();
        if (_video.ActualWidth >= 1 && !_mini)
        {
            double sx = _video.CompositionScaleX, sy = _video.CompositionScaleY;
            foreach (var glass in PlayerUi.Frosted)
            {
                if (glass.ActualWidth < 1 || glass.ActualHeight < 1 || !Shows(glass)) continue;
                var at = glass.TransformToVisual(_video).TransformBounds(new Rect(0, 0, glass.ActualWidth, glass.ActualHeight));
                var scale = at.Width / glass.ActualWidth;
                areas.Add(new MpvBlur.Area((int)Math.Round(at.X * sx), (int)Math.Round(at.Y * sy),
                    (int)Math.Round(at.Width * sx), (int)Math.Round(at.Height * sy), (int)Math.Round(glass.CornerRadius.TopLeft * scale * sx)));
            }
        }
        if (areas.SequenceEqual(_blurAreas)) return;
        _blurAreas = areas;
        renderer.Blur(areas);

        // Shown on this page: it and every parent up to the page are visible.
        bool Shows(FrameworkElement element)
        {
            for (DependencyObject? at = element; at is not null; at = VisualTreeHelper.GetParent(at))
            {
                if (ReferenceEquals(at, this)) return true;
                if (at is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: < 0.01 }) return false;
            }
            return false;
        }
    }

    private void ResizeVideo()
    {
        if (_renderer is null || _video.ActualWidth < 1 || _video.ActualHeight < 1) return;
        _renderer.Resize((int)Math.Round(_video.ActualWidth * _video.CompositionScaleX),
            (int)Math.Round(_video.ActualHeight * _video.CompositionScaleY), _video.CompositionScaleX, _video.CompositionScaleY);
    }

    private CancellationTokenSource? _preloading;
    private EpisodeWarmup _nextWarm = new();
    private long _preloadAfter, _nextCheck;

    private void CancelPreload()
    {
        _preloading?.Cancel();
        _preloadAfter = Environment.TickCount64 + 5000;
    }

    // Metadata can still refresh while the byte reader is busy or backing off.
    private async void PreloadNext()
    {
        var now = Environment.TickCount64;
        if (!_loaded || _buffering || _switching || _finished || _paused || _review.Active || _nextWarm.Local ||
            now < _preloadAfter || _durationS <= 0 || _context is not { } context || _next is not { } next) return;
        var credits = _segments.FirstOrDefault(s => s.Kind == SegmentType.Credits)?.StartMs / 1000.0;
        var state = _nextWarm;
        var (warm, need) = PlayerRules.NextPreload(_positionS, _durationS, credits,
            !state.Due(now) || _preloading is not null, now >= _nextCheck, _rate);
        if ((!warm && need == 0) || !_engine.Options.Preload) return;
        if (need > 0) _nextCheck = now + 15_000;
        using var stop = warm ? new CancellationTokenSource() : null;
        if (stop is not null) _preloading = stop;
        var result = PreloadResult.Failed;
        try
        {
            if (!_engine.EpisodeAllowed(next, context.ServerId)) return;
            result = await _engine.NextSources(next.ServerId, next.Item, need, warm, stop?.Token ?? default, context.Source);
        }
        catch (OperationCanceledException) when (stop?.IsCancellationRequested == true) { }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Write($"operation=preload stage=prepare outcome=failed errorCode={e.GetType().Name}");
        }
        finally
        {
            if (stop is not null && ReferenceEquals(_preloading, stop))
            {
                _preloading = null;
                if (!stop.IsCancellationRequested && ReferenceEquals(context, _context) && ReferenceEquals(next, _next))
                    state.Finish(result, Environment.TickCount64);
            }
        }
    }

    // ---- four times a second: times, status, auto-hide, 片头片尾, sleep ----

    private void Tick()
    {
        var now = DateTime.UtcNow;
        if (_boost.Active && !Down(_boostKey)) ReleaseBoost();
        // libmpv can disarm a native wrap after a frame step past B. Only
        // intervene on a confirmed overrun, never while the decoder is seeking.
        if (_review.B is long end && !_paused && !_switching && _seek.Preview is null &&
            _positionS > end / 1000d + .25 && _review.Wrap(ActualPosition(), eof: false) is long start)
            SubmitSeek(start / 1000d, exact: true);
        CheckAudioSelection();
        if (_loaded && _subtitleHdr != OutputIsHdr)
        {
            StyleSubtitles();
            _menu.RefreshPanel(SubtitlePanel);
        }
        if (_loaded && _seek.NeedsClockCheck(Environment.TickCount64) && _mpv is { } player &&
            player.Get("seeking") == "no" && player.GetDouble("time-pos") is >= 0)
        {
            _journal.Record(PlayStep.Seek, PlayResult.Recovered, Environment.TickCount64 - _seekStarted);
            AppLog.Write("operation=playback stage=seek outcome=clockRestoredWithoutRestart");
            _seek.Reset();
            UpdateMask();
        }
        var waiting = _error.Visibility == Visibility.Collapsed && (_buffering || !_loaded);
        _ring.IsActive = waiting;
        _ring.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        if (_osdShown || _mini) ShowTimes();
        if (now >= _slowTick)
        {
            if (_preview is not null && PlayerPreview.UnderPressure()) DropPreview();
            ObserveMonitor();
            CheckDisplay();
            PreloadNext();
            _slowTick = now.AddSeconds(1);
            _clock.Text = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (_osdShown) ShowDownload(_loaded ? _mpv?.GetDouble("cache-speed") : null, _cacheS - _positionS);
            if (_info.Visibility == Visibility.Visible) ShowInfo();
        }
        if (PlayerSleep.Due) Sleep();
        // Paused, a panel, a menu or the pointer on the controls keep them on screen.
        if (_osdShown && now >= _osdUntil && _loaded && !_paused && _panel is null && !_menu.IsOpen && !_hoverControls && !BarFocused) HideOsd();
        WatchSegments();
    }

    private void ShowTimes()
    {
        var at = _seek.Preview ?? _positionS;
        _positionText.Text = PlayerRules.Clock(at);
        _seekBar.Show(at, _durationS, _cacheS);
        ShowMiniProgress();
    }

    private void ShowPlaying()
    {
        _playButton.Set(_paused ? PlayerIcons.PlayArrow : PlayerIcons.Pause, _paused ? "播放" : "暂停");
        ShowMiniPlaying();
    }

    /// <summary>Shown for five more seconds.</summary>
    private void KeepOsd() => _osdUntil = DateTime.UtcNow.AddSeconds(OsdSeconds);

    private void ShowOsd()
    {
        // While a slider is open the controls stay away, so the picture can be seen.
        if (_adjuster is not null) return;
        KeepOsd();
        ShowPointer(true);
        if (_osdShown) return;
        _osdShown = true;
        _osd.Opacity = 1;
        _osd.IsHitTestVisible = true;
        ShowTimes();
        AfterOsd();
    }

    private void HideOsd()
    {
        ShowPointer(false);
        if (!_osdShown) return;
        _osdShown = _hoverControls = false;
        ShowVolumePop(false);
        _osd.Opacity = 0;
        _osd.IsHitTestVisible = false;
        AfterOsd();
    }

    private void AfterOsd()
    {
        _host.Frame(_osdShown || _mini, _mini);
        PlaceSubtitles();
        PlaceRightOverlays();
    }

    // ---- 片头 / 片尾 ----

    private void WatchSegments()
    {
        if (_durationS <= 0 || _switching || _finished || _review.A.HasValue || _segmentSession is not { } session ||
            _seek.Preview is not null || _countdown is not null || _error.Visibility == Visibility.Visible ||
            ActualPosition() is not long actual) { ShowSkip(null); return; }
        if (!_segmentsAsked && _context is { } context)
        {
            _segmentsAsked = true;
            try { _mark = _engine.Mark(context.ServerId, context.Item); }
            catch (EngineException e) { MpvTrace.Write($"marks: {e.GetType().Name}"); }
            MergeSegments();
            _ = Ask(context);
        }
        var step = session.Poll(actual, (long)(_durationS * 1000), !_paused && !_buffering,
            Environment.TickCount64, _neighboursPending ? null : _next is not null);
        if (step.SeekMs is long target) SeekChecked(target);
        if (_retryEpisode is not null) return;
        var action = step.Action;
        if (action is { Automatic: true })
        {
            if (action.NextEpisode)
            {
                session.Activate(action, Environment.TickCount64);
                if (!PlayerSleep.EndOfItem && !_sleepStopped) StartCountdown();
            }
            else if (DoSkip(action))
                Toast($"已为您跳过{PlayerRules.SegmentName(action.Segment.Kind)}，如需调整请到「设置 → 片头片尾」");
            action = null;
        }
        ShowSkip(action);

        async Task Ask(PlayerContext context)
        {
            try
            {
                var found = await context.Segments((long)(_durationS * 1000));
                MpvTrace.Write($"segments: {found.Length}");
                if (_closed || !ReferenceEquals(_context, context)) return;
                _found = found;
                MergeSegments();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { MpvTrace.Write($"segments: {e.GetType().Name}"); }
        }
    }

    private void MergeSegments()
    {
        _segments = _mark.Over(_found, (long)(_durationS * 1000));
        _segmentSession?.SetSegments(_segments.ToArray());
        UpdateReviewMarks();
    }

    private bool DoSkip(SkipAction action)
    {
        _segmentSession?.Activate(action, Environment.TickCount64);
        ShowSkip(null);
        if (!action.NextEpisode) return SeekChecked(action.Segment.EndMs);
        PlayNeighbour(1);
        return true;
    }

    private bool SeekChecked(long targetMs) => SubmitSeek(targetMs / 1000.0);

    private bool SubmitSeek(double seconds, bool exact = false)
    {
        CancelPreviewSeek();
        if (_review.Outside(seconds) && !ClearReview()) return false;
        try
        {
            var issued = Environment.TickCount64;
            if (_mpv is { } player && _seek.Submit(seconds, issued, exact ? player.SeekExact : player.Seek))
            {
                _seekStarted = issued;
                _journal.Record(PlayStep.Seek, PlayResult.Start);
                PauseMask();
                return true;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { AppLog.Fault("Player.Seek", e); }
        SeekFailed(null);
        return false;
    }

    private void SeekFailed(int? code)
    {
        if (_review.Active && _mpv is { } player) player.Paused = true;
        AppLog.Write($"operation=playback stage=seek outcome=rejected errorCode={code?.ToString() ?? "submit"}");
        _journal.Record(PlayStep.Seek, PlayResult.Rejected, code.HasValue ? Environment.TickCount64 - _seekStarted : 0, code);
        _segmentSession?.SeekFailed();
        UpdateMask();
        ShowTimes();
        Toast("跳转失败，已保留当前播放位置");
    }

    private void ShowSkip(SkipAction? action)
    {
        if (_countdown is not null) return;
        if (action?.Segment != _skip?.Segment || action?.NextEpisode != _skip?.NextEpisode || (action is null) != (_skip is null))
        {
            _skip = action;
            _skipSince = DateTime.UtcNow;
            _skipHost.Children.Clear();
            if (action is not null)
                _skipHost.Children.Add(SkipPill(action.NextEpisode ? "下一集" : "跳过" + PlayerRules.SegmentName(action.Segment.Kind),
                    action.NextEpisode ? PlayerIcons.SkipNext : PlayerIcons.FastForward, null, () => DoSkip(action)));
        }
        PlaceRightOverlays();
    }

    /// <summary>The 「跳过」 pill leaves the picture after three seconds and comes back with the controls.</summary>
    private bool SkipShown => _countdown is not null || _retryEpisode is not null && _error.Visibility == Visibility.Collapsed ||
        _skip is not null && (_osdShown || (DateTime.UtcNow - _skipSince).TotalSeconds < SkipButtonSeconds);

    private void PlaceRightOverlays()
    {
        var show = SkipShown && !_mini && _adjuster is null && _panel is not PlayerSourcesPanel;
        _skipHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var bar = _osdShown ? _bar.ActualHeight + _bar.Margin.Bottom + 16 : 0;
        var bottom = !_osdShown ? 110 : Math.Max(bar, _panel is null ? 250 : 420);
        if (_skipHost.Margin.Bottom != bottom) _skipHost.Margin = new Thickness(0, 0, PlayerUi.SafeH, bottom);
        var inset = show ? bottom + _skipHost.ActualHeight + 16 : Math.Max(PlayerUi.SafeV, bar);
        if (_info.Margin.Bottom != inset) _info.Margin = new Thickness(0, 150, PlayerUi.SafeH, inset);
    }

    private static Button SkipPill(string text, string icon, FrameworkElement? before, Action click)
    {
        var label = PlayerUi.Text(26, bold: true, color: PlayerUi.Ink);
        label.Text = text;
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (before is not null) { before.Margin = new Thickness(0, 0, 6, 0); line.Children.Add(before); }
        line.Children.Add(label);
        line.Children.Add(PlayerIcons.Create(icon, 30, PlayerUi.Brush(PlayerUi.Ink)));
        if (before is null)
        {
            var enter = PlayerUi.Text(16, bold: true, color: 0x990B0C10);
            enter.Text = "Enter";
            line.Children.Add(new Border
            {
                BorderBrush = PlayerUi.Brush(0x590B0C10), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0), Child = enter, VerticalAlignment = VerticalAlignment.Center,
            });
        }
        var button = new Button
        {
            Content = line, IsTabStop = false, AllowFocusOnInteraction = false, CornerRadius = new CornerRadius(33), BorderThickness = new Thickness(0),
            Padding = before is null ? new Thickness(30, 16, 22, 16) : new Thickness(18, 12, 24, 12),
        };
        PlayerUi.Background(button, 0xFFFFFFFF, 0xFFFFFFFF);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    // ---- 「下一集」 after three seconds ----

    private void StartCountdown()
    {
        if (_next is null || _countdown is not null || _review.Active) return;
        _skip = null;
        _countdown = CountdownSeconds;
        ShowCountdown();
        _countdownTimer.Start();
    }

    private void Countdown()
    {
        if (_countdown is not { } left) { _countdownTimer.Stop(); return; }
        if (left > 1)
        {
            _countdown = left - 1;
            ShowCountdown();
            return;
        }
        StopCountdown();
        _goingOn = _next is not null;
        PlayNeighbour(1);
    }

    private void ShowCountdown()
    {
        var number = PlayerUi.Text(18, bold: true, color: PlayerUi.Ink, tabular: true);
        number.Text = $"{_countdown}";
        number.HorizontalAlignment = HorizontalAlignment.Center;
        var ring = new Grid { Width = 34, Height = 34 };
        ring.Children.Add(new ProgressRing
        {
            Width = 34, Height = 34, MinWidth = 0, MinHeight = 0, IsIndeterminate = false, Maximum = CountdownSeconds, Value = _countdown ?? 0,
            Foreground = PlayerUi.Brush(PlayerUi.Ink), Background = PlayerUi.Brush(0x260B0C10),
        });
        ring.Children.Add(number);
        _skipHost.Children.Clear();
        _skipHost.Children.Add(SkipPill("下一集", PlayerIcons.SkipNext, ring, () => { StopCountdown(); PlayNeighbour(1); }));
        PlaceRightOverlays();
    }

    private void StopCountdown()
    {
        _countdownTimer.Stop();
        if (_countdown is null) return;
        _countdown = null;
        _skipHost.Children.Clear();
        PlaceRightOverlays();
    }

    // ---- 弹幕 ----

    private async Task LoadDanmaku(PlayerContext context, DanmakuTarget target, Func<Task<DanmakuReport?>> load,
        bool announce, Action<long>? remember = null)
    {
        bool Current() => !_closed && ReferenceEquals(context, _context);
        if (!Current()) return;
        _danmakuSearch++;
        var started = Environment.TickCount64;
        var result = await _comments.Run(load, download: remember is not null);
        if (result == DanmakuResult.Superseded || !Current()) return;
        _journal.Record(PlayStep.Danmaku, result == DanmakuResult.Applied ? PlayResult.Ready :
            _comments.Failure != null || _comments.RetryKeys.Length != 0 ? PlayResult.Failed : PlayResult.Unavailable,
            Environment.TickCount64 - started, _comments.Failure?.HResult);
        if (result == DanmakuResult.Applied && _comments.Track is { } track)
        {
            _danmaku.Comments = track.Comments;
            if (announce) ShowDanmaku(true);
            try
            {
                _danmaku.ShiftMs = _engine.DanmakuShiftOf(target);
                remember?.Invoke(_danmaku.ShiftMs);
                if (announce) Toast($"已加载弹幕：{track.Comments.Length} 条");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                AppLog.Write($"operation=danmaku stage=preferences outcome=failed errorCode={e.GetType().Name}");
                Toast("弹幕已加载，未能读取或保存本季偏好");
            }
        }
        else
        {
            if (_comments.Failure is { } error)
                AppLog.Write($"operation=danmaku stage=load outcome=failed errorCode={error.GetType().Name}");
            if (announce) Toast(_comments.Failure is { } e
                ? $"{_comments.Status}：{EngineTrialSession.Describe(e)}" : _comments.Status ?? "未匹配");
        }
        ShowDanmakuState();
        _menu.RefreshPanel(DanmakuPanel);
    }

    private void ShowDanmakuState()
    {
        UpdateMask();
        _danmakuButton.Set("", DanmakuOn ? "弹幕：开" : "弹幕：关");
        _danmakuButton.Draw();
    }

    private void ToggleDanmaku()
    {
        if (_context is { } context && CanLoadSavedComments && !_comments.Loading)
        {
            var target = VioraEngineMethods.DanmakuTarget(context.ServerId, context.Item);
            _ = LoadDanmaku(context, target, () => _engine.InitialDanmaku(context.Playback, target), announce: true);
            return;
        }
        if (_danmakuTrack is null && !_comments.Loading) { OpenDanmakuMenu(); return; }
        ShowDanmaku(_danmaku.Visibility != Visibility.Visible);
        Toast(_danmaku.Visibility == Visibility.Visible ? "弹幕：开" : "弹幕：关");
    }

    private void ShowDanmaku(bool on)
    {
        _danmaku.Visibility = on && !_mini ? Visibility.Visible : Visibility.Collapsed;
        _danmakuWanted = on;
        ShowDanmakuState();
    }

    private bool _danmakuWanted = true;

    private void ApplyDanmakuStyle()
    {
        _danmaku.FontSize = _prefs.DanmakuFont;
        _danmaku.Opacity = _prefs.DanmakuOpacity;
        _danmaku.Area = _prefs.DanmakuArea;
        _danmaku.CrossingMs = (long)(_prefs.DanmakuSpeed * 1000);
        _danmaku.ShowFixed = _engine.Options.DanmakuFixed;
    }

    // ---- volume, seeking, rate ----

    private void SetVolume(double wanted, bool unmute = false, bool held = false)
    {
        var v = PlayerRules.Volume(_volume, wanted, held);
        _muted = !unmute && _muted && v <= _volume;
        _volume = v;
        ApplyVolume();
        ShowVolume();
        Toast(_muted ? "静音" : $"音量 {Math.Round(v * 100)}%{(v > 1 ? "（增强）" : "")}", 1.2);
        _volumeTimer.Stop();
        _volumeTimer.Start();
    }

    private void ToggleMute()
    {
        _muted = !_muted;
        ApplyVolume();
        ShowVolume();
        Toast(_muted ? "静音" : $"音量 {Math.Round(_volume * 100)}%", 1.2);
        _volumeTimer.Stop();
        _volumeTimer.Start();
    }

    private void ApplyVolume() => _mpv?.SetVolume(_muted ? 0 : _volume * 100);

    private void ShowVolume()
    {
        var v = _muted ? 0 : _volume;
        var fill = v > 1 ? 0xFFFFB74D : 0xFFFFFFFF;
        _volumeSlider.Show(v, fill, fill);
        _volumeText.Text = $"{Math.Round(v * 100)}";
        _muteButton.Set(v == 0 ? PlayerIcons.VolumeOff : v < 0.5 ? PlayerIcons.VolumeDown : PlayerIcons.VolumeUp, _muted ? "取消静音" : "静音");
    }

    private void SaveVolume()
    {
        _prefs.Volume = _volume;
        _prefs.Muted = _muted;
    }

    private void SeekTo(double seconds, bool exact = false)
    {
        if (_mpv is null || !_loaded) return;
        if (_durationS > 0) seconds = Math.Clamp(seconds, 0, Math.Max(0, _durationS - (exact ? .001 : 1)));
        if (_finished && _stream is { } stream)
        {
            CancelPreviewSeek();
            _ = HandOver(() => stream.Replay((long)(seconds * 1000)), notice: "正在重新播放…");
            return;
        }
        if (SubmitSeek(seconds, exact)) _segmentSession?.ManualSeek();
        ShowTimes();
    }

    /// <summary>Keys move a target first; the picture follows 0.8 s after the last press.</summary>
    private void SeekBy(double seconds)
    {
        if (!_loaded) return;
        var target = Math.Max(0, (_seek.Preview ?? _positionS) + seconds);
        if (_durationS > 0) target = Math.Min(target, Math.Max(0, _durationS - 1));
        _seek.Schedule(target, Environment.TickCount64);
        _seekText.Text = PlayerRules.Clock(target);
        _seekThumb.Show(target);
        _seekGlass.Visibility = Visibility.Visible;
        ShowOsd();
        ShowTimes();
        _seekTimer.Stop();
        _seekTimer.Interval = TimeSpan.FromMilliseconds(PlaybackSeek.PreviewMs);
        _seekTimer.Start();
    }

    private void CancelPreviewSeek()
    {
        _seekTimer.Stop();
        _seek.CancelPreview();
        _seekThumb.Hide();
        _seekGlass.Visibility = Visibility.Collapsed;
    }

    private void CommitSeek()
    {
        var now = Environment.TickCount64;
        if (_seek.TakePreview(now) is { } target) SeekTo(target);
        else if (_seek.Preview.HasValue)
        {
            _seekTimer.Interval = TimeSpan.FromMilliseconds(_seek.Remaining(now));
            _seekTimer.Start();
        }
    }

    private void SetRate(double rate)
    {
        ReleaseBoost();
        if (_mpv?.SetSpeed(rate) != true) { Toast("倍速设置失败"); return; }
        Toast($"倍速 {PlayerRules.Rate(rate)}x", 1.2);
    }

    private void TogglePause()
    {
        if (_mpv is null || !_loaded) return;
        if (_finished && _stream is { } stream)
        {
            CancelPreviewSeek();
            _ = HandOver(() => stream.Replay(0), notice: "正在从头播放…");
            return;
        }
        _mpv.Paused = !_paused;
        ShowOsd();
    }

    private void Sleep()
    {
        PlayerSleep.Clear();
        _sleepStopped = true;
        StopCountdown();
        if (_mpv is { } mpv) mpv.Paused = true;
        Toast("睡眠定时到了，已暂停播放", 5);
    }

    private void Toast(string message, double seconds = 2)
    {
        var showing = _toast.Visibility == Visibility.Visible && _toast.Opacity > 0.5;
        _toastText.Text = message;
        _toastMark.Child = PlayerUi.NoteMark(message, 24);
        _toast.Visibility = Visibility.Visible;
        Motion.NoteIn(_toast, showing);
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _toastTimer.Start();
    }

    // ---- subtitles ----

    private readonly SubtitleLine _secondLine = new();
    private bool _watchingSecond;
    private string _secondText = "";
    private long? _watchedId;
    private double _subtitleScale = 1, _secondScale = 1, _subtitleGap;
    private int _subtitlePosition = 100;

    private void ResetSecondLine(MpvPlayer mpv)
    {
        if (_watchingSecond) mpv.WatchSecondText(false);
        _watchingSecond = false;
        _watchedId = null;
        _secondText = "";
        _secondLine.Hide();
    }

    /// <summary>The bar's height as a part of the picture, with a little air above.</summary>
    private double BarFraction => _osdShown && !_mini && _adjuster is null && _design.Height > 0 && _bar.ActualHeight > 0
        ? Math.Min(0.9, (_bar.ActualHeight + _bar.Margin.Bottom) / _design.Height + 0.015) : 0;

    /// <summary>
    /// The chosen height, or just above the controls while those cover it. mpv counts down from
    /// 100 at the bottom, in percent of the picture; the last line keeps 24/1080 clear.
    /// </summary>
    private void PlaceSubtitles()
    {
        if (!_loaded || _mpv is not { } mpv) return;
        const double margin = 24.0 / 1080 * 100;
        var place = Math.Min(_subtitlePosition, 100 - Math.Max(0, BarFraction * 100 - margin));
        var (main, second) = mpv.Subtitles;
        var translation = TranslationText;
        var overlay = second is not null && (_secondScale != _subtitleScale || translation is not null || _graphicGain < 1);
        if (_watchingSecond && !overlay) ResetSecondLine(mpv);
        if (overlay && !_watchingSecond)
        {
            _watchingSecond = mpv.WatchSecondText(true);
            if (!_watchingSecond)
            {
                AppLog.Write("operation=playback stage=secondarySubtitle outcome=fallback reason=observer");
                translation = null;
            }
        }
        if (_watchingSecond && second != _watchedId)
        {
            _watchedId = second;
            _secondText = mpv.Get("secondary-sub-text") ?? "";
        }
        var height = second is null ? 0 : 5 * _subtitleScale;
        if (translation is not null || _watchingSecond)
            height = _secondLine.Show(translation ?? _secondText, ActualWidth, ActualHeight, 100 - place + margin, _secondScale);
        else _secondLine.Hide();
        var top = Math.Max(0, place - height - (height > 0 && main is not null ? _subtitleGap : 0));
        mpv.Set("secondary-sub-pos", Number(place));
        mpv.Set("sub-pos", Number(top));
        _danmaku.AvailableHeight = PlayerRules.CommentHeight(BarFraction, top,
            main is null ? 0 : _subtitleScale, main is null && height == 0 ? 0 : 1);
    }

    private bool _subtitleHdr, _graphicRejected, _decoderWarning;
    private double _graphicGain = 1;
    private string? _graphicTransfer;
    private bool OutputIsHdr => _renderer is { HdrRequested: true, HdrActive: true, HdrPresented: true, HdrRejected: false };

    private void ApplyGraphic(MpvPlayer mpv, double gain, string? transfer)
    {
        if (gain == _graphicGain && transfer == _graphicTransfer) return;
        if (!mpv.SubtitleShader.SetGraphic(mpv.Set, gain, transfer))
        {
            _graphicRejected = true;
            AppLog.Write("operation=playback stage=subtitleExposure outcome=fallback reason=renderer");
            Toast("当前渲染器无法调整图形字幕亮度，已恢复原样");
            gain = 1;
            transfer = null;
        }
        _graphicGain = gain;
        _graphicTransfer = transfer;
    }

    private void StyleSubtitles()
    {
        if (_mpv is not { } mpv) return;
        var look = _prefs.SubtitleLook;
        _subtitleScale = _prefs.SubtitleScale;
        _secondScale = _prefs.SecondSubtitleScale;
        _subtitleGap = _prefs.SubtitleGap;
        _subtitlePosition = _prefs.SubtitlePosition;
        var r = _renderer;
        var light = SubtitleExposure.ForOutput(r?.HdrRequested == true, r?.HdrActive == true,
            r?.HdrPresented == true, r?.HdrRejected == true,
            _prefs.HdrSubtitleBrightness, _prefs.HdrGraphicBrightness, _prefs.HdrTranslationBrightness);
        _subtitleHdr = light.Hdr;
        var graphic = 1.0;
        if (light.Hdr && !_graphicRejected && _loaded && mpv.Subtitles.Main is { } selected)
        {
            var track = mpv.Tracks().FirstOrDefault(t => t.Type == "sub" && t.Id == selected);
            // Styled ASS/SSA can carry a color per glyph. Preserve typesetting.
            if (track is { IsText: false }) graphic = light.Graphic;
            else if (track?.Codec is "ass" or "ssa") graphic = light.Text;
        }
        ApplyGraphic(mpv, graphic, graphic < 1 ? mpv.Get("video-params/gamma") : null);
        uint mainColor = SubtitleExposure.Tint(look.Color, _graphicGain < 1 ? 1 : light.Text);
        uint secondColor = SubtitleExposure.Tint(look.Color, TranslationText is null ? light.Text : light.Translation);
        // 32 px on a 1080 picture in the stable app; mpv counts on 720 lines and by line height.
        mpv.Set("sub-fonts-dir", System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts"));
        mpv.Set("sub-font", "MiSans");
        mpv.Set("sub-font-size", "28");
        mpv.Set("sub-margin-y", "16");
        mpv.Set("sub-scale", Number(_subtitleScale));
        mpv.Set("sub-delay", Number(_subtitleDelay));
        mpv.Set("secondary-sub-delay", Number(_secondDelay));
        mpv.Set("sub-color", $"#{mainColor:X8}");
        mpv.Set("sub-border-color", "#E6000000");
        mpv.Set("sub-back-color", "#99000000");
        var (style, border, shadow) = look.Edge switch
        {
            "box" => ("background-box", 0, 5),
            "shadow" => ("outline-and-shadow", 0, 1.6 * look.Outline),
            _ => ("outline-and-shadow", 1.4 * look.Outline, 1.0),
        };
        mpv.Set("sub-border-style", style);
        mpv.Set("sub-border-size", Number(border));
        mpv.Set("sub-shadow-offset", Number(shadow));
        _secondLine.ApplyStyle(secondColor, look.Edge == "box", border, shadow);
        PlaceSubtitles();
    }

    // ---- 媒体信息 ----

    private void ShowInfo()
    {
        if (_mpv is not { } mpv) return;
        var rows = new List<(string, string?)>
        {
            ("播放编号", _journal.Id),
            ("播放内核", "mpv"),
            ("解码器", DecoderStatus()),
            ("渲染设备", _renderer is { } r ? $"{r.Device} · {r.PathName switch { "direct" => "直绘", "rtx" => "视频处理器", "finish" => "兼容复制", _ => "纹理复制" }}" : null),
            ("绘制/提交/呈现", _renderer?.Timing),
            ("P95/P99/峰值", _renderer?.Percentiles),
            ("缓冲模式", _bufferMode?.Summary),
            ("自动 HDR", HdrStatus),
            ("RTX 超分", RtxStatus),
            ("插帧", InterpolationStatus(mpv)),
            ("AI 弹幕防遮挡", _avoidPeople ? _renderer?.SampleError ?? _danmaku.PersonMask?.Status ?? "等待弹幕" : null),
            ("丢帧", mpv.Get("frame-drop-count") is { } dropped ? $"{dropped} 帧" : null),
            ("分辨率", mpv.Get("video-params/w") is { } w && mpv.Get("video-params/h") is { } h ? $"{w} × {h}" : null),
            ("片源帧率", mpv.GetDouble("container-fps") is { } fps ? $"{fps:0.000} fps" : null),
            ("片源动态范围", _context is { } c ? PlayerRules.Range(c.Source) : null),
            ("视频编码", mpv.Get("video-codec")),
            ("音轨", mpv.Tracks().FirstOrDefault(t => t.Type == "audio" && t.Selected)?.Label),
            ("音频输出", mpv.Get("audio-out-params/format") is { } format
                ? $"{format} · {mpv.Get("audio-out-params/samplerate")} Hz · {mpv.Get("audio-out-params/hr-channels")}" : null),
            ("码率", _context?.Source.Bitrate is { } bits ? $"{bits / 1_000_000.0:0.00} Mbps" : null),
            ("缓冲", $"{Math.Max(0, (int)(_cacheS - _positionS))} 秒"),
            ("播放方式", _transcoded ? "服务器转码" : "直接播放"),
            ("播放 UA", _context?.UserAgent),
            ("弹幕", _danmakuTrack is { } d ? $"{d.Comments.Length} 条 · {d.Source}" : _comments.Status),
        };
        rows.AddRange(_segments.Select(s => (PlayerRules.SegmentName(s.Kind),
            (string?)$"{PlayerRules.Clock(s.StartMs / 1000.0)} – {PlayerRules.Clock(s.EndMs / 1000.0)} · {PlayerRules.ProviderName(s.Provider)}")));
        // The panel refreshes every second. Keep its scroll extent and reuse its text runs.
        var index = 0;
        foreach (var (name, value) in rows)
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (index == _infoFields.Count)
            {
                var key = PlayerUi.Text(18, color: PlayerUi.TextTertiary);
                key.Width = 130;
                key.VerticalAlignment = VerticalAlignment.Top;
                var text = PlayerUi.Text(18);
                text.TextWrapping = TextWrapping.Wrap;
                var line = new Grid { ColumnSpacing = 10 };
                Line(line, 1, key, text);
                _infoRows.Children.Add(line);
                _infoFields.Add((key, text));
            }
            var field = _infoFields[index++];
            if (field.Key.Text != name) field.Key.Text = name;
            if (field.Value.Text != value) field.Value.Text = value;
        }
        while (_infoFields.Count > index)
        {
            _infoRows.Children.RemoveAt(index);
            _infoFields.RemoveAt(index);
        }
    }

    private void ToggleInfo()
    {
        if (_mini) return;
        var show = _info.Visibility != Visibility.Visible;
        if (show && _panel is PlayerSourcesPanel) ClosePanel();
        if (show) { PlaceRightOverlays(); ShowInfo(); }
        _info.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- reports and closing ----

    private long RecoveryPosition(ServerStream stream) => ActualPosition() ?? stream.Recorder.LastPosition ?? stream.StartMs;

    // Only mpv's clock is authoritative. Neither the 800 ms keyboard preview nor
    // the position requested by seek is a checkpoint before playback restarts.
    private long? ActualPosition()
    {
        if (!_loaded || !_clockReady || _seek.Waiting || _mpv is not { } mpv || mpv.Get("seeking") == "yes") return null;
        return mpv.GetDouble("time-pos") is >= 0 and var at && double.IsFinite(at) ? (long)(at * 1000) : null;
    }

    public void Report()
    {
        if (!_closed && !_finished && _stream is { Recorder.Closed: false } stream && ActualPosition() is long at)
            _ = stream.Recorder.Sample(at, _paused);
    }

    private void StopReporting(bool ended)
    {
        _report.Stop();
        if (_stream is not { } stream || stream.Recorder.Closed) return;
        var at = ended && _durationS > 0 ? (long)(_durationS * 1000) : ActualPosition();
        _ = stream.Recorder.Stop(at, ended, (long)(_durationS * 1000));
    }

    /// <summary>Leaves the player: the window goes back to how it was, and the page is taken off.</summary>
    public void Close()
    {
        if (_closed) return;
        LeaveWindow();
        Shutdown();
        _host.Closed();
    }

    /// <summary>Stops everything; also when the whole app closes.</summary>
    public void Shutdown()
    {
        if (_closed) return;
        CancelGestures();
        StopReporting(ended: false);
        if (_volumeTimer.IsRunning) SaveVolume();
        _journal.Record(PlayStep.Stop, PlayResult.Done);
        _closed = true;
        VioraEngineMethods.ReleaseIndexSync();
        _elsewhere?.Cancel();
        _episodeStop?.Cancel();
        _episodeStop?.Dispose();
        _comments.Reset();
        _segmentSession?.Dispose();
        _segmentSession = null;
        _openingMedia?.TrySetResult(false);
        CancelPreload();
        PlayerSleep.Clear();
        ShowPointer(true);
        foreach (var timer in new[] { _tick, _report, _toastTimer, _seekTimer, _countdownTimer, _volumeTimer }) timer.Stop();
        _danmaku.Clock = null;
        _display.Dispose();
        DropPreview();
        ReleasePlayer(_engine.Options.ClearCacheOnExit);
    }

    private void ReleasePlayer(bool clear)
    {
        ReleaseBoost();
        StopTranslation();
        _displayEpoch++;
        _ = _display.UpdateAsync(0, false);
        DisableMask();
        var renderer = _renderer;
        var mpv = _mpv;
        _renderer = null;
        _mpv = null;
        _graphicGain = 1;
        _graphicTransfer = null;
        _subtitleHdr = false;
        // The panel owns a separate COM reference, even if it has already
        // left the visual tree. Release it on its dispatcher before teardown.
        if (renderer != null)
        {
            try { SetSwapChain(_video, IntPtr.Zero); }
            catch (Exception e) when (e is not OutOfMemoryException) { AppLog.Fault("Player.Detach", e); }
        }
        // The renderer goes first (it holds mpv's render context), then mpv.
        _ = Task.Run(() =>
        {
            try { renderer?.Dispose(); } catch (Exception e) { System.Diagnostics.Debug.WriteLine($"mpv renderer: {e.GetType().Name}"); }
            try { mpv?.Dispose(); } catch (Exception e) { System.Diagnostics.Debug.WriteLine($"mpv: {e.GetType().Name}"); }
            if (clear) PlaybackCache.Clear();
        });
    }

#if DEBUG
    internal bool ShotPaused => _paused;
    internal void ShotShowChrome() => ShowOsd();

    /// <summary>Opens a player view for a screenshot without changing saved settings.</summary>
    internal void ShotOpen(string what)
    {
        _menu.CloseAll();
        ClosePanel();
        ShowVolumePop(false);
        _seekBar.ShotHover(null);
        _seekThumb.Hide();
        _seekGlass.Visibility = Visibility.Collapsed;
        if (what != "small" && _info.Visibility == Visibility.Visible) ToggleInfo();
        ShowOsd();
        if (what.StartsWith("rate>", StringComparison.Ordinal))
        {
            // 「倍速」 then a tap on each named row in turn, through the same path as the pointer.
            OpenRateMenu();
            if (_adjuster is not null) throw new InvalidOperationException("Adjuster still covers the menu");
            foreach (var label in what.Split('>')[1..])
                if (!_menu.ShotPick(label)) throw new InvalidOperationException($"倍速 menu has no row 「{label}」");
            return;
        }
        switch (what)
        {
            case "more": OpenMoreMenu(keyboard: true); break;
            case "rate": OpenRateMenu(); break;
            case "volume": ShowVolumePop(true); break;
            case "subtitles": OpenSubtitleMenu(); break;
            case "audio": OpenAudioMenu(); break;
            case "danmaku": OpenDanmakuMenu(); break;
            case "sources": OpenSources(); break;
            case "info": ToggleInfo(); _seekBar.ShotHover(0.4); break;
            case "seek":
                _seekText.Text = PlayerRules.Clock(_durationS * 0.6);
                _seekThumb.Show(_durationS * 0.6);
                _seekGlass.Visibility = Visibility.Visible;
                break;
            case "slider": Adjust(AdjustSpec.SubtitleDelay, 0, _ => { }, _ => { }); break;
            case "subtitle-position": Adjust(AdjustSpec.SubtitleLift, 15, _ => { }, _ => { }); break;
            case "slider-done": _adjuster?.Finish(); break;
            case "small": ToggleMini(); _miniHover = true; ShowMiniPlaying(); break;
            case "small-done": LeaveMini(); break;
        }
    }

    /// <summary>What the online subtitle search finds for this title (count and failed sources).</summary>
    internal async Task<string> ShotOnlineSubtitles()
    {
        if (_context is not { } context) return "no search";
        try
        {
            var found = await context.Subtitles(SubtitleLanguage.Chinese);
            return $"{found.Labels.Count} found" + (found.Errors.Count > 0 ? "; " + string.Join("; ", found.Errors) : "");
        }
        catch (Exception e) { return $"{e.GetType().Name}: {EngineTrialSession.Describe(e)}"; }
    }

    /// <summary>Runs the transcode fallback as if the original could not be played.</summary>
    internal bool ShotTranscode() => TryTranscode();

    internal async Task<string> ShotSwitch()
    {
        if (_stream is not { } old || !_loaded || _finished || ActualPosition() is not > 0)
            throw new InvalidOperationException("Need live playback for handover");

        var wait = new TaskCompletionSource<ServerStream?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = HandOver(() => wait.Task, sameTitle: true);
        var duplicate = false;
        await HandOver(() => { duplicate = true; return Task.FromResult<ServerStream?>(null); });
        await Task.Delay(450);
        Report();
        var saved = old.Recorder.LastPosition;
        wait.SetException(new FormException("模拟请求失败"));
        if (await failed || duplicate || old.Recorder.Closed || !_loaded || saved is not > 0 ||
            !ReferenceEquals(old, _stream) || _error.Visibility == Visibility.Visible)
            throw new InvalidOperationException("Resolution failure lost the playing stream");

        // Force mpv itself to reject a prepared file, keeping the original relay.
        ServerStream? bad = null;
        async Task<ServerStream?> Missing()
        {
            var next = await old.Replay(0) ?? throw new InvalidOperationException("No candidate");
            return bad = next with { Url = new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "missing-switch-fixture.mp4")) };
        }
        if (await HandOver(Missing, sameTitle: true) || bad?.Recorder.Closed != true || old.Recorder.Closed)
            throw new InvalidOperationException("Rejected candidate changed recorder ownership");
        for (var i = 0; i < 200 && ActualPosition() is null; i++) await Task.Delay(100);
        var restored = ActualPosition();
        if (!ReferenceEquals(old.Recorder, _stream?.Recorder) || restored is null || restored < saved - 2500)
            throw new InvalidOperationException($"Could not restore original playback at {saved}, got {restored}");

        if (!await HandOver(() => old.Replay(0), sameTitle: true) || !old.Recorder.Closed ||
            _stream is not { Recorder.Closed: false } active || active.StartMs < restored - 2500 ||
            ActualPosition() is not { } confirmed || confirmed < restored - 2500)
            throw new InvalidOperationException("Confirmed handover did not transfer ownership");
        return $"saved={saved} restored={restored} committed={confirmed} duplicate={duplicate}";
    }

    internal async Task<string> ShotRetryAfterSwitch()
    {
        if (_stream is not { } stream || _finished) throw new InvalidOperationException("No active stream for retry");
        long? requested = null;
        _stream = stream with { Replay = at => { requested = at; return Task.FromResult<ServerStream?>(null); } };
        StopReporting(ended: false);
        _loaded = false;
        var saved = stream.Recorder.LastPosition;
        Retry();
        await Task.Yield();
        if (saved is not > 0 || requested != saved)
            throw new InvalidOperationException($"Replay started at {requested} instead of {saved}");
        return $"saved={saved} requested={requested}";
    }

    internal bool ShotTranscoded => _transcoded;
    internal string ShotState => $"mpv {(_loaded ? (_paused ? "Paused" : "Playing") : "loading")} at {PlayerRules.Clock(_positionS)} of {PlayerRules.Clock(_durationS)}; {_renderer?.Device} {_renderer?.Timing}; " +
        $"error '{(_error.Visibility == Visibility.Visible ? _errorText.Text : "")}'";

    /// <summary>The colours near the top and bottom of the picture, read back from the GPU (proves mpv draws).</summary>
    internal Task<(uint Top, uint Bottom)?> ShotProbe(string? saveBmp = null) => _renderer?.Probe(saveBmp) ?? Task.FromResult<(uint, uint)?>(null);
#endif
}

/// <summary>睡眠定时: at a time, or after this title. Goes on across episodes, ends with the player.</summary>
internal static class PlayerSleep
{
    public static readonly int[] Presets = [15, 30, 45, 60, 90, 120];
    public static DateTime? Deadline { get; private set; }
    public static bool EndOfItem { get; set; }
    public static bool Active => Deadline is not null || EndOfItem;
    public static bool Due => Deadline is { } d && DateTime.UtcNow >= d;
    /// <summary>The preset behind <see cref="Deadline"/>, for the settings panel.</summary>
    public static int? Minutes { get; private set; }
    public static void Clear() => (Deadline, EndOfItem, Minutes) = (null, false, null);
    public static void In(int minutes) => (Deadline, EndOfItem, Minutes) = (DateTime.UtcNow.AddMinutes(minutes), false, minutes);
    public static void AfterItem() => (Deadline, EndOfItem, Minutes) = (null, true, null);
    public static string Label => EndOfItem ? "本集播完" : Deadline is { } d ? $"剩 {Math.Ceiling(Math.Max(0, (d - DateTime.UtcNow).TotalMinutes))} 分钟" : "关";
}
#endif
