#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Viora.WinUI.EngineTrial;
using Windows.System;
using Windows.UI;

namespace Viora.WinUI.Mpv;

/// <summary>
/// A media-server title on libmpv (the stable app's Windows player engine), with the
/// stable player's chrome: title and clock on top; timeline, play, volume and 倍速
/// below; 弹幕, 音轨 and 字幕 (with 在线搜索字幕) menus; the 片头/片尾 skip pill; keys
/// like the stable app. The engine side comes in as a <see cref="ServerStream"/>.
/// </summary>
internal sealed class MpvPlayerWindow : Window
{
    private const string Regular = "ms-appx:///Assets/Fonts/MiSans-400.ttf#MiSans";
    private const string Bold = "ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans";

    /// <summary>libmpv and ANGLE ship next to the app (CI copies media_kit's builds there).</summary>
    public static bool Available =>
        Environment.GetEnvironmentVariable("VIORA_SYSTEM_PLAYER") != "1" &&
        new[] { "libmpv-2.dll", "libEGL.dll", "libGLESv2.dll" }.All(f => File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, f)));

    private readonly Func<long> _seekStep;
    private readonly Grid _root = new() { Background = new SolidColorBrush(Colors.Black) };
    private readonly SwapChainPanel _video = new();
    private readonly DanmakuLayer _danmaku = new() { IsHitTestVisible = false };
    private readonly Grid _chrome = new();
    private readonly TextBlock _title = Text(22, bold: true);
    private readonly TextBlock _clock = Text(18, 0xD9FFFFFF);
    private readonly TextBlock _position = Text(16, bold: true);
    private readonly TextBlock _duration = Text(16, bold: true);
    private readonly Grid _timeline = new() { Height = 28, Background = new SolidColorBrush(Colors.Transparent), Margin = new Thickness(20, 0, 20, 0) };
    private readonly Rectangle _rail = new() { Height = 4, RadiusX = 2, RadiusY = 2, Fill = Brush(0x33FFFFFF), VerticalAlignment = VerticalAlignment.Center };
    private readonly Rectangle _buffered = new() { Height = 4, RadiusX = 2, RadiusY = 2, Fill = Brush(0x66FFFFFF), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Width = 0 };
    private readonly Rectangle _played = new() { Height = 4, RadiusX = 2, RadiusY = 2, Fill = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Width = 0 };
    private readonly Ellipse _thumb = new() { Width = 14, Height = 14, Fill = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    private readonly Canvas _marks = new() { IsHitTestVisible = false, Height = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _playIcon = new() { Glyph = "\uE769", FontSize = 22 };
    private readonly FontIcon _muteIcon = new() { Glyph = "\uE767", FontSize = 18 };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Width = 120, Value = 100, VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false };
    private readonly Button _speed;
    private readonly Button _danmakuButton;
    private readonly TextBlock _status = Text(18, 0xD9FFFFFF);
    private readonly Border _seekPreview = new()
    {
        Visibility = Visibility.Collapsed, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(24), Padding = new Thickness(36, 20, 36, 20),
        Background = Brush(0xDC292B32), BorderBrush = Brush(0x17FFFFFF), BorderThickness = new Thickness(1),
    };
    private readonly TextBlock _seekClock = Text(44, bold: true);
    private readonly Button _skip = new()
    {
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 48, 180), Padding = new Thickness(28, 12, 28, 12), FontSize = 20,
        CornerRadius = new CornerRadius(26), Visibility = Visibility.Collapsed,
        Background = new SolidColorBrush(Colors.White), Foreground = Brush(0xFF141414),
    };
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _report = new() { Interval = TimeSpan.FromSeconds(10) };

    private MpvPlayer? _mpv;
    private MpvRenderer? _renderer;
    private ServerStream? _stream;
    private bool _transcoded;
    private bool _closed;
    private double _positionS, _durationS, _cacheS;
    private bool _paused, _buffering, _loaded;
    private DateTime _lastActivity = DateTime.UtcNow;
    private bool _chromeShown = true;
    private double? _dragFraction;
    private IReadOnlyList<ServerSkip>? _segments;
    private bool _segmentsAsked;
    private ServerSkip? _inside;
    private readonly HashSet<ServerSkip> _dismissed = [];
    private AppWindowPresenter? _windowed;

    public MpvPlayerWindow(Func<long> seekStep)
    {
        _seekStep = seekStep;
        Title = "Viora";
        _speed = Pill("倍速 1.0×", OpenSpeedMenu);
        _danmakuButton = Pill("弹", ToggleDanmaku);
        Build();
        Content = _root;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1280, 760));
        _tick.Tick += (_, _) => Tick();
        _report.Tick += (_, _) => Report();
        Closed += (_, _) => Shutdown();
        _root.Loaded += (_, _) => _root.Focus(FocusState.Programmatic);
    }

    // ---- layout ----

    private void Build()
    {
        _root.IsTabStop = true;
        _root.KeyDown += OnKey;
        _root.PointerMoved += (_, _) => Wake();
        _root.PointerPressed += (_, _) => Wake();
        _root.DoubleTapped += (_, e) => { if (e.OriginalSource is not Button) ToggleFullscreen(); };
        _video.SizeChanged += (_, _) => ResizeVideo();
        _video.CompositionScaleChanged += (_, _) => ResizeVideo();
        _video.Tapped += (_, _) => { if (_loaded) TogglePause(); };
        _root.Children.Add(_video);
        _root.Children.Add(_danmaku);

        var shade = new Rectangle
        {
            IsHitTestVisible = false,
            Fill = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0.5, 0), EndPoint = new Windows.Foundation.Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0xB3, 0, 0, 0), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 0.2 },
                    new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 0.62 },
                    new GradientStop { Color = Color.FromArgb(0xE6, 0, 0, 0), Offset = 1 },
                },
            },
        };
        _chrome.Children.Add(shade);

        // Top: ✕, title · clock, 弹, 音轨, 字幕, 全屏.
        var header = new Grid { VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(32, 24, 32, 0), ColumnSpacing = 12 };
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto })
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var close = IconButton("\uE711", "关闭", (_, _) => Close());
        header.Children.Add(close);
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(_title, 1);
        header.Children.Add(_title);
        _clock.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_clock, 2);
        header.Children.Add(_clock);
        Grid.SetColumn(_danmakuButton, 3);
        header.Children.Add(_danmakuButton);
        var audio = Pill("音轨", OpenAudioMenu);
        Grid.SetColumn(audio, 4);
        header.Children.Add(audio);
        var subs = Pill("字幕", OpenSubtitleMenu);
        Grid.SetColumn(subs, 5);
        header.Children.Add(subs);
        var full = IconButton("\uE740", "全屏", (_, _) => ToggleFullscreen());
        Grid.SetColumn(full, 6);
        header.Children.Add(full);
        _chrome.Children.Add(header);

        // Bottom: times around the timeline, then play / volume ... 倍速.
        var bottom = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(32, 0, 32, 24), Spacing = 8 };
        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _position.Text = "00:00";
        _duration.Text = "00:00";
        _position.VerticalAlignment = _duration.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(_position);
        _timeline.Children.Add(_rail);
        _timeline.Children.Add(_buffered);
        _timeline.Children.Add(_marks);
        _timeline.Children.Add(_played);
        _timeline.Children.Add(_thumb);
        _timeline.SizeChanged += (_, _) => DrawTimeline();
        _timeline.PointerPressed += OnTimelinePressed;
        _timeline.PointerMoved += OnTimelineMoved;
        _timeline.PointerReleased += OnTimelineReleased;
        _timeline.PointerCaptureLost += (_, _) => { _dragFraction = null; _seekPreview.Visibility = Visibility.Collapsed; };
        Grid.SetColumn(_timeline, 1);
        line.Children.Add(_timeline);
        Grid.SetColumn(_duration, 2);
        line.Children.Add(_duration);
        bottom.Children.Add(line);

        var row = new Grid { ColumnSpacing = 8 };
        foreach (var w in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var play = new Button { Content = _playIcon, Width = 52, Height = 52, CornerRadius = new CornerRadius(26), Background = new SolidColorBrush(Colors.White), Foreground = Brush(0xFF141414), BorderThickness = new Thickness(0) };
        play.Click += (_, _) => TogglePause();
        row.Children.Add(play);
        var mute = new Button { Content = _muteIcon, Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Colors.White), Margin = new Thickness(12, 0, 0, 0) };
        mute.Click += (_, _) => _mpv?.SetMute(_muteIcon.Glyph != "\uE74F");
        Grid.SetColumn(mute, 1);
        row.Children.Add(mute);
        // White like the rest of the chrome, not the system accent.
        foreach (var key in new[] { "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed",
                     "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed" })
            _volume.Resources[key] = new SolidColorBrush(Colors.White);
        _volume.Resources["SliderTrackFill"] = Brush(0x4DFFFFFF);
        _volume.Resources["SliderTrackFillPointerOver"] = Brush(0x66FFFFFF);
        _volume.ValueChanged += (_, e) => { if (Math.Abs(e.NewValue - e.OldValue) >= 1) _mpv?.SetVolume(e.NewValue); };
        Grid.SetColumn(_volume, 2);
        row.Children.Add(_volume);
        Grid.SetColumn(_speed, 4);
        row.Children.Add(_speed);
        bottom.Children.Add(row);
        _chrome.Children.Add(bottom);
        _root.Children.Add(_chrome);

        _status.Margin = new Thickness(32, 0, 32, 140);
        _status.VerticalAlignment = VerticalAlignment.Bottom;
        _status.TextWrapping = TextWrapping.Wrap;
        _status.IsHitTestVisible = false;
        _root.Children.Add(_status);
        _seekPreview.Child = _seekClock;
        _root.Children.Add(_seekPreview);
        _skip.Click += (_, _) => SkipSegment();
        _root.Children.Add(_skip);
    }

    private static TextBlock Text(double size, uint color = 0xFFFFFFFF, bool bold = false) => new()
    {
        FontSize = size, Foreground = Brush(color), FontFamily = new FontFamily(bold ? Bold : Regular),
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };

    private static SolidColorBrush Brush(uint argb) =>
        new(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));

    private static Button Pill(string text, RoutedEventHandler click)
    {
        var b = new Button
        {
            Content = text, FontSize = 16, FontFamily = new FontFamily(Regular), Padding = new Thickness(18, 8, 18, 8),
            CornerRadius = new CornerRadius(20), Background = Brush(0x33FFFFFF), Foreground = new SolidColorBrush(Colors.White),
            BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
        };
        b.Click += click;
        return b;
    }

    private static Button IconButton(string glyph, string name, RoutedEventHandler click)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 20 }, Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Colors.White), Padding = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, name);
        b.Click += click;
        return b;
    }

    // ---- opening ----

    /// <summary>Plays <paramref name="stream"/> (a new title, or the same one transcoded).</summary>
    public async void Open(ServerStream stream, bool transcoded = false)
    {
        if (!transcoded) StopReporting(ended: false);
        _stream = stream;
        _transcoded = transcoded;
        _title.Text = stream.Title;
        Title = stream.Title;
        _loaded = false;
        if (!transcoded)
        {
            _segments = null;
            _segmentsAsked = false;
            _dismissed.Clear();
            _danmaku.Comments = [];
            if (stream.Danmaku is { } danmaku) _ = LoadDanmaku(stream, danmaku);
        }
        _status.Text = "正在打开…";
        try
        {
            await EnsurePlayer();
        }
        catch (Exception e)
        {
            MpvTrace.Write($"start failed: {e.GetType().Name} {e.Message}");
            _status.Text = "mpv 播放器没能启动：" + e.Message;
            return;
        }
        if (!ReferenceEquals(_stream, stream) || _mpv is null) return;
        MpvTrace.Write("loading");
        _mpv.Load(stream.Url.AbsoluteUri, null, stream.StartMs, stream.Subtitles.Select(u => u.IsFile ? u.LocalPath : u.AbsoluteUri));
        _danmaku.Clock = () => _mpv is null ? null : (long)(_positionS * 1000);
        _tick.Start();
        _report.Start();
    }

    private async Task EnsurePlayer()
    {
        if (_mpv is not null && _renderer is not null) return;
        var mpv = new MpvPlayer("Viora");
        var renderer = new MpvRenderer(mpv.Handle, Math.Max(16, (int)(_video.ActualWidth * _video.CompositionScaleX)),
            Math.Max(16, (int)(_video.ActualHeight * _video.CompositionScaleY)));
        _mpv = mpv;
        _renderer = renderer;
        SetSwapChain(_video, renderer.SwapChain.NativePointer);
        MpvTrace.Write("swap chain on the panel");
        ResizeVideo();
        Hook(mpv);
        await renderer.Ready;
    }

    private void Hook(MpvPlayer mpv)
    {
        void Ui(Action a) => DispatcherQueue.TryEnqueue(() => { if (!_closed && ReferenceEquals(_mpv, mpv)) a(); });
        mpv.PositionChanged += s => _positionS = s; // read by the danmaku clock and the 250 ms tick
        mpv.DurationChanged += s => Ui(() => { _durationS = s; _duration.Text = Clock(s); });
        mpv.CacheChanged += s => _cacheS = s;
        mpv.PausedChanged += p => Ui(() => { _paused = p; _playIcon.Glyph = p ? "\uE768" : "\uE769"; if (p) ShowChrome(); });
        mpv.BufferingChanged += b => Ui(() => { _buffering = b; if (_loaded) _status.Text = b ? "正在缓冲…" : ""; });
        mpv.SpeedChanged += s => Ui(() => _speed.Content = $"倍速 {s:0.0#}×");
        mpv.VolumeChanged += v => Ui(() => { if (Math.Abs(_volume.Value - v) >= 1) _volume.Value = v; });
        mpv.MuteChanged += m => Ui(() => _muteIcon.Glyph = m ? "\uE74F" : "\uE767");
        mpv.FileLoaded += () => Ui(() => { _loaded = true; _status.Text = ""; });
        mpv.EndFile += (reason, error) => Ui(() => OnEnd(reason, error));
        mpv.Log += MpvTrace.Write;
        mpv.FileLoaded += () => MpvTrace.Write("file loaded");
        mpv.EndFile += (reason, error) => MpvTrace.Write($"end file {reason} {error}");
    }

    private void OnEnd(int reason, int error)
    {
        if (reason == MpvNative.EndFileError)
        {
            if (TryTranscode()) return;
            _status.Text = "这个片源播放失败：" + MpvNative.Error(error);
            return;
        }
        if (reason == MpvNative.EndFileEof)
        {
            StopReporting(ended: true);
            _status.Text = "播放完了";
        }
    }

    /// <summary>The original can't be played here: once, ask the server to transcode and go on from the same spot.</summary>
    private bool TryTranscode()
    {
        if (_stream is not { Transcode: { } transcode } stream || _transcoded) return false;
        var at = Math.Max((long)(_positionS * 1000), stream.StartMs);
        _status.Text = "这个片源放不了，正在改用服务器转码…";
        _ = Switch();
        return true;

        async Task Switch()
        {
            Uri? url = null;
            try { url = await transcode(at); }
            catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"mpv transcode: {e.GetType().Name}"); }
            if (_closed || !ReferenceEquals(_stream, stream)) return;
            if (url is null) { _status.Text = "这个片源放不了，服务器也没法转码。"; return; }
            Open(stream with { Url = url, StartMs = at }, transcoded: true);
        }
    }

    private async Task LoadDanmaku(ServerStream stream, Func<Task<(uniffi.viora_engine.DanmakuComment[] Comments, long ShiftMs)?>> load)
    {
        try
        {
            var result = await load();
            MpvTrace.Write($"danmaku: {(result is { } r ? $"{r.Comments.Length} comments" : "none matched")}");
            if (result is not { } found || !ReferenceEquals(_stream, stream)) return;
            _danmaku.ShiftMs = found.ShiftMs;
            _danmaku.Comments = found.Comments;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"mpv danmaku: {e.GetType().Name}"); }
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

    private void ResizeVideo()
    {
        if (_renderer is null || _video.ActualWidth < 1 || _video.ActualHeight < 1) return;
        _renderer.Resize((int)Math.Round(_video.ActualWidth * _video.CompositionScaleX),
            (int)Math.Round(_video.ActualHeight * _video.CompositionScaleY), _video.CompositionScaleX, _video.CompositionScaleY);
    }

    // ---- ticking: times, timeline, chrome auto-hide, 片头/片尾 ----

    private void Tick()
    {
        _clock.Text = DateTime.Now.ToString("HH:mm");
        if (_dragFraction is null) _position.Text = Clock(_positionS);
        DrawTimeline();
        if (_chromeShown && !_paused && _loaded && (DateTime.UtcNow - _lastActivity).TotalSeconds > 3) HideChrome();
        WatchSegments();
    }

    private void DrawTimeline()
    {
        var width = _timeline.ActualWidth;
        if (width <= 0) return;
        double F(double s) => _durationS > 0 ? Math.Clamp(s / _durationS, 0, 1) : 0;
        var at = _dragFraction ?? F(_positionS);
        _played.Width = width * at;
        _buffered.Width = width * Math.Max(at, F(_cacheS));
        _thumb.Margin = new Thickness(Math.Max(0, width * at - 7), 0, 0, 0);
        _marks.Width = width;
    }

    private void DrawSegmentMarks()
    {
        _marks.Children.Clear();
        if (_segments is null || _durationS <= 0) return;
        var width = _timeline.ActualWidth;
        foreach (var s in _segments)
        {
            var x = width * s.StartMs / 1000.0 / _durationS;
            var w = Math.Max(2, width * (s.EndMs - s.StartMs) / 1000.0 / _durationS);
            var mark = new Rectangle { Width = w, Height = 4, Fill = Brush(0xFFFFB020) };
            Canvas.SetLeft(mark, x);
            _marks.Children.Add(mark);
        }
    }

    private void WatchSegments()
    {
        if (_stream is not { } stream || !_loaded) { ShowSkip(null); return; }
        if (!_segmentsAsked && _durationS > 0 && stream.Segments is { } ask)
        {
            _segmentsAsked = true;
            _ = Ask();
            async Task Ask()
            {
                try
                {
                    var found = await ask((long)(_durationS * 1000));
                    MpvTrace.Write($"segments: {found.Count}");
                    if (!ReferenceEquals(_stream, stream)) return;
                    _segments = found;
                    DrawSegmentMarks();
                }
                catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"mpv segments: {e.GetType().Name}"); }
            }
        }
        var ms = (long)(_positionS * 1000);
        var inside = _segments?.FirstOrDefault(s => ms >= s.StartMs && ms < s.EndMs && !_dismissed.Contains(s));
        if (ReferenceEquals(inside, _inside)) return;
        if (_inside is { } left) _dismissed.Add(left);
        ShowSkip(inside);
    }

    private void ShowSkip(ServerSkip? segment)
    {
        _inside = segment;
        _skip.Visibility = segment is null ? Visibility.Collapsed : Visibility.Visible;
        if (segment is not null) _skip.Content = segment.Label;
    }

    private void SkipSegment()
    {
        if (_inside is not { } segment || _mpv is null) return;
        _dismissed.Add(segment);
        _mpv.Seek(Math.Min(segment.EndMs / 1000.0, _durationS > 0 ? _durationS : double.MaxValue));
        ShowSkip(null);
        _root.Focus(FocusState.Programmatic);
    }

    private void Wake()
    {
        _lastActivity = DateTime.UtcNow;
        if (!_chromeShown) ShowChrome();
    }

    private void ShowChrome()
    {
        _lastActivity = DateTime.UtcNow;
        _chromeShown = true;
        _chrome.Opacity = 1;
        _chrome.IsHitTestVisible = true;
    }

    private void HideChrome()
    {
        _chromeShown = false;
        _chrome.Opacity = 0;
        _chrome.IsHitTestVisible = false;
    }

    private static string Clock(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    // ---- timeline input ----

    private double Fraction(PointerRoutedEventArgs e) =>
        _timeline.ActualWidth > 0 ? Math.Clamp(e.GetCurrentPoint(_timeline).Position.X / _timeline.ActualWidth, 0, 1) : 0;

    private void OnTimelinePressed(object sender, PointerRoutedEventArgs e)
    {
        if (_durationS <= 0) return;
        _timeline.CapturePointer(e.Pointer);
        _dragFraction = Fraction(e);
        Preview(_dragFraction.Value * _durationS);
        e.Handled = true;
    }

    private void OnTimelineMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragFraction is null) return;
        _dragFraction = Fraction(e);
        Preview(_dragFraction.Value * _durationS);
        DrawTimeline();
    }

    private void OnTimelineReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragFraction is not { } f) return;
        _dragFraction = null;
        _timeline.ReleasePointerCapture(e.Pointer);
        _seekPreview.Visibility = Visibility.Collapsed;
        SeekTo(f * _durationS);
    }

    private void Preview(double seconds)
    {
        _seekClock.Text = Clock(seconds);
        _position.Text = Clock(seconds);
        _seekPreview.Visibility = Visibility.Visible;
    }

    private void SeekTo(double seconds)
    {
        if (_mpv is null) return;
        if (_durationS > 0) seconds = Math.Clamp(seconds, 0, Math.Max(0, _durationS - 1));
        _positionS = seconds;
        _mpv.Seek(seconds);
        DrawTimeline();
    }

    private void Jump(double deltaSeconds)
    {
        SeekTo(_positionS + deltaSeconds);
        Preview(_positionS);
        var shown = _positionS;
        _ = HidePreviewSoon();
        async Task HidePreviewSoon()
        {
            await Task.Delay(700);
            if (Math.Abs(_positionS - shown) < 5 && _dragFraction is null) _seekPreview.Visibility = Visibility.Collapsed;
        }
    }

    // ---- keys (stable player_page.dart) ----

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        Wake();
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var step = Math.Max(1, _seekStep() / 1000.0);
        switch (e.Key)
        {
            case VirtualKey.Space or VirtualKey.K: TogglePause(); break;
            case VirtualKey.Left or VirtualKey.J: Jump(shift ? -60 : -step); break;
            case VirtualKey.Right or VirtualKey.L: Jump(shift ? 60 : step); break;
            case VirtualKey.Up: _mpv?.SetVolume(_volume.Value + 5); break;
            case VirtualKey.Down: _mpv?.SetVolume(_volume.Value - 5); break;
            case VirtualKey.M: _mpv?.SetMute(_muteIcon.Glyph != "\uE74F"); break;
            case VirtualKey.F: ToggleFullscreen(); break;
            case VirtualKey.Escape:
                if (_windowed is not null) ToggleFullscreen();
                else Close();
                break;
            case >= VirtualKey.Number0 and <= VirtualKey.Number9 when _durationS > 0:
                SeekTo(_durationS * (e.Key - VirtualKey.Number0) / 10.0);
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void TogglePause()
    {
        if (_mpv is null) return;
        _mpv.Paused = !_paused;
        ShowChrome();
    }

    private void ToggleFullscreen()
    {
        if (_windowed is null)
        {
            if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped) return;
            _windowed = AppWindow.Presenter;
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        else
        {
            AppWindow.SetPresenter(_windowed);
            _windowed = null;
        }
        ShowChrome();
    }

    // ---- menus: 倍速, 弹幕, 音轨, 字幕 ----

    private void OpenSpeedMenu(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var current = _mpv?.GetDouble("speed") ?? 1;
        foreach (var s in new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 })
        {
            var row = new ToggleMenuFlyoutItem { Text = $"{s:0.0#}×", IsChecked = Math.Abs(current - s) < 0.01 };
            row.Click += (_, _) => _mpv?.SetSpeed(s);
            menu.Items.Add(row);
        }
        menu.ShowAt((FrameworkElement)sender);
    }

    private void ToggleDanmaku(object sender, RoutedEventArgs e)
    {
        var on = _danmaku.Visibility != Visibility.Visible;
        _danmaku.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _danmakuButton.Background = on ? Brush(0x33FFFFFF) : Brush(0x14FFFFFF);
        _danmakuButton.Foreground = Brush(on ? 0xFFFFFFFF : 0x80FFFFFF);
    }

    private void OpenAudioMenu(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (var t in _mpv?.Tracks().Where(t => t.Type == "audio") ?? [])
        {
            var row = new ToggleMenuFlyoutItem { Text = t.Label, IsChecked = t.Selected };
            row.Click += (_, _) => _mpv?.SelectAudio(t.Id);
            menu.Items.Add(row);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "当前没有音轨", IsEnabled = false });
        menu.ShowAt((FrameworkElement)sender);
    }

    private void OpenSubtitleMenu(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var subs = _mpv?.Tracks().Where(t => t.Type == "sub").ToList() ?? [];
        var off = new ToggleMenuFlyoutItem { Text = "关闭字幕", IsChecked = !subs.Any(t => t.Selected) };
        off.Click += (_, _) => _mpv?.SelectSubtitle(null);
        menu.Items.Add(off);
        foreach (var t in subs)
        {
            var row = new ToggleMenuFlyoutItem { Text = t.Label, IsChecked = t.Selected };
            row.Click += (_, _) => _mpv?.SelectSubtitle(t.Id);
            menu.Items.Add(row);
        }
        if (_stream?.OnlineSubtitles is { } search)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var online = new MenuFlyoutItem { Text = "在线搜索字幕…" };
            var stream = _stream;
            online.Click += (_, _) => _ = SearchOnline(stream, search);
            menu.Items.Add(online);
        }
        menu.ShowAt((FrameworkElement)sender);
    }

    /// <summary>OpenSubtitles / 射手网: pick one, and it is added and shown right away (ASS included).</summary>
    private async Task SearchOnline(ServerStream stream, Func<Task<ServerOnlineSubtitles>> search)
    {
        _status.Text = "正在找字幕…";
        try
        {
            var found = await search();
            if (!ReferenceEquals(_stream, stream)) return;
            if (found.Labels.Count == 0)
            {
                _status.Text = "没找到字幕" + (found.Errors.Count > 0 ? "（" + string.Join("；", found.Errors) + "）" : "");
                return;
            }
            _status.Text = "";
            var list = new ListView { ItemsSource = found.Labels.ToList(), SelectedIndex = 0, MaxHeight = 420 };
            var dialog = new ContentDialog
            {
                Title = "在线字幕", Content = list, PrimaryButtonText = "使用", CloseButtonText = "取消",
                XamlRoot = _root.XamlRoot, RequestedTheme = ElementTheme.Dark,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !ReferenceEquals(_stream, stream)) return;
            _status.Text = "正在下载字幕…";
            var path = await found.Download(Math.Max(0, list.SelectedIndex));
            if (!ReferenceEquals(_stream, stream) || _mpv is null) return;
            _mpv.AddSubtitle(path, select: true);
            _status.Text = "";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (ReferenceEquals(_stream, stream)) _status.Text = "字幕没下载成功：" + EngineTrialSession.Describe(e);
        }
    }

    // ---- reports and closing ----

    private void Report()
    {
        if (_stream is not { } stream || !_loaded) return;
        _ = stream.Progress((long)(_positionS * 1000), _paused);
    }

    private void StopReporting(bool ended)
    {
        if (_stream is not { } stream) return;
        _stream = null;
        _report.Stop();
        ShowSkip(null);
        var at = ended && _durationS > 0 ? _durationS : _positionS;
        _ = stream.Stopped((long)(at * 1000));
    }

    private void Shutdown()
    {
        if (_closed) return;
        StopReporting(ended: false);
        _closed = true;
        _tick.Stop();
        _report.Stop();
        _danmaku.Clock = null;
        var renderer = _renderer;
        var mpv = _mpv;
        _renderer = null;
        _mpv = null;
        // The renderer goes first (it holds mpv's render context), then mpv.
        _ = Task.Run(() =>
        {
            try { renderer?.Dispose(); } catch (Exception e) { System.Diagnostics.Debug.WriteLine($"mpv renderer: {e.GetType().Name}"); }
            try { mpv?.Dispose(); } catch (Exception e) { System.Diagnostics.Debug.WriteLine($"mpv: {e.GetType().Name}"); }
        });
    }

