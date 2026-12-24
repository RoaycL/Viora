#if VIORA_ENGINE
using Microsoft.UI.Xaml.Controls;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI;

// Media servers run on the Rust engine (native/engine). The shell keeps its pages and
// opens the server window for 首页 / 资源库 / 观看记录 / 收藏 / 搜索.
internal sealed partial class ShellWindow
{
    private EngineTrialWindow? _engineWindow;

    private static EngineMode? EngineModeFor(ShellPage page) => page switch
    {
        ShellPage.Home or ShellPage.Library => EngineMode.Library,
        ShellPage.History => EngineMode.History,
        ShellPage.Favorites => EngineMode.Favorites,
        ShellPage.Search => EngineMode.Search,
        _ => null,
    };

    private void AddEngineEntry(ShellPage page)
    {
        if (EngineModeFor(page) is not { } mode) return;
        var button = new Button
        {
            Content = mode switch
            {
                EngineMode.History => "服务器观看记录（继续观看和最近播放）",
                EngineMode.Favorites => "服务器上的收藏",
                EngineMode.Search => "搜索服务器上的片子",
                _ => "媒体服务器（Emby / Jellyfin / Plex / 飞牛）",
            },
            FontFamily = BodyFont,
        };
        button.Click += (_, _) => OpenEngine(mode);
        _view.Children.Add(button);
        _pageFocus ??= button;
    }

    private void OpenEngine(EngineMode mode)
    {
        _engineWindow?.Close();
        var window = new EngineTrialWindow(mode);
        _engineWindow = window;
        window.Closed += (_, _) => { if (_engineWindow == window) _engineWindow = null; };
        window.Activate();
    }
}
#endif
