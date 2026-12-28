using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Core;
using Windows.Storage;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private PlaybackProgress? _progress;
    private LocalBookmark? _bookmark;
    private Task _writes = Task.CompletedTask;
    private bool _asking;

    // Both local resume and online subtitles use the same window's one dialog slot.
    private async Task<ContentDialogResult> ShowPlayerDialog(ContentDialog dialog, string stage)
    {
        if (_closed || _asking || !PlayerRoot.IsLoaded || PlayerRoot.XamlRoot is not { IsHostVisible: true } root)
            return ContentDialogResult.None;
        _asking = true;
        try
        {
            dialog.XamlRoot = root;
            var result = await dialog.ShowAsync();
            return !_closed && PlayerRoot.IsLoaded && ReferenceEquals(PlayerRoot.XamlRoot, root) ? result : ContentDialogResult.None;
        }
        catch (Exception e) when (e.HResult == unchecked((int)0x80070490))
        {
#if VIORA_ENGINE
            EngineTrial.AppLog.Fault(stage, e);
#else
            Log(stage, "failed", $"0x{e.HResult:X8}");
#endif
            return ContentDialogResult.None;
        }
        finally { _asking = false; }
    }

    private async Task ChooseStart(StorageFile file, int request, LocalHistory.Video? replay)
    {
        const string changed = "无法确认文件仍是原视频。请重新选择文件。";
        LocalHistory.Video? video = null;
        LocalBookmark? bookmark = null;
        long stored = 0;
        string? warning = null;
        try
        {
            var info = await file.GetBasicPropertiesAsync();
            if (request != _request) return;
            video = new LocalHistory.Video(file.Path, info.Size, info.DateModified.UtcTicks);
            if (replay is not null && !replay.Matches(video))
            {
                Status.Text = changed;
                return;
            }
            string key = video.Key;
            if (_bookmark?.Key == key && _progress is { } current)
            {
                Sample();
                bookmark = _bookmark;
                stored = current.PositionMs;
            }
            else
            {
                await _writes;
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                bookmark = await Task.Run(() => new LocalBookmark(
                    Path.Combine(root, "Viora.Native.Windows", "Resume", "v1"), key));
                stored = bookmark.StoredMs;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            warning = $"无法读取本地进度，本次播放不覆盖记录。 (0x{ex.HResult:X8})";
        }
        if (request != _request) return;
        if (replay is not null && video is null)
        {
            Status.Text = changed;
            return;
        }
        if (stored > 0)
        {
            var dialog = new ContentDialog
            {
                Title = "继续观看？",
                Content = $"上次播放到 {TimeSpan.FromMilliseconds(stored):g}",
                PrimaryButtonText = "继续播放",
                SecondaryButtonText = "从头播放",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            var result = await ShowPlayerDialog(dialog, "Player.ResumeDialog");
            if (request != _request || result == ContentDialogResult.None) return;
            if (result == ContentDialogResult.Secondary) stored = 0;
        }
        // The file can change while waiting for queued writes or the resume prompt.
        if (replay is not null)
        {
            var latest = await file.GetBasicPropertiesAsync();
            if (request != _request) return;
            if (!replay.Matches(new LocalHistory.Video(file.Path, latest.Size, latest.DateModified.UtcTicks)))
            {
                Status.Text = changed;
                return;
            }
        }
        ResumeNotice.Visibility = Visibility.Collapsed;
        if (warning != null) Notice(warning);
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.StartLocalMediaEnter);
#endif
        Start(() => MediaSource.CreateFromStorageFile(file), bookmark, stored, video, localSubtitles: true);
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.StartLocalMediaReturn);
#endif
    }

    private void Notice(string text)
    {
        ResumeNotice.Text = text;
        ResumeNotice.Visibility = Visibility.Visible;
    }

    private void Sample()
    {
        if (Seeking || _progress is not { Started: true } state || _player is not { } player) return;
        try { state.Sample(player.PlaybackSession.Position.Ticks / TimeSpan.TicksPerMillisecond); }
        catch (Exception ex) { Log("position", "failed", $"0x{ex.HResult:X8}"); }
    }

    private void Checkpoint()
    {
#if VIORA_ENGINE
        if (_server is not null) { ReportServerProgress(); return; }
#endif
        if (_progress is not { Started: true } state) return;
        Sample();
        Save(state, state.PositionMs);
    }

    private void Save(PlaybackProgress state, long ms)
    {
        if (_bookmark is not { } bookmark) return;
        var queue = DispatcherQueue;
        var previous = _writes;
        // Freeze both identity and value before releasing the old player. Never read UI state
        // on the worker, or wait on a UI callback from a task drained during window close.
        _writes = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try { bookmark.Save(ms); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Viora bookmark session={state.Id:D} code=0x{ex.HResult:X8}");
                queue.TryEnqueue(() =>
                {
                    if (!_closed && _session == state.Id)
                        Notice($"本地进度未保存，请检查磁盘空间、权限或其他播放窗口。 (0x{ex.HResult:X8})");
                });
            }
        });
    }
}
