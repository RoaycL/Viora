#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI.Mpv;

internal sealed class PlayerRangePeer(FrameworkElement owner, Func<double> maximum, Func<double> value,
    Action<double> set, double step, double largeStep) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
    protected override string GetClassNameCore() => "Slider";
    protected override object GetPatternCore(PatternInterface pattern) =>
        pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
    public bool IsReadOnly => Maximum <= Minimum;
    public double Minimum => 0;
    public double Maximum => Math.Max(0, maximum());
    public double Value => Math.Clamp(value(), Minimum, Maximum);
    public double SmallChange => step;
    public double LargeChange => largeStep;
    public void SetValue(double target)
    {
        if (IsReadOnly) throw new InvalidOperationException("当前不可调整");
        if (!double.IsFinite(target) || target < Minimum || target > Maximum) throw new ArgumentOutOfRangeException(nameof(target));
        set(target);
    }
}

/// <summary>
/// The stable player's timeline: a 6 px rail that grows to 10 under the pointer, buffered and
/// played parts, 片头 / 片尾 edges as dark ticks, a knob and the time under the pointer.
/// </summary>
internal sealed class PlayerSeekBar : Grid
{
    private readonly Canvas _canvas = new() { IsHitTestVisible = false };
    private readonly Rectangle _rail = Bar(0x33FFFFFF), _buffered = Bar(0x59FFFFFF), _played = Bar(0xFFFFFFFF);
    private readonly Ellipse _knob = new()
    {
        Width = 24, Height = 24, Fill = PlayerUi.Brush(0xFFFFFFFF), Stroke = PlayerUi.Brush(0x66000000),
        StrokeThickness = 1.5, Visibility = Visibility.Collapsed,
    };
    private readonly Border _tip;
    private readonly TextBlock _tipText = PlayerUi.Text(20, tabular: true);
    private readonly PreviewThumb _thumb = new(320);
    private readonly List<Rectangle> _marks = [];
    private double _position, _length, _cache;
    private double? _hover, _drag, _shown;
    private IReadOnlyList<double> _markSeconds = [];

    public event Action? DragStarted;
    public event Action<double, bool>? Seek;
    public double KeyboardStep { get; set; } = 10;
    private FrameworkElement? _infoPanel;
    internal FrameworkElement? InfoPanel
    {
        get => _infoPanel;
        set
        {
            if (_infoPanel is not null) _infoPanel.SizeChanged -= PanelResized;
            _infoPanel = value;
            if (value is not null) value.SizeChanged += PanelResized;
            if (_hover is not null || _drag is not null) Draw();
        }
    }

    private void PanelResized(object sender, SizeChangedEventArgs e)
    {
        if (_hover is not null || _drag is not null) Draw();
    }

