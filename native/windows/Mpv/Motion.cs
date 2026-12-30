#if VIORA_ENGINE
using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace Viora.WinUI.Mpv;

/// <summary>
/// Viora's motion, the same on Android (TvUi.kt, Motion): things arrive slowly and leave quickly,
/// colours fade instead of jumping, a press squeezes and springs back. With the system's
/// animations off every helper puts things where they end up at once.
/// </summary>
internal static class Motion
{
    /// <summary>Hover and colour changes.</summary>
    public static readonly TimeSpan Micro = TimeSpan.FromMilliseconds(120);
    /// <summary>Focus, sliders, switches, icon swaps.</summary>
    public static readonly TimeSpan Standard = TimeSpan.FromMilliseconds(240);
    /// <summary>Popups and pages coming in.</summary>
    public static readonly TimeSpan Enter = TimeSpan.FromMilliseconds(300);
    /// <summary>Popups and pages going away.</summary>
    public static readonly TimeSpan Exit = TimeSpan.FromMilliseconds(150);
    /// <summary>A press springing back.</summary>
    public static readonly TimeSpan Spring = TimeSpan.FromMilliseconds(380);

    private static readonly Windows.UI.ViewManagement.UISettings Settings = new();

    /// <summary>False when Windows is set to show fewer animations.</summary>
    public static bool On
    {
        get
        {
            try { return Settings.AnimationsEnabled; }
            catch (Exception) { return true; }
        }
    }

