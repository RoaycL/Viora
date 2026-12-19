using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using CaptionMode = Windows.Media.Playback.TimedMetadataTrackPresentationMode;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private bool IsCurrentTrackOwner(MediaPlaybackItem item) =>
        !_closed && !_asking && OpenButton.IsEnabled && _progress is { Started: true, Closed: false } &&
        ReferenceEquals(_localRateOwner, item) && ReferenceEquals(_player?.Source, item);

    private static string TrackText(string? label, string? language, int number)
    {
        var text = string.IsNullOrWhiteSpace(label) ? language : label;
        if (string.IsNullOrWhiteSpace(text)) return $"轨道 {number}";
        text = text.Trim();
        return text.Length <= 100 ? text : text[..100] + "…";
    }

    private void ShowTracksMenu(MenuFlyout list, Button owner, string empty)
    {
        if (list.Items.Count == 0) list.Items.Add(new MenuFlyoutItem { Text = empty, IsEnabled = false });
        ShowChromeMenu(list, owner);
    }

    private void OpenAudioMenu(object sender, RoutedEventArgs args)
    {
        if (_localRateOwner is not { } item || !IsCurrentTrackOwner(item)) return;
        var menu = new MenuFlyout();
        try { ShowTracksMenu(menu, PlayerAudio, FillAudioMenu(item, menu.Items)); }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("listAudioTracks", error); }
    }

    private string FillAudioMenu(MediaPlaybackItem item, IList<MenuFlyoutItemBase> rows,
        Func<bool>? ownsMoreAudio = null, Action? keepMoreRoot = null)
    {
        var tracks = item.AudioTracks;
        int expectedCount = tracks.Count;
        if (expectedCount <= SubtitlePicker.MaxTracks)
        {
            for (int i = 0; i < expectedCount; ++i)
            {
                int selectedIndex = i;
                var expected = tracks[i];
                var row = new ToggleMenuFlyoutItem
                {
                    Text = TrackText(expected.Label, expected.Language, i + 1),
                    IsChecked = tracks.SelectedIndex == i,
                };
                row.Click += (_, _) =>
                {
                    try
                    {
                        if (!IsCurrentTrackOwner(item) || ownsMoreAudio?.Invoke() == false) return;
                        if (tracks.Count != expectedCount || !ReferenceEquals(tracks[selectedIndex], expected))
                        {
                            Status.Text = "音轨列表已变化，请重新打开。";
                            return;
                        }
                        tracks.SelectedIndex = selectedIndex;
                        if (keepMoreRoot is not null && ownsMoreAudio?.Invoke() == true)
                        {
                            int actual = tracks.SelectedIndex;
                            // The root stays alive, so reuse its rows but reflect the real track state.
                            for (int index = 0; index < rows.Count; ++index)
                                if (rows[index] is ToggleMenuFlyoutItem option) option.IsChecked = index == actual;
                            if (actual == selectedIndex) keepMoreRoot();
                        }
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("selectAudioTrack", error); }
                };
                rows.Add(row);
            }
        }
        return expectedCount == 0 ? "当前没有音轨" : "音轨过多，请用系统播放选项";
    }

    private void OpenCaptionMenu(object sender, RoutedEventArgs args)
    {
        if (_localRateOwner is not { } item || !IsCurrentTrackOwner(item)) return;
        var menu = new MenuFlyout();
        try { ShowTracksMenu(menu, PlayerCaptions, FillCaptionMenu(item, menu.Items)); }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("listCaptionTracks", error); }
    }

    private string FillCaptionMenu(MediaPlaybackItem item, IList<MenuFlyoutItemBase> rows)
    {
        var tracks = item.TimedMetadataTracks;
        var choices = CaptionChoices(item, out int expectedCount);
        if (choices.Count > 0)
        {
            bool noTrack = choices.TrueForAll(x => tracks.GetPresentationMode(x.Index) != CaptionMode.PlatformPresented);
            var off = new ToggleMenuFlyoutItem { Text = "关闭字幕", IsChecked = noTrack };
            off.Click += (_, _) => ChangeCaptionTrack(item, expectedCount, choices, null);
            rows.Add(off);
            foreach (var choice in choices)
            {
                var row = new ToggleMenuFlyoutItem
                {
                    Text = TrackText(choice.Track.Label, choice.Track.Language, rows.Count),
                    IsChecked = tracks.GetPresentationMode(choice.Index) == CaptionMode.PlatformPresented,
                };
                row.Click += (_, _) => ChangeCaptionTrack(item, expectedCount, choices, choice.Index);
                rows.Add(row);
            }
        }
        return expectedCount > SubtitlePicker.MaxTracks ? "轨道过多，请用系统播放选项" : "当前没有字幕轨道";
    }

    private MenuFlyout? _ownedMoreMenu;

    private void OpenMoreMenu(object sender, RoutedEventArgs args)
    {
        if (_ownedMoreMenu is not null || _openChromeMenus != 0 ||
            _localRateOwner is not { } item || !IsCurrentTrackOwner(item) ||
            _player is not { } player || _progress is not { } generation ||
            !PlayerMore.IsLoaded || PlayerMore.Visibility != Visibility.Visible) return;

        bool Current() => IsCurrentTrackOwner(item) && ReferenceEquals(player, _player) &&
            ReferenceEquals(generation, _progress);
        var menu = new MenuFlyout();
        bool OwnsMoreAudio() => ReferenceEquals(_ownedMoreMenu, menu) && Current();
        object? audioDismissal = null;
        void KeepMoreAfterAudio()
        {
            if (!OwnsMoreAudio()) return;
            var token = new object();
            // Only this input dispatch may veto the outer Hide; never a later Back
            // or a dismiss unrelated to the selected audio row.
            if (DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(audioDismissal, token)) audioDismissal = null;
                })) audioDismissal = token;
        }

        var audio = AddMoreGroup(menu, "音轨", rows => FillAudioMenu(item, rows, OwnsMoreAudio, KeepMoreAfterAudio));
        menu.Closing += (_, args) =>
        {
            if (audioDismissal is null) return;
            audioDismissal = null;
            // WinUI has already closed the child and focused its category when
            // it asks to hide the root. Cancel only that automatic root dismissal.
            if (OwnsMoreAudio() && audio?.XamlRoot is { } root &&
                ReferenceEquals(root, PlayerMore.XamlRoot) &&
                ReferenceEquals(FocusManager.GetFocusedElement(root), audio)) args.Cancel = true;
        };
        AddMoreGroup(menu, "字幕", rows => FillCaptionMenu(item, rows));
        AddMoreGroup(menu, "倍速", rows =>
        {
            FillOverlayRateMenu(player, rows, Current);
            return "当前没有可用倍速";
        });
        menu.Items.Add(new MenuFlyoutSeparator());
        var system = new MenuFlyoutItem
        {
            Text = _useSystemTransport ? "返回 Viora 播放控件" : "切换到 Windows 系统播放控件",
        };
        system.Click += (_, _) => { if (Current()) ToggleSystemTransport(); };
        menu.Items.Add(system);

        _ownedMoreMenu = menu;
        menu.Closed += (_, _) => ForgetMoreMenu(menu);
        try { ShowChromeMenu(menu, PlayerMore); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ForgetMoreMenu(menu);
            ControlFailed("showPlaybackOptions", error);
        }
    }

    private MenuFlyoutSubItem? AddMoreGroup(MenuFlyout menu, string label, Func<IList<MenuFlyoutItemBase>, string> fill)
    {
        var group = new MenuFlyoutSubItem { Text = label };
        string empty;
        try { empty = fill(group.Items); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ControlFailed("listPlaybackOptions", error);
            empty = "无法读取";
            group.Items.Clear();
        }
        if (group.Items.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = label + " · " + empty, IsEnabled = false });
            return null;
        }
        menu.Items.Add(group);
        return group;
    }

    private void ForgetMoreMenu(MenuFlyout menu)
    {
        if (ReferenceEquals(_ownedMoreMenu, menu)) _ownedMoreMenu = null;
    }

    private void CloseMoreMenu()
    {
        if (_ownedMoreMenu is not { } menu) return;
        ForgetMoreMenu(menu);
        Release("closePlaybackOptions", menu.Hide);
    }

    private static List<(uint Index, TimedMetadataTrack Track)> CaptionChoices(
        MediaPlaybackItem item, out int expectedCount)
    {
        var tracks = item.TimedMetadataTracks;
        expectedCount = tracks.Count;
        var choices = new List<(uint, TimedMetadataTrack)>();
        if (expectedCount > SubtitlePicker.MaxTracks) return choices;
        for (int i = 0; i < expectedCount; ++i)
        {
            var track = tracks[i];
            if (track.TimedMetadataKind is TimedMetadataKind.Caption or TimedMetadataKind.Subtitle)
                choices.Add(((uint)i, track));
        }
        return choices;
    }

    private bool HandleCaptionKey(bool repeat, bool modified)
    {
        if (modified || _openChromeMenus != 0 || Video.XamlRoot is not { } root ||
            !ReferenceEquals(FocusManager.GetFocusedElement(root), Video))
            return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            if (popup.IsOpen && popup.Child is not ToolTip) return false;

        try
        {
            if (_localRateOwner is not { } item || !IsCurrentTrackOwner(item)) return false;
            var choices = CaptionChoices(item, out int expectedCount);
            if (choices.Count == 0) return false;
            if (repeat) return true;

            var tracks = item.TimedMetadataTracks;
            // Live native presentation modes include manual and system transport choices.
            // Index -1 is Off, which comes before the first real caption.
            int current = choices.FindIndex(x => tracks.GetPresentationMode(x.Index) == CaptionMode.PlatformPresented);
            int next = current + 1;
            uint? selected = next < choices.Count ? choices[next].Index : null;
            if (!ChangeCaptionTrack(item, expectedCount, choices, selected) || !IsCurrentTrackOwner(item)) return true;
            bool confirmed = choices.TrueForAll(x => (tracks.GetPresentationMode(x.Index) == CaptionMode.PlatformPresented) ==
                (x.Index == selected));
            // A queued TracksChanged may still be waiting for the first usable list.
            // A confirmed manual choice owns this generation from now on.
            if (confirmed) _subtitleDefaults = null;
            Status.Text = !confirmed ? "字幕切换未生效，请在播放控件中重试。" : selected.HasValue
                ? $"字幕：{TrackText(choices[next].Track.Label, choices[next].Track.Language, next + 1)}"
                : "字幕：关闭";
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("cycleCaptionTrack", error); }
        return true;
    }

    private bool ChangeCaptionTrack(MediaPlaybackItem item, int expectedCount,
        List<(uint Index, TimedMetadataTrack Track)> choices, uint? selected)
    {
        try
        {
            if (!IsCurrentTrackOwner(item)) return false;
            var tracks = item.TimedMetadataTracks;
            if (tracks.Count != expectedCount || choices.Exists(x => !ReferenceEquals(tracks[(int)x.Index], x.Track)))
            {
                Status.Text = "字幕列表已变化，请重新打开。";
                return false;
            }
            var before = choices.ConvertAll(x => tracks.GetPresentationMode(x.Index));
            try
            {
                foreach (var choice in choices)
                    if (choice.Index != selected && tracks.GetPresentationMode(choice.Index) != CaptionMode.ApplicationPresented)
                        tracks.SetPresentationMode(choice.Index, CaptionMode.ApplicationPresented);
                if (selected is uint index) tracks.SetPresentationMode(index, CaptionMode.PlatformPresented);
            }
            catch
            {
                for (int i = 0; i < choices.Count; ++i)
                    try { tracks.SetPresentationMode(choices[i].Index, before[i]); }
                    catch (Exception error) when (error is not OutOfMemoryException) { Log("restoreCaptionTrack", "failed", $"0x{error.HResult:X8}"); }
                throw;
            }
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ControlFailed("selectCaptionTrack", error);
            return false;
        }
    }
}