    public PlayerSeekBar()
    {
        IsTabStop = UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, "播放进度（秒）");
        Height = 44;
        Background = PlayerUi.Brush(0);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
        _tipText.HorizontalAlignment = HorizontalAlignment.Center;
        _tip = new Border
        {
            Width = 120, Padding = new Thickness(10, 5, 10, 5), CornerRadius = new CornerRadius(12),
            BorderBrush = PlayerUi.Brush(0x33FFFFFF), BorderThickness = new Thickness(1),
            Background = PlayerUi.Brush(0xE614161E), Child = _tipText, Visibility = Visibility.Collapsed,
        };
        foreach (var part in new UIElement[] { _rail, _buffered, _played, _knob, _tip, _thumb }) _canvas.Children.Add(part);
        Children.Add(_canvas);
        SizeChanged += (_, _) => Draw();
        _thumb.SizeChanged += (_, _) => Draw(); // its height follows the picture
        PointerMoved += (_, e) => { var f = At(e); if (_drag is not null) _drag = f; _hover = f; Draw(); };
        PointerExited += (_, _) => { _hover = null; Draw(); };
        PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (_length <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (!CapturePointer(e.Pointer)) return;
            DragStarted?.Invoke();
            _drag = At(e);
            Draw();
        };
        PointerReleased += (_, e) =>
        {
            e.Handled = true;
            if (_drag is null) return;
            var f = At(e);
            _drag = null;
            ReleasePointerCapture(e.Pointer);
            if (_length <= 0) { Draw(); return; }
            _position = f * _length;
            Draw();
            Seek?.Invoke(_position, e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift));
        };
        PointerCaptureLost += (_, _) => { if (_drag is null) return; _drag = null; Draw(); };
    }

    public void CancelDrag()
    {
        if (_drag is null) return;
        _drag = _hover = null;
        ReleasePointerCaptures();
        Draw();
    }

    private static Rectangle Bar(uint color) => new() { Fill = PlayerUi.Brush(color) };

    private double At(PointerRoutedEventArgs e) => ActualWidth > 0 ? Math.Clamp(e.GetCurrentPoint(this).Position.X / ActualWidth, 0, 1) : 0;

    public void Show(double position, double length, double cache)
    {
        if (position == _position && length == _length && cache == _cache) return;
        var previous = _position;
        var durationChanged = length != _length;
        _position = position;
        _length = length;
        _cache = cache;
        if ((long)position != (long)previous || durationChanged)
        {
            AutomationProperties.SetHelpText(this, $"当前 {PlayerRules.Clock(position)}，总时长 {PlayerRules.Clock(length)}。左右键跳转，Ctrl+G 精确定位，F6 调节音量，Esc 返回");
            if (FocusState == FocusState.Keyboard)
                FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, previous, position);
        }
        Draw();
    }

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new PlayerRangePeer(this, () => _length, () => _position, at => Seek?.Invoke(at, true), KeyboardStep, 60);

    /// <summary>Pictures over the pointer; null: only the time.</summary>
    public PlayerPreview? Preview
    {
        get => _thumb.Source;
        set { _thumb.Source = value; _shown = null; Draw(); }
    }

    /// <summary>Seconds where a 片头 or 片尾 starts or ends.</summary>
    public void Mark(IReadOnlyList<double> seconds)
    {
        _markSeconds = seconds;
        foreach (var old in _marks) _canvas.Children.Remove(old);
        _marks.Clear();
        for (int i = 0; i < seconds.Count; i++)
        {
            var mark = new Rectangle { Width = 3, Fill = PlayerUi.Brush(PlayerUi.Ink) };
            _marks.Add(mark);
            _canvas.Children.Insert(_canvas.Children.IndexOf(_knob), mark);
        }
        Draw();
    }

    private void Draw()
    {
        var width = ActualWidth;
        if (width <= 0) { _thumb.Hide(); _shown = null; return; }
        double F(double s) => _length > 0 ? Math.Clamp(s / _length, 0, 1) : 0;
        var thick = _length > 0 && (_drag ?? _hover) is not null;
        var h = thick ? 10.0 : 6.0;
        var played = _drag ?? F(_position);
        void Lay(Rectangle bar, double to)
        {
            bar.Width = width * to;
            bar.Height = h;
            bar.RadiusX = bar.RadiusY = h / 2;
            Canvas.SetTop(bar, (44 - h) / 2);
        }
        Lay(_rail, 1);
        Lay(_buffered, F(_cache));
        Lay(_played, played);
        for (int i = 0; i < _marks.Count; i++)
        {
            var f = F(_markSeconds[i]);
            _marks[i].Visibility = f is > 0 and < 1 ? Visibility.Visible : Visibility.Collapsed;
            _marks[i].Height = h;
            Canvas.SetLeft(_marks[i], f * width - 1.5);
            Canvas.SetTop(_marks[i], (44 - h) / 2);
        }
        _knob.Visibility = _tip.Visibility = thick ? Visibility.Visible : Visibility.Collapsed;
        if (!thick) { _thumb.Hide(); _shown = null; return; }
        Canvas.SetLeft(_knob, played * width - _knob.Width / 2);
        Canvas.SetTop(_knob, (44 - _knob.Height) / 2);
        var over = _drag ?? _hover!.Value;
        _tipText.Text = EngineTrial.PlayerRules.Clock(over * _length);
        _tip.Measure(new Windows.Foundation.Size(120, 100));
        var top = 44 - 46 - _tip.DesiredSize.Height;
        Canvas.SetTop(_tip, top);
        // Keep the frame and timestamp together to the left of either side panel
        // only when it reaches down into the preview. Seek still uses the full rail.
        var space = width;
        var previewTop = _thumb.Source is null ? top : top - 6 - _thumb.Height;
        if (IsLoaded && InfoPanel is { IsLoaded: true, Visibility: Visibility.Visible, ActualWidth: > 0 } panel &&
            panel.XamlRoot == XamlRoot)
        {
            var bottomLeft = panel.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point(0, panel.ActualHeight));
            if (bottomLeft.Y > previewTop - 12) space = Math.Min(width, bottomLeft.X - 12);
        }
        if (_thumb.Source is null || space < _thumb.Width)
        {
            _thumb.Hide();
            _shown = null;
            Canvas.SetLeft(_tip, Math.Clamp(over * width - 60, 0, Math.Max(0, space - 120)));
            return;
        }
        var left = Math.Clamp(over * width - _thumb.Width / 2, 0, space - _thumb.Width);
        Canvas.SetLeft(_thumb, left);
        Canvas.SetTop(_thumb, previewTop);
        Canvas.SetLeft(_tip, left + (_thumb.Width - 120) / 2);
        // The bar is drawn anew four times a second while it plays: only a new place asks for a picture.
        if (_shown == over) return;
        _shown = over;
        _thumb.Show(over * _length);
    }

