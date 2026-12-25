#if VIORA_ENGINE
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

/// <summary>
/// Server titles play on libmpv (the stable app's engine) when its DLLs ship with the
/// app; otherwise in the Windows system player window, as before.
/// </summary>
internal sealed partial class ShellWindow
{
    private MpvPlayerWindow? _mpvWindow;

    private void OpenServerPlayer(ServerStream stream)
    {
        MpvTrace.Write($"open: mpv available {MpvPlayerWindow.Available}");
        if (MpvPlayerWindow.Available)
        {
            var window = _mpvWindow;
            if (window is null)
            {
                window = new MpvPlayerWindow(() => _seekStepMs);
                MpvTrace.Write("window built");
                _mpvWindow = window;
                window.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_mpvWindow, window)) _mpvWindow = null;
                    if (!_exiting) Activate();
                };
            }
            window.Activate();
            MpvTrace.Write("window shown");
            window.Open(stream);
            return;
        }
        var player = _playerWindow ?? CreatePlayerWindow();
        player.Activate();
        player.OpenServerStream(stream);
    }
}
#endif
