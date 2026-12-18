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
        try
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
                            if (!IsCurrentTrackOwner(item)) return;
                            if (tracks.Count != expectedCount || !ReferenceEquals(tracks[selectedIndex], expected))
                            {
                                Status.Text = "音轨列表已变化，请重新打开。";
                                return;
                            }
                            tracks.SelectedIndex = selectedIndex;
                        }
                        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("selectAudioTrack", error); }
                    };
                    menu.Items.Add(row);
                }
            }
            ShowTracksMenu(menu, PlayerAudio, expectedCount == 0 ? "当前没有音轨" : "音轨过多，请用系统播放选项");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("listAudioTracks", error); }
    }

    private void OpenCaptionMenu(object sender, RoutedEventArgs args)
    {
        if (_localRateOwner is not { } item || !IsCurrentTrackOwner(item)) return;
        var menu = new MenuFlyout();
        try
        {
            var tracks = item.TimedMetadataTracks;
            var choices = CaptionChoices(item, out int expectedCount);
            if (choices.Count > 0)
            {
                bool noTrack = choices.TrueForAll(x => tracks.GetPresentationMode(x.Index) != CaptionMode.PlatformPresented);
                var off = new ToggleMenuFlyoutItem { Text = "关闭字幕", IsChecked = noTrack };
                off.Click += (_, _) => ChangeCaptionTrack(item, expectedCount, choices, null);
                menu.Items.Add(off);
                foreach (var choice in choices)
                {
                    var row = new ToggleMenuFlyoutItem
                    {
                        Text = TrackText(choice.Track.Label, choice.Track.Language, menu.Items.Count),
                        IsChecked = tracks.GetPresentationMode(choice.Index) == CaptionMode.PlatformPresented,
                    };
                    row.Click += (_, _) => ChangeCaptionTrack(item, expectedCount, choices, choice.Index);
                    menu.Items.Add(row);
                }
            }
            ShowTracksMenu(menu, PlayerCaptions, expectedCount > SubtitlePicker.MaxTracks ?
                "轨道过多，请用系统播放选项" : "当前没有字幕轨道");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("listCaptionTracks", error); }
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
