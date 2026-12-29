#if VIORA_ENGINE
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Viora.WinUI.Mpv;
using Windows.UI;

namespace Viora.WinUI;

/// <summary>
/// Server titles play on libmpv (the stable app's engine) when its DLLs ship with the app, in
/// this window over the page they were opened from, as in the stable app; otherwise in the
/// Windows system player's window, as before.
/// </summary>
internal sealed partial class ShellWindow
{
    private MpvPlayerPage? _mpvPage;

    private void OpenServerPlayer(ServerStream stream)
    {
        if (_exiting) { stream.Recorder.Dispose(); return; }
        try
        {
            stream.Activate?.Invoke();
            AttachPlayer(stream);
        }
        catch { stream.Recorder.Dispose(); throw; }
    }

    private void AttachPlayer(ServerStream stream)
    {
        MpvTrace.Write($"open: mpv available {MpvPlayerPage.Available}");
        if (!MpvPlayerPage.Available)
        {
            var player = _playerWindow ?? CreatePlayerWindow();
            player.Activate();
            player.OpenServerStream(stream);
            return;
        }
        if (_mpvPage is not { } page)
        {
            EngineTrial.AppLog.Page(nameof(MpvPlayerPage));
            var host = new PlayerHost(AppWindow, WinRT.Interop.WindowNative.GetWindowHandle(this), () => Engine.Options.SeekSeconds, FramePlayer, ClosePlayerPage);
            page = _mpvPage = new MpvPlayerPage(host, Engine);
            UpdateHomeRotation();
            UpdateCaption();
            // Over every page, under the strip that drags the window.
            Canvas.SetZIndex(page, 50);
            _root.Children.Add(page);
            MpvTrace.Write("page built");
            if (!Watched && Engine.Local(FullscreenOnPlay)) page.FillScreen();
        }
        page.Open(stream);
        HoldDownloads(true);
    }

    /// <summary>The caption buttons come and go with the player's controls; the small window has neither them nor the drag strip.</summary>
    private void FramePlayer(bool buttons, bool small)
    {
        if (_titleDrag is not { } drag) return;
        drag.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
        var bar = AppWindow.TitleBar;
        bar.ButtonForegroundColor = Color.FromArgb(buttons ? (byte)0xB3 : (byte)0, 255, 255, 255);
        bar.ButtonInactiveForegroundColor = Color.FromArgb(buttons ? (byte)0x88 : (byte)0, 255, 255, 255);
    }

    private void ClosePlayerPage()
    {
        if (_mpvPage is not { } page) return;
        _mpvPage = null;
        _root.Children.Remove(page);
        if (_exiting) return;
        UpdateHomeRotation();
        EngineTrial.AppLog.Page(TopRows?.GetType().Name ?? _selected.ToString());
        UpdateCaption();
        HoldDownloads(false);
        (_enginePage as EngineListPage)?.Return();
        FocusContent(FocusState.Programmatic);
        TopDetail?.Refresh();
        RefreshResume();
    }
}
#endif
