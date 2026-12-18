using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private AppWindowPresenter? _windowedPresenter;
    private bool IsLocalFullscreen => _windowedPresenter is not null &&
        AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void TogglePlayerFullscreen(object sender, RoutedEventArgs args)
    {
        if (HasLocalOverlay) HandleWindowKey(Windows.System.VirtualKey.F, repeat: false);
    }

    private void ChangeLocalFullscreen(bool full)
    {
        if (_closed) return;
        if (full)
        {
            if (_windowedPresenter is not null || AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped) return;
            var previous = AppWindow.Presenter;
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            _windowedPresenter = previous;
        }
        else
        {
            if (_windowedPresenter is not { } previous) return;
            AppWindow.SetPresenter(previous);
            _windowedPresenter = null;
        }
        bool active = IsLocalFullscreen;
        string label = active ? "退出全屏" : "全屏";
        AutomationProperties.SetName(PlayerFullscreen, label);
        ToolTipService.SetToolTip(PlayerFullscreen, label + "（F）");
        PlayerFullscreenSymbol.Glyph = active ? "\uE73F" : "\uE740";
        // Keep our viewport, subtitles, volume, position and timeline in the same Wnd.
        ShowPlayerChrome();
    }
}
