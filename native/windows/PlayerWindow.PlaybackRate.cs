using System;
using System.Globalization;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Playback;
using Windows.System;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    // Assigned only by the accepted local-file path, never provider samples.
    private MediaPlaybackItem? _localRateOwner;

    private bool HandleLocalPlaybackRateKey(MediaPlayer player, VirtualKey key, bool repeat)
    {
        var command = KeyboardPlaybackRate.Classify((int)key, repeat,
            Down(VirtualKey.Control) || Down(VirtualKey.Menu) || Down(VirtualKey.Shift) ||
            Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows));
        if (command == KeyboardPlaybackRate.KeyAction.Pass ||
            _localRateOwner is not { } owner || _progress is not { Started: true } state ||
            Video.XamlRoot is not { } root || !ReferenceEquals(FocusManager.GetFocusedElement(root), Video) ||
            Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count != 0)
            return false;
        if (command == KeyboardPlaybackRate.KeyAction.Repeat) return true;

        bool Current() => !_closed && !_asking && OpenButton.IsEnabled && !state.Closed &&
            ReferenceEquals(owner, _localRateOwner) && ReferenceEquals(player, _player) &&
            ReferenceEquals(state, _progress);
        var result = KeyboardPlaybackRate.Apply(command, Current,
            () => player.PlaybackSession.PlaybackRate,
            rate => player.PlaybackSession.IsSupportedPlaybackRateRange(rate, rate),
            rate => player.PlaybackSession.PlaybackRate = rate);
        if (!Current() || result.Outcome == KeyboardPlaybackRate.Status.Stale) return true;
        string? rateText = result.Actual?.ToString("0.##", CultureInfo.InvariantCulture);
        Status.Text = result.Outcome switch
        {
            KeyboardPlaybackRate.Status.Applied or KeyboardPlaybackRate.Status.Unchanged => $"倍速 {rateText}x",
            KeyboardPlaybackRate.Status.Unsupported => $"当前视频不支持所选倍速，仍为 {rateText}x。",
            _ => rateText is null ? "无法确认倍速切换，请稍后重试。" : $"未确认倍速切换，当前为 {rateText}x。",
        };
        return true;
    }
}