#if DEBUG
    internal UIElement ShotRoot => _root;
    internal void ShotShowChrome() => ShowChrome();

    /// <summary>What the online subtitle search finds for this title (count and failed sources).</summary>
    internal async Task<string> ShotOnlineSubtitles()
    {
        if (_stream?.OnlineSubtitles is not { } search) return "no search";
        try
        {
            var found = await search();
            return $"{found.Labels.Count} found" + (found.Errors.Count > 0 ? "; " + string.Join("; ", found.Errors) : "");
        }
        catch (Exception e) { return $"{e.GetType().Name}: {EngineTrialSession.Describe(e)}"; }
    }

    /// <summary>Runs the transcode fallback as if the original could not be played.</summary>
    internal bool ShotTranscode() => TryTranscode();

    internal bool ShotTranscoded => _transcoded;
    internal string ShotState => $"mpv {(_loaded ? (_paused ? "Paused" : "Playing") : "loading")} at {Clock(_positionS)} of {Clock(_durationS)}; status '{_status.Text}'";

    /// <summary>The colours near the top and bottom of the picture, read back from the GPU (proves mpv draws).</summary>
    internal Task<(uint Top, uint Bottom)?> ShotProbe(string? saveBmp = null) => _renderer?.Probe(saveBmp) ?? Task.FromResult<(uint, uint)?>(null);

#endif
}
#endif