#if DEBUG
    /// <summary>Draws the bar as if the pointer were at this fraction (screenshots).</summary>
    internal void ShotHover(double? fraction) { _hover = fraction; Draw(); }
#endif
}

/// <summary>
/// A slider in the stable player's look: the volume (upright, 150 tall, amber past 100%) and the
/// adjust panel (520 wide, filled from zero).
/// </summary>
internal sealed class PlayerSlider : Grid
{
    private double _volumePercent;
    public void EnableVolumeKeys()
    {
        IsTabStop = UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, "音量（百分比）");
        AutomationProperties.SetHelpText(this, "方向键每次调节 5%，Home 静音，End 恢复 100%，Esc 返回");
    }

    protected override AutomationPeer OnCreateAutomationPeer() => IsTabStop
        ? new PlayerRangePeer(this, () => PlayerRules.MaxVolume * 100, () => _volumePercent, v => Moved?.Invoke(v / 100), 5, 10)
        : base.OnCreateAutomationPeer();

    private readonly Rectangle _rail, _fill;
    private readonly Ellipse _knob;
    private readonly double _width, _knobSize;
    private readonly double _zero;
    private readonly bool _upright;
    private bool _dragging;

    public bool Dragging => _dragging;
    /// <summary>The drag is over, also when the pointer was taken away.</summary>
    public event Action? Released;

    /// <summary>0–1 along the rail, while dragging and on a click.</summary>
    public event Action<double>? Moved;
    /// <summary>One wheel step up (+1) or down (-1).</summary>
    public event Action<int>? Wheel;

    public PlayerSlider(double width, double height, double rail, double knob, double zero = 0, bool upright = false)
    {
        _width = width;
        _knobSize = knob;
        _zero = zero;
        _upright = upright;
        Width = upright ? height : width;
        Height = upright ? width : height;
        Background = PlayerUi.Brush(0);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
        _rail = new Rectangle { Height = rail, RadiusX = 3, RadiusY = 3, Fill = PlayerUi.Brush(0x4DFFFFFF), IsHitTestVisible = false };
        _fill = new Rectangle
        {
            Height = rail, RadiusX = 3, RadiusY = 3, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
        };
        _knob = new Ellipse { Width = knob, Height = knob, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
        if (upright)
        {
            (_rail.Width, _rail.Height) = (rail, width);
            (_fill.Width, _fill.Height) = (rail, 0);
            _rail.HorizontalAlignment = _fill.HorizontalAlignment = _knob.HorizontalAlignment = HorizontalAlignment.Center;
            _fill.VerticalAlignment = _knob.VerticalAlignment = VerticalAlignment.Bottom;
        }
        Children.Add(_rail);
        if (zero > 0)
            Children.Add(new Rectangle
            {
                Width = 2, Height = 16, Fill = PlayerUi.Brush(0x99FFFFFF), HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(width * zero - 1, 0, 0, 0), IsHitTestVisible = false,
            });
        Children.Add(_fill);
        Children.Add(_knob);
        PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _dragging = CapturePointer(e.Pointer);
            Moved?.Invoke(At(e));
        };
        PointerMoved += (_, e) => { if (_dragging) Moved?.Invoke(At(e)); };
        PointerReleased += (_, e) => { e.Handled = true; ReleasePointerCapture(e.Pointer); Drop(); };
        PointerCaptureLost += (_, _) => Drop();
        PointerWheelChanged += (_, e) => { e.Handled = true; Wheel?.Invoke(PlayerUi.Wheel(e, this)); };
    }

    private void Drop()
    {
        if (!_dragging) return;
        _dragging = false;
        Released?.Invoke();
    }

    private double At(PointerRoutedEventArgs e)
    {
        var at = e.GetCurrentPoint(this).Position;
        return Math.Clamp(_upright ? 1 - at.Y / _width : at.X / _width, 0, 1);
    }

    public void Show(double fraction, uint fill, uint knob)
    {
        var previous = _volumePercent;
        _volumePercent = Math.Round(fraction * 100);
        if (IsLoaded && IsTabStop && previous != _volumePercent)
            FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, previous, _volumePercent);
        fraction = Math.Clamp(fraction, 0, 1);
        double from = Math.Min(fraction, _zero), to = Math.Max(fraction, _zero);
        _fill.Fill = PlayerUi.Brush(fill);
        _knob.Fill = PlayerUi.Brush(knob);
        if (_upright)
        {
            _fill.Height = _width * to;
            _knob.Margin = new Thickness(0, -_knobSize, 0, _width * fraction - _knobSize / 2);
            return;
        }
        _fill.Margin = new Thickness(_width * from, 0, 0, 0);
        _fill.Width = _width * (to - from);
        _knob.Margin = new Thickness(_width * fraction - _knobSize / 2, 0, -_knobSize, 0);
    }
}