    private static EasingFunctionBase Ease() => new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
    private static EasingFunctionBase ExitEase() => new CubicEase { EasingMode = EasingMode.EaseIn };
    private static EasingFunctionBase Springy() => new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };

    private sealed class Turn { public int Value; }
    private static readonly ConditionalWeakTable<UIElement, Turn> Turns = new();

    private readonly record struct Step(DependencyObject Target, string Path, double To, Action<double> Set);

    /// <summary>The element's own transform for motion; null when something else already owns it.</summary>
    private static CompositeTransform? Own(UIElement e)
    {
        if (e.RenderTransform is CompositeTransform mine) return mine;
        if (e.RenderTransform is not null and not MatrixTransform) return null;
        var t = new CompositeTransform();
        e.RenderTransform = t;
        e.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        return t;
    }

    /// <summary>
    /// Runs <paramref name="steps"/> together. A newer run on the same element takes over from where
    /// this one is; at the end the values stay set and the storyboard lets go of them.
    /// </summary>
    private static void Play(UIElement key, TimeSpan duration, EasingFunctionBase ease, Action? done, params Step[] steps)
    {
        var turn = Turns.GetOrCreateValue(key);
        var mine = ++turn.Value;
        if (!On)
        {
            foreach (var s in steps) s.Set(s.To);
            done?.Invoke();
            return;
        }
        var board = new Storyboard();
        foreach (var s in steps)
        {
            var a = new DoubleAnimation { To = s.To, Duration = duration, EasingFunction = ease, EnableDependentAnimation = false };
            Storyboard.SetTarget(a, s.Target);
            Storyboard.SetTargetProperty(a, s.Path);
            board.Children.Add(a);
        }
        board.Completed += (_, _) =>
        {
            if (turn.Value != mine) return;
            foreach (var s in steps) s.Set(s.To);
            board.Stop();
            done?.Invoke();
        };
        board.Begin();
    }

    private static Step Fade(UIElement e, double to) => new(e, "Opacity", to, v => e.Opacity = v);
    private static Step ScaleX(CompositeTransform t, double to) => new(t, "ScaleX", to, v => t.ScaleX = v);
    private static Step ScaleY(CompositeTransform t, double to) => new(t, "ScaleY", to, v => t.ScaleY = v);
    private static Step MoveX(CompositeTransform t, double to) => new(t, "TranslateX", to, v => t.TranslateX = v);
    private static Step MoveY(CompositeTransform t, double to) => new(t, "TranslateY", to, v => t.TranslateY = v);

    /// <summary>Hover colours of <paramref name="surface"/> fade instead of jumping (solid colours only).</summary>
    public static void Soften(Border surface) => surface.BackgroundTransition = new BrushTransition { Duration = Micro };

    /// <summary>Hover colours of <paramref name="surface"/> fade instead of jumping (solid colours only).</summary>
    public static void Soften(Panel surface) => surface.BackgroundTransition = new BrushTransition { Duration = Micro };

    /// <summary>A layer that fades in and out over <see cref="Micro"/> whenever its opacity is set.</summary>
    public static T Fading<T>(T layer) where T : UIElement
    {
        layer.OpacityTransition = new ScalarTransition { Duration = Micro };
        return layer;
    }

    /// <summary>
    /// <paramref name="target"/> (the button's face by default) squeezes to 95 % while
    /// <paramref name="button"/> is held, by pointer or by Space/Enter, and springs back on release.
    /// </summary>
    public static void Press(Control button, UIElement? target = null, Func<double>? rest = null, double depth = 0.95)
    {
        UIElement? face = target ?? (button as ContentControl)?.Content as UIElement;
        if (face is null) return;
        var held = false;
        void Down()
        {
            if (held || !button.IsEnabled || Own(face) is not { } t) return;
            held = true;
            var to = (rest?.Invoke() ?? 1) * depth;
            Play(face, TimeSpan.FromMilliseconds(90), Ease(), null, ScaleX(t, to), ScaleY(t, to));
        }
        void Up()
        {
            if (!held || Own(face) is not { } t) return;
            held = false;
            var to = rest?.Invoke() ?? 1;
            Play(face, Spring, Springy(), null, ScaleX(t, to), ScaleY(t, to));
        }
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Down()), true);
        button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Up()), true);
        button.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => Up()), true);
        button.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => Up()), true);
        button.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) => { if (e.Key is VirtualKey.Space or VirtualKey.Enter && !e.KeyStatus.WasKeyDown) Down(); }), true);
        button.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) => { if (e.Key is VirtualKey.Space or VirtualKey.Enter) Up(); }), true);
        button.LostFocus += (_, _) => Up();
    }

    /// <summary>Grows or shrinks <paramref name="view"/> to <paramref name="to"/> (hover growth).</summary>
    public static void Scale(UIElement view, double to)
    {
        if (Own(view) is { } t) Play(view, Standard, Ease(), null, ScaleX(t, to), ScaleY(t, to));
    }

    /// <summary>
    /// A popup arrives: <paramref name="shade"/> (the dimmed page, may be the popup itself) fades in
    /// and <paramref name="surface"/> grows from 94 % and rises <paramref name="rise"/> pixels.
    /// </summary>
    public static void PopIn(UIElement surface, UIElement? shade = null, double rise = 14, double originY = 0.5)
    {
        if (shade is not null && !ReferenceEquals(shade, surface))
        {
            shade.Opacity = On ? 0 : 1;
            Play(shade, Enter, Ease(), null, Fade(shade, 1));
        }
        if (Own(surface) is not { } t)
        {
            surface.Opacity = On ? 0 : 1;
            Play(surface, Enter, Ease(), null, Fade(surface, 1));
            return;
        }
        surface.RenderTransformOrigin = new Windows.Foundation.Point(0.5, originY);
        if (On)
        {
            surface.Opacity = 0;
            (t.ScaleX, t.ScaleY, t.TranslateY) = (0.94, 0.94, rise);
        }
        Play(surface, Enter, Ease(), null, Fade(surface, 1), ScaleX(t, 1), ScaleY(t, 1), MoveY(t, 0));
    }

    /// <summary>A popup leaves, quicker than it came; <paramref name="done"/> takes it away.</summary>
    public static void PopOut(UIElement surface, Action done, UIElement? shade = null)
    {
        surface.IsHitTestVisible = false;
        if (shade is not null && !ReferenceEquals(shade, surface))
        {
            shade.IsHitTestVisible = false;
            Play(shade, Exit, ExitEase(), null, Fade(shade, 0));
        }
        if (Own(surface) is { } t) Play(surface, Exit, ExitEase(), done, Fade(surface, 0), ScaleX(t, 0.97), ScaleY(t, 0.97), MoveY(t, 8));
        else Play(surface, Exit, ExitEase(), done, Fade(surface, 0));
    }

    /// <summary>A page comes in from the side it belongs to: <paramref name="from"/> &gt; 0 is a page opened over this one.</summary>
    public static void PageIn(UIElement page, double from)
    {
        if (Own(page) is not { } t)
        {
            page.Opacity = On ? 0 : 1;
            Play(page, Enter, Ease(), null, Fade(page, 1));
            return;
        }
        if (On)
        {
            page.Opacity = 0;
            t.TranslateX = from;
        }
        Play(page, Enter, Ease(), null, Fade(page, 1), MoveX(t, 0));
    }

    /// <summary>A switch's knob slides to <paramref name="x"/> with a small overshoot.</summary>
    public static void Slide(UIElement knob, double x)
    {
        if (Own(knob) is { } t) Play(knob, Spring, Springy(), null, MoveX(t, x));
    }

    /// <summary>A page slides back towards <paramref name="to"/> and fades; <paramref name="done"/> takes it away.</summary>
    public static void PageOut(UIElement page, double to, Action done)
    {
        page.IsHitTestVisible = false;
        if (Own(page) is { } t) Play(page, Exit, ExitEase(), done, Fade(page, 0), MoveX(t, to));
        else Play(page, Exit, ExitEase(), done, Fade(page, 0));
    }

    /// <summary>Fades <paramref name="view"/> in from nothing.</summary>
    public static void FadeIn(UIElement view, TimeSpan? duration = null)
    {
        if (On) view.Opacity = 0;
        Play(view, duration ?? Standard, Ease(), null, Fade(view, 1));
    }

    /// <summary>A note rises in from below; a new one while it shows only nudges it.</summary>
    public static void NoteIn(UIElement note, bool showing)
    {
        if (Own(note) is not { } t) { FadeIn(note); return; }
        if (showing)
        {
            if (On) (t.ScaleX, t.ScaleY) = (1.04, 1.04);
            Play(note, Spring, Springy(), null, Fade(note, 1), ScaleX(t, 1), ScaleY(t, 1), MoveY(t, 0));
            return;
        }
        if (On)
        {
            note.Opacity = 0;
            (t.ScaleX, t.ScaleY, t.TranslateY) = (0.96, 0.96, 26);
        }
        Play(note, Enter, Ease(), null, Fade(note, 1), ScaleX(t, 1), ScaleY(t, 1), MoveY(t, 0));
    }

    /// <summary>A note sinks away; <paramref name="done"/> hides or removes it.</summary>
    public static void NoteOut(UIElement note, Action done)
    {
        if (Own(note) is { } t) Play(note, Exit, ExitEase(), done, Fade(note, 0), MoveY(t, 12), ScaleX(t, 0.98), ScaleY(t, 0.98));
        else Play(note, Exit, ExitEase(), done, Fade(note, 0));
    }

    /// <summary>A state turning on (收藏, 已下载): the icon pops once.</summary>
    public static void Pop(UIElement icon)
    {
        if (Own(icon) is not { } t || !On) return;
        (t.ScaleX, t.ScaleY) = (0.6, 0.6);
        Play(icon, TimeSpan.FromMilliseconds(420), Springy(), null, ScaleX(t, 1), ScaleY(t, 1));
    }
}
#endif
