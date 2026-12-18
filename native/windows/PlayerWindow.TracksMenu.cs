using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
            var choices = new List<(uint Index, TimedMetadataTrack Track)>();
            int expectedCount = tracks.Count;
            if (expectedCount <= SubtitlePicker.MaxTracks)
                for (int i = 0; i < expectedCount; ++i)
                {
                    var track = tracks[i];
                    if (track.TimedMetadataKind is TimedMetadataKind.Caption or TimedMetadataKind.Subtitle)
                        choices.Add(((uint)i, track));
                }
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

    private void ChangeCaptionTrack(MediaPlaybackItem item, int expectedCount,
        List<(uint Index, TimedMetadataTrack Track)> choices, uint? selected)
    {
        try
        {
            var tracks = item.TimedMetadataTracks;
            if (!IsCurrentTrackOwner(item)) return;
            if (tracks.Count != expectedCount || choices.Exists(x => !ReferenceEquals(tracks[(int)x.Index], x.Track)))
            {
                Status.Text = "字幕列表已变化，请重新打开。";
                return;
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
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ControlFailed("selectCaptionTrack", error); }
    }
}
