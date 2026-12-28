#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// The servers kept on the navigation rail (_PinnedServers in lib/ui/nav/side_nav_rail.dart): put there from
// 资源库, one click opens the server. A long press, a right click or the menu key starts taking them off.
internal sealed partial class ShellWindow
{
    private sealed record Pinned(string Id, Button Button, StackPanel Content, Grid Slot, FrameworkElement Logo, Viewbox Glyph, TextBlock Label, Viewbox Remove, ScaleTransform Scale);

    private readonly StackPanel _pinColumn = new();
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _statusDot = new() { Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _pinRule = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly List<Pinned> _pins = [];
    private string _pinsShown = "";
    private bool _pinEditing;
    private long _pinHeldAt = -10_000;
    private Button? _pinDone;
    private TextBlock? _pinDoneText;
    private Storyboard? _pinWiggle;

    /// <summary>The server whose page is on the screen, for the rail's mark.</summary>
    private string? OpenedServer => _enginePage switch
    {
        ServerPage page => page.Server,
        WallPage page => page.Server,
        _ => null,
    };

    /// <summary>The rail from top to bottom, for the arrow keys.</summary>
    private List<Button> RailButtons()
    {
        var all = _nav.Where(n => n.Page != ShellPage.Settings).Select(n => n.Button).ToList();
        if (_pinEditing && _pinDone is { } done) all.Add(done);
        all.AddRange(_pins.Select(p => p.Button));
        all.AddRange(_nav.Where(n => n.Page == ShellPage.Settings).Select(n => n.Button));
        return all;
    }

    private Action? _stopServerStatus;

    // Probes, server edits and parental controls already signal a change. Imports may
    // signal from a worker. Coalesce notifications before reading the latest snapshot.
    private void WatchServerStatus(object sender, RoutedEventArgs args)
    {
        _clockPill.Loaded -= WatchServerStatus;
        if (_exiting) return;
        var engine = Engine;
        var queue = DispatcherQueue;
        int pending = 0;
        void Refresh()
        {
            if (Interlocked.Exchange(ref pending, 1) != 0) return;
            if (!queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                Interlocked.Exchange(ref pending, 0);
                if (_exiting) return;
                try { PaintServerStatus(engine.VisibleServers()); }
                catch (EngineException e)
                {
                    PaintServerStatus([]);
                    AppLog.Write($"operation=serverStatus stage=read outcome=failed errorCode={e.GetType().Name}");
                }
            })) Interlocked.Exchange(ref pending, 0);
        }
        engine.Settings.Changed += Refresh;
        engine.ServersImported += Refresh;
        _stopServerStatus = () =>
        {
            engine.Settings.Changed -= Refresh;
            engine.ServersImported -= Refresh;
        };
    }

    private void PaintServerStatus(ServerRecord[] visible)
    {
        var online = visible.Count(server => server.Lines.Any(line => line.LatencyMs is not null));
        var label = visible.Length == 0 ? "" : $"{online} / {visible.Length} 台服务器在线";
        if (AutomationProperties.GetName(_clockPill) == label) return;
        AutomationProperties.SetName(_clockPill, label);
        ToolTipService.SetToolTip(_clockPill, visible.Length == 0 ? null : label);
        _statusDot.Visibility = visible.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _statusDot.Fill = Brush(online == visible.Length ? PlayerUi.Ok : online == 0 ? 0xFFFF6B6Bu : PlayerUi.Warn);
    }

    /// <summary>Reads the list again; the rows are built anew only when something about them changed.</summary>
    private void RefreshPins()
    {
        if (_exiting) return;
        var servers = Engine.PinnedServers(out var visible);
        PaintServerStatus(visible);
        if (servers.Length == 0) _pinEditing = false;
        var shown = $"{_pinEditing}|" + string.Join("|", servers.Select(s => $"{s.Id}/{s.Kind}/{EngineTrialSession.NameOf(s)}"));
        if (shown == _pinsShown) return;
        _pinsShown = shown;
        var focused = _pins.FindIndex(p => p.Button.FocusState != FocusState.Unfocused);
        _pinWiggle?.Stop();
        _pinWiggle = null;
        _pinColumn.Children.Clear();
        _pins.Clear();
        _pinDone = null;
        if (servers.Length > 0)
        {
            _pinRule.Background = Brush(ShellLayout.RailRule);
            _pinColumn.Children.Add(_pinRule);
            if (_pinEditing) _pinColumn.Children.Add(PinDone());
            foreach (var s in servers) _pinColumn.Children.Add(PinRow(s));
            if (_pinEditing && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) Wiggle();
        }
        Layout();
        if (focused < 0) return;
        var back = _pins.Count > 0 ? _pins[Math.Min(focused, _pins.Count - 1)].Button : SelectedRailButton();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_exiting && back.IsLoaded && back.XamlRoot is { } root && ReferenceEquals(root, _root.XamlRoot))
                back.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        });
    }

    private void EditPins(bool on)
    {
        if (_pinEditing == on) return;
        _pinEditing = on;
        RefreshPins();
    }

    private static Button RailButton() => new()
    {
        Style = (Style)Application.Current.Resources["VioraShellChromeButton"], BorderThickness = new Thickness(0),
        HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center,
    };

    private Button PinDone()
    {
        _pinDoneText = new TextBlock { Text = "完成", FontFamily = ChromeBold, HorizontalAlignment = HorizontalAlignment.Center };
        var button = RailButton();
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.Padding = new Thickness(0);
        button.Content = _pinDoneText;
        AutomationProperties.SetName(button, "完成编辑");
        button.Click += (_, _) => EditPins(false);
        return _pinDone = button;
    }

    private Button PinRow(ServerRecord s)
    {
        var id = s.Id;
        var name = EngineTrialSession.NameOf(s);
        var logo = KindLogo(s.Kind, 30);
        logo.RenderTransform = new RotateTransform();
        logo.RenderTransformOrigin = new Windows.Foundation.Point(.5, .5);
        var glyph = new Viewbox { Child = logo, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        // The red mark at the corner while editing; the whole row takes the server off then.
        var remove = new Viewbox
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Visibility = _pinEditing ? Visibility.Visible : Visibility.Collapsed,
            Child = new Border
            {
                Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = Brush(0xFFE5484D),
                BorderBrush = Brush(0xFF0B0C10), BorderThickness = new Thickness(1.5),
                Child = new Border { Width = 9, Height = 2, CornerRadius = new CornerRadius(1), Background = White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var slot = new Grid { Children = { glyph, remove } };
        var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { slot, label } };
        var scale = new ScaleTransform();
        var button = RailButton();
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.Content = row;
        button.RenderTransformOrigin = new Windows.Foundation.Point(0, .5);
        button.RenderTransform = scale;
        AutomationProperties.SetName(button, _pinEditing ? $"从侧边栏移除 {name}" : name);
        button.Click += (_, _) =>
        {
            if (!_pins.Exists(p => ReferenceEquals(p.Button, button))) return; // a row that was built anew under the press
            if (_pinEditing) Unpin(id);
            else OpenPinned(id);
        };
        // The right button, the menu key and Shift+F10.
        // A finger held down asks for the menu too, right after the hold itself.
        button.ContextRequested += (_, e) => { e.Handled = true; if (Environment.TickCount64 - _pinHeldAt > 1500) EditPins(!_pinEditing); };
        HoldToEdit(button);
        _pins.Add(new Pinned(id, button, row, slot, logo, glyph, label, remove, scale));
        return button;
    }

    /// <summary>The main button (or a finger) held for half a second without moving.</summary>
    private void HoldToEdit(Button button)
    {
        var hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        Windows.Foundation.Point from = default;
        void Hold(object? sender, object args)
        {
            hold.Stop();
            if (_exiting || _pinEditing || !button.IsLoaded || !_pins.Any(pin => pin.Button == button)) return;
            _pinHeldAt = Environment.TickCount64;
            EditPins(true);
        }
        button.Loaded += (_, _) => hold.Tick += Hold;
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            var point = e.GetCurrentPoint(_root);
            if (!point.Properties.IsLeftButtonPressed) return;
            from = point.Position;
            hold.Start();
        }), true);
        button.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            var at = e.GetCurrentPoint(_root).Position;
            if (hold.IsEnabled && Math.Abs(at.X - from.X) + Math.Abs(at.Y - from.Y) > 18) hold.Stop();
        }), true);
        button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => hold.Stop()), true);
        button.PointerCaptureLost += (_, _) => hold.Stop();
        button.Unloaded += (_, _) => { hold.Tick -= Hold; hold.Stop(); };
    }

    /// <summary>Neighbours lean opposite ways, so the column doesn't sway as one.</summary>
    private void Wiggle()
    {
        _pinWiggle = new Storyboard();
        for (var i = 0; i < _pins.Count; i++)
        {
            var lean = new DoubleAnimation
            {
                From = i % 2 == 0 ? -2.9 : 2.9, To = i % 2 == 0 ? 2.9 : -2.9, Duration = TimeSpan.FromMilliseconds(260),
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(lean, _pins[i].Logo.RenderTransform);
            Storyboard.SetTargetProperty(lean, "Angle");
            _pinWiggle.Children.Add(lean);
        }
        _pinWiggle.Begin();
    }

    private void OpenPinned(string id)
    {
        if (Engine.Record(id) is null) { RefreshPins(); return; }
        _mouseFocusedRail = null;
        Engine.Touch(id);
        Show(ShellPage.Library);
        Go(new ServerPage(this, id), deeper: true);
    }

    private void PinServer(string id, string name)
    {
        Engine.Pin(id, true);
        RefreshPins();
        SayOnHome($"已把「{name}」添加到左侧导航栏");
    }

    private void Unpin(string id)
    {
        Engine.Pin(id, false);
        RefreshPins();
    }

    private void LayoutPins(double s, bool expanded)
    {
        _pinColumn.Spacing = ShellLayout.RailRowGap * s;
        _pinRule.Width = ShellLayout.RuleWidth * s;
        _pinRule.Height = s;
        _pinRule.Margin = new Thickness(ShellLayout.RuleLeft * s, 0, 0, 0);
        if (_pinDone is { } done && _pinDoneText is { } text)
        {
            done.Width = ShellLayout.RailRow * s;
            done.Height = 30 * s;
            done.MinHeight = 0;
            done.CornerRadius = new CornerRadius(6 * s);
            text.FontSize = 16 * s;
        }
        foreach (var pin in _pins)
        {
            pin.Button.Height = pin.Slot.Width = pin.Slot.Height = ShellLayout.RailRow * s;
            pin.Button.CornerRadius = new CornerRadius(ShellLayout.RailRowRadius * s);
            pin.Content.Spacing = ShellLayout.RailLabelGap * s;
            pin.Glyph.Width = pin.Glyph.Height = 30 * s;
            pin.Remove.Width = pin.Remove.Height = 20 * s;
            pin.Remove.Margin = new Thickness(4 * s, 4 * s, 0, 0);
            pin.Label.FontSize = ShellLayout.RailLabel * s;
            pin.Label.MaxWidth = (ShellLayout.RailExpanded - 2 * ShellLayout.RailHorizontalPadding - ShellLayout.RailRow - ShellLayout.RailLabelGap - 12) * s;
            pin.Label.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        }
        PaintPins();
    }

    private void PaintPins()
    {
        var opened = OpenedServer;
        if (_pinDone is { } done && _pinDoneText is { } text)
        {
            var on = done.FocusState != FocusState.Unfocused;
            done.Background = on ? White : RailSelected;
            text.Foreground = on ? RailFocusInk : White;
        }
        foreach (var pin in _pins)
        {
            bool active = pin.Id == opened, focused = pin.Button.FocusState != FocusState.Unfocused;
            pin.Button.Background = focused ? White : active ? RailSelected : Neutral;
            pin.Label.Foreground = focused ? RailFocusInk : active ? White : RailIdleInk;
            pin.Label.FontFamily = active ? ChromeBold : BodyFont;
            pin.Scale.ScaleX = pin.Scale.ScaleY = focused ? ShellLayout.RailFocusScale : 1;
        }
    }
}
#endif