/// <summary>One thing the slider panel adjusts, with the stable app's range, steps and wording.</summary>
internal sealed record AdjustSpec(string Title, double Min, double Max, double Fine, double Coarse, Func<double, string> Format, string Hint)
{
    public static readonly AdjustSpec SubtitleLift = new("字幕位置", 0, 60, 1, 5, v => v == 0 ? "默认" : $"上移 {Math.Round(v)}%",
        "拖动滑块，或用 ← → 微调 1%、↑ ↓ 调 5%，回车完成");
    public static readonly AdjustSpec SubtitleDelay = new("字幕延迟", -10, 10, 0.1, 1, v => EngineTrial.PlayerRules.Shift(v, "推后", "提前"),
        "拖动滑块，或用 ← → 微调 0.1 秒、↑ ↓ 调 1 秒，回车完成");
    public static readonly AdjustSpec DanmakuShift = new("弹幕时间", -30, 30, 0.1, 1, v => EngineTrial.PlayerRules.Shift(v, "延后", "提前"),
        "拖动滑块，或用 ← → 微调 0.1 秒、↑ ↓ 调 1 秒，回车完成");
    public static readonly AdjustSpec AudioDelay = new("音画同步", -3, 3, 0.05, 0.25, EngineTrial.PlayerRules.AudioDelay,
        "声音比画面慢就往「提前」调。拖动滑块，或用 ← → 微调 50 毫秒、↑ ↓ 调 250 毫秒，回车完成");

    /// <summary>On the fine grid and in range, without 0.30000000000000004.</summary>
    public double Snap(double v) => Math.Clamp(Math.Round(Min + Math.Round((v - Min) / Fine) * Fine, 6), Min, Max);
}

/// <summary>The slider panel in the upper middle: value, slider, 「恢复默认」, 「完成」. Changes apply at once.</summary>
internal sealed class PlayerAdjuster : Grid
{
    private readonly AdjustSpec _spec;
    private readonly Action<double> _changed;
    private readonly Action<double> _done;
    private readonly PlayerSlider _slider;
    private readonly TextBlock _text = PlayerUi.Text(28, bold: true, tabular: true);
    private readonly Border _glass;
    private readonly Border? _subtitlePreview;
    private readonly double _subtitleScale;
    private double _value;

