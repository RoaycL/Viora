#if VIORA_ENGINE
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Viora.WinUI.Mpv;

/// <summary>Live translation and a differently sized secondary line share this surface.
/// The packaged mpv supports independent delays and positions but has just one font scale.</summary>
internal sealed class SubtitleLine : Grid
{
    private readonly TextBlock _label = Line();
    private readonly TextBlock[] _outline = [Line(), Line(), Line(), Line()];
    private static readonly (int X, int Y)[] Corners = [(-1, -1), (-1, 1), (1, -1), (1, 1)];
    private double _border, _shadow;

    private static TextBlock Line() => new()
    {
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 3,
        FontFamily = PlayerUi.Regular, IsTextScaleFactorEnabled = false,
    };

    public SubtitleLine()
    {
        VerticalAlignment = VerticalAlignment.Bottom;
        HorizontalAlignment = HorizontalAlignment.Center;
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        foreach (var block in _outline)
        {
            block.Foreground = PlayerUi.Brush(0xE6000000);
            block.RenderTransform = new TranslateTransform();
            Children.Add(block);
        }
        Children.Add(_label);
    }

    public void ApplyStyle(uint color, bool box, double border, double shadow)
    {
        _label.Foreground = PlayerUi.Brush(color);
        Background = box ? PlayerUi.Brush(0x99000000) : null;
        _border = border;
        _shadow = box ? 0 : shadow;
    }

    public void Hide()
    {
        if (Visibility == Visibility.Collapsed) return;
        Visibility = Visibility.Collapsed;
        foreach (var block in _outline) block.Text = "";
        _label.Text = "";
    }

    // Height in percentage points of the picture. Reserve one line even between cues.
    public double Show(string text, double width, double height, double bottom, double scale)
    {
        if (string.IsNullOrWhiteSpace(text) || height < 1 || width < 1) { Hide(); return 5 * scale; }
        var unit = height / 720;
        var size = Math.Max(1, 28 * scale * unit);
        var available = width * 0.94;
        MaxWidth = available;
        Margin = new Thickness(0, 0, 0, Math.Max(0, height * bottom / 100));
        Visibility = Visibility.Visible;
        _label.FontSize = size;
        _label.Text = text;
        for (int i = 0; i < _outline.Length; i++)
        {
            var block = _outline[i];
            var show = _border > 0 || i == 3 && _shadow > 0;
            block.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;
            var offset = (TranslateTransform)block.RenderTransform;
            offset.X = unit * (Corners[i].X * _border + (i == 3 ? _shadow : 0));
            offset.Y = unit * (Corners[i].Y * _border + (i == 3 ? _shadow : 0));
            block.FontSize = size;
            block.Text = text;
        }
        _label.Measure(new Size(available, height));
        return Math.Max(5 * scale, 100 * _label.DesiredSize.Height / height);
    }
}
#endif
