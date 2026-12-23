using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Shapes;

namespace Viora.WinUI;

public sealed partial class SessionHistoryHeading : UserControl
{
    private FrameworkElement? _shell;

    public SessionHistoryHeading()
    {
        InitializeComponent();
        // Reuse the existing licensed Material History outline; never read a device or a media file.
        var icon = (Microsoft.UI.Xaml.Shapes.Path)((DataTemplate)Application.Current.Resources["VioraRailHistory"]).LoadContent();
        icon.SetBinding(Shape.FillProperty, new Binding { Source = Explanation, Path = new PropertyPath("Foreground") });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        Glyph.Child = icon;
        Loaded += (_, _) =>
        {
            if (XamlRoot.Content is not FrameworkElement root) return;
            _shell = root;
            root.SizeChanged += OnResize;
            Fit();
        };
        Unloaded += (_, _) =>
        {
            if (_shell is { } root) root.SizeChanged -= OnResize;
            _shell = null;
        };
    }

    internal void ShowEmpty(bool empty)
    {
        OrdinaryTitle.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyScroll.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty) Fit();
    }

    private void OnResize(object sender, SizeChangedEventArgs args) => Fit();

    private void Fit()
    {
        if (EmptyScroll.Visibility != Visibility.Visible || _shell is not { ActualWidth: > 0 } shell) return;
        double s = ShellLayout.Scale(shell.ActualWidth);
        EmptyScroll.MaxHeight = Math.Max(0, shell.ActualHeight - ShellLayout.PageTop * s);
        TitleRun.FontSize = 48 * s;
        HeaderGap.Width = 20 * s;
        CountRun.FontSize = 20 * s;
        // _CollectionScaffold: 40 after the header, then EmptyHint.top = 80.
        Hint.Margin = new Thickness(0, 120 * s, 0, 0);
        Hint.MaxWidth = 720 * s;
        Disc.Width = Disc.Height = 120 * s;
        Disc.CornerRadius = new CornerRadius(60 * s);
        Disc.BorderThickness = new Thickness(s);
        Glyph.Width = Glyph.Height = 56 * s;
        EmptyTitle.Margin = new Thickness(0, 28 * s, 0, 0);
        EmptyTitle.FontSize = 32 * s;
        Explanation.Margin = new Thickness(0, 12 * s, 0, 0);
        Explanation.FontSize = 22 * s;
        // Let system-scaled text wrap and expand rather than clipping a fixed-height line.
    }
}