    public PlayerAdjuster(AdjustSpec spec, double value, Action<double> changed, Action<double> done, double subtitleScale)
    {
        _spec = spec;
        _changed = changed;
        _done = done;
        _value = spec.Snap(value);
        Background = PlayerUi.Brush(0);
        if (spec == AdjustSpec.SubtitleLift)
        {
            _subtitleScale = subtitleScale;
            var sample = PlayerUi.Text(32, color: 0xE6FFFFFF);
            sample.Text = "字幕显示在这里";
            sample.HorizontalAlignment = HorizontalAlignment.Center;
            _subtitlePreview = new Border
            {
                IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Bottom, Child = sample,
                Background = PlayerUi.Brush(0x335B8CFF), BorderBrush = PlayerUi.Brush(0xCC8FB0FF),
                BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(14),
            };
            Children.Add(_subtitlePreview);
        }
        double F(double v) => (v - spec.Min) / (spec.Max - spec.Min);
        _slider = new PlayerSlider(520, 44, 6, 22, spec.Min < 0 ? F(0) : 0);
        _slider.Moved += f => Set(spec.Min + f * (spec.Max - spec.Min));
        _slider.Wheel += way => Set(_value + way * spec.Fine);
        var title = PlayerUi.Text(22, color: PlayerUi.TextSecondary);
        title.Text = spec.Title;
        // Keep the gap on the slider's centre line even as the numeric value changes.
        var heading = new Grid { ColumnSpacing = 16 };
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        title.HorizontalAlignment = HorizontalAlignment.Right;
        _text.HorizontalAlignment = HorizontalAlignment.Left;
        SetColumn(_text, 1);
        heading.Children.Add(title);
        heading.Children.Add(_text);
        var hint = PlayerUi.Text(16, color: PlayerUi.TextTertiary);
        hint.Text = spec.Hint;
        hint.TextWrapping = TextWrapping.Wrap;
        hint.MaxWidth = 620;
        var column = new StackPanel
        {
            Children =
            {
                heading,
                Centered(_slider, 14),
                Centered(hint, 8),
                Centered(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 12,
                    Children = { PlayerUi.Pill("恢复默认", false, () => Set(0)), PlayerUi.Pill("完成", true, Finish) },
                }, 14),
            },
        };
        _glass = PlayerUi.Frost(PlayerUi.Glass(24, new Thickness(32, 24, 32, 20), column));
        _glass.HorizontalAlignment = HorizontalAlignment.Center;
        _glass.VerticalAlignment = VerticalAlignment.Top;
        Children.Add(_glass);
        // Alignment(0, -0.62): the free height above the panel is 19% of what is left over.
        SizeChanged += (_, _) => Place();
        _glass.SizeChanged += (_, _) => Place();
        PointerPressed += (_, e) => { e.Handled = true; if (ReferenceEquals(e.OriginalSource, this)) Finish(); };
        Tapped += (_, e) => e.Handled = true;
        Show();
    }

    private static FrameworkElement Centered(FrameworkElement view, double above)
    {
        view.HorizontalAlignment = HorizontalAlignment.Center;
        view.Margin = new Thickness(0, above, 0, 0);
        return view;
    }

    private void Place()
    {
        var height = _glass.ActualHeight;
        var top = Math.Max(0, (ActualHeight - height) * 0.19);
        if (_subtitlePreview?.Child is TextBlock sample && ActualWidth > 0 && ActualHeight > 0)
        {
            // Keep two lines visible even between cues or when no subtitle track is selected.
            var scale = Math.Sqrt(Math.Min(1, ActualWidth * ActualHeight / (1920 * 1080)));
            var font = 32 * scale * _subtitleScale;
            var band = Math.Min(ActualHeight, font * 3.2);
            var bottom = Math.Clamp(24 * scale + ActualHeight * _value / 100 - font * 0.3, 0, ActualHeight - band);
            sample.FontSize = font;
            _subtitlePreview.Height = band;
            _subtitlePreview.Margin = new Thickness(ActualWidth * 0.12, 0, ActualWidth * 0.12, bottom);

            // A high subtitle position or large type can lift the sample behind the controls.
            var roomAbove = ActualHeight - bottom - band - height - 12;
            top = roomAbove >= 0 ? Math.Min(top, roomAbove)
                : bottom >= height + 12 ? ActualHeight - bottom + 12 : 0;
        }
        _glass.Margin = new Thickness(0, top, 0, 0);
    }

    private void Set(double v)
    {
        v = _spec.Snap(v);
        if (v == _value) return;
        _value = v;
        Show();
        _changed(v);
    }

    private void Show()
    {
        _text.Text = _spec.Format(_value);
        _slider.Show((_value - _spec.Min) / (_spec.Max - _spec.Min), 0xFF5B8CFF, 0xFFFFFFFF);
        Place();
    }

    public void Finish() => _done(_value);

    /// <summary>True when the panel used the key; the player's other shortcuts go on working.</summary>
    public bool Key(Windows.System.VirtualKey key)
    {
        switch (key)
        {
            case Windows.System.VirtualKey.Right: Set(_value + _spec.Fine); return true;
            case Windows.System.VirtualKey.Left: Set(_value - _spec.Fine); return true;
            case Windows.System.VirtualKey.Up: Set(_value + _spec.Coarse); return true;
            case Windows.System.VirtualKey.Down: Set(_value - _spec.Coarse); return true;
            case Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Back or Windows.System.VirtualKey.GoBack:
                Finish();
                return true;
            default: return false;
        }
    }
}
#endif
