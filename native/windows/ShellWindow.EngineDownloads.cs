#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// 下载 (lib/features/downloads/downloads_page.dart): speed limit and pausing while something plays, then one
// block per title with its state and buttons. The list follows the engine's downloader.
internal sealed partial class ShellWindow
{
    private sealed class DownloadsChanged(ShellWindow shell) : DownloadListener
    {
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher = shell.DispatcherQueue;
        private int _waiting;

        public void Progress(string id, long addedMs, ulong progressSeq, long received, long? total) =>
            _dispatcher.TryEnqueue(() =>
            {
                if (!shell._exiting) (shell._enginePage as DownloadsPage)?.Progress(new(id, addedMs, progressSeq, received, total));
            });

        public void Changed()
        {
            // The downloader speaks from its own threads, many times a second.
            if (System.Threading.Interlocked.Exchange(ref _waiting, 1) == 1) return;
            if (!_dispatcher.TryEnqueue(() =>
            {
                System.Threading.Volatile.Write(ref _waiting, 0);
                if (!shell._exiting) (shell._enginePage as DownloadsPage)?.Draw();
            })) System.Threading.Volatile.Write(ref _waiting, 0);
        }
    }

    // The process-wide Rust downloader outlives the window. Release its callback on close.
    private Downloads? _observedDownloads;

    private Downloads EngineDownloads
    {
        get
        {
            // The Rust constructor creates the directory and reports storage failures.
            var downloads = Engine.Downloads(EnginePlaces.DownloadDir);
            if (!_exiting && !ReferenceEquals(_observedDownloads, downloads))
            {
                downloads.SetListener(new DownloadsChanged(this));
                _observedDownloads = downloads;
            }
            return downloads;
        }
    }

    /// <summary>An open player holds the downloads back (unless that is switched off).</summary>
    private async void HoldDownloads(bool playing)
    {
        if (_exiting) return;
        try { await EngineDownloads.SetPlaying(playing); }
        catch (EngineException e) { AppLog.Write($"operation=downloads stage=playback outcome=failed errorCode={e.GetType().Name}"); }
    }

    private void ShowEngineDownloads() => Go(new DownloadsPage(this));

    private sealed class DownloadsPage(ShellWindow shell) : EngineListPage(bottom: 64)
    {
        /// <summary>One title's block; only what changed is drawn again, so a button is not swapped under the pointer.</summary>
        private sealed class Block
        {
            public required StackPanel View { get; init; }
            public required TextBlock Status { get; init; }
            public required Border Track { get; init; }
            public required Border Bar { get; init; }
            public required StackPanel Buttons { get; init; }
            public string? Drawn { get; set; }
            public DownloadEntry? Item { get; set; }
        }

        private static string Dir => EnginePlaces.DownloadDir;
        private readonly Dictionary<string, Block> _blocks = [];
        private readonly StackPanel _list = new() { Spacing = 28 };
        private readonly TextBlock _note = Words("", 18, PlayerUi.TextTertiary), _held = Words("正在播放，下载已暂停，关掉播放页后自动继续", 18, Warn);
        private StackPanel? _switches;
        private string? _switchesDrawn;

        private Downloads Queue => shell.EngineDownloads;

        public override void Start()
        {
            var title = Title("下载");
            AddMargin(title);
            Column.Children.Add(title);
            AddMargin(_note, 12);
            Column.Children.Add(_note);
            _switches = Section("switches", 24);
            AddMargin(_held, 12);
            Column.Children.Add(_held);
            _list.Margin = new Thickness(0, 32, 0, 0);
            Column.Children.Add(_list);
            Draw();
        }

        private static string Limit(uint mb) => mb == 0 ? "不限" : $"{mb} MB/s";

        private void DrawSwitches(uint limit, bool pauses)
        {
            if (_switchesDrawn == $"{limit} {pauses}") return;
            _switchesDrawn = $"{limit} {pauses}";
            Button? speed = null;
            speed = Pill($"限速：{Limit(limit)}", PlayerIcons.Speed, () => OpenMenu("下载限速（单个连接、一次只下一个）", () => VioraEngineMethods.DownloadSpeedLimits()
                .Select(v => PlayerMenuItem.Option(Limit(v), v == Queue.SpeedLimit(), () =>
                {
                    try { shell.Engine.SetSpeedLimit(v, Dir); }
                    catch (EngineException e) { shell.SayOnHome("未能设置限速：" + EngineTrialSession.Describe(e)); }
                    Draw();
                }) with { ClosesAll = true }).ToList(), speed!));
            var pause = Pill(pauses ? "播放时暂停下载：开" : "播放时暂停下载：关", pauses ? PlayerIcons.PauseCircleOutline : PlayerIcons.Sync, async () =>
            {
                try { await shell.Engine.SetPauseWhilePlaying(!pauses, Dir); }
                catch (EngineException e) { if (shell.Showing(this)) shell.SayOnHome("未能更改暂停设置：" + EngineTrialSession.Describe(e)); }
                if (shell.Showing(this)) Draw();
            });
            Set(_switches!, Buttons("switches", [("speed", speed), ("pause", pause)], toTop: true));
        }

        private bool _reading, _again;
        private string[] _order = [];
        public override void Return() => Draw();

        // One transfer at a time. Keep its latest notification even if the
        // first read is in flight and no controls have been created yet.
        private DownloadPulse _latest;
        public void Progress(DownloadPulse pulse)
        {
            if (pulse.Sequence <= _latest.Sequence) return;
            _latest = pulse;
            if (_blocks.TryGetValue(pulse.Id, out var block) && block.Item is { } row)
            {
                var latest = pulse.Merge(row);
                if (!ReferenceEquals(row, latest)) Fill(block, latest);
            }
        }

        public async void Draw()
        {
            if (_switches is null || !shell.Showing(this)) return;
            if (_reading) { _again = true; return; }
            _reading = true;
            var engine = shell.Engine;
            try
            {
                // Construct the downloader off the dispatcher, subscribe before reading any rows.
                if (shell._observedDownloads is null)
                {
                    await Task.Run(() => engine.Downloads(Dir));
                    if (!shell.Showing(this)) return;
                    _ = Queue;
                }
                do
                {
                    _again = false;
                    var audience = shell.Engine.DownloadAudience;
                    var (rows, pauses, speed, held) = await Task.Run(() =>
                    {
                        var queue = engine.Downloads(Dir);
                        return (engine.DownloadsShown(Dir), engine.PauseWhilePlaying, queue.SpeedLimit(), queue.WaitingForPlayback());
                    });
                    if (!shell.Showing(this)) return;
                    if (audience != shell.Engine.DownloadAudience) _again = true;
                    if (_again) continue;
                    DrawSwitches(speed, pauses);
                    Apply(rows, held);
                } while (_again);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                AppLog.Fault("Downloads.List", e);
                if (!shell.Showing(this)) return;
                _note.Text = "";
                _held.Visibility = Visibility.Collapsed;
                _switchesDrawn = null;
                _order = [];
                foreach (var (id, block) in _blocks) RemoveRow(id, block.Buttons);
                _blocks.Clear();
                _list.Children.Clear();
                Set(_switches, Failure("switches", "无法读取下载列表，请检查下载目录和磁盘权限。" + EngineTrialSession.Describe(e), Draw));
            }
            finally { _reading = false; }
        }

        private void Apply(IReadOnlyList<DownloadEntry> entries, bool held)
        {
            _note.Text = entries.Count == 0 ? "在详情页按「下载」，没有网络时也能在这里看" : $"已下载 {entries.Count(e => e.State == DownloadState.Done)} 个 · 共 {entries.Count} 个";
            _held.Visibility = held ? Visibility.Visible : Visibility.Collapsed;

            foreach (var gone in _blocks.Keys.Except(entries.Select(e => e.Id)).ToList())
            {
                RemoveRow(gone, _blocks[gone].Buttons);
                _list.Children.Remove(_blocks[gone].View);
                _blocks.Remove(gone);
            }
            if (entries.Count == 0)
            {
                _order = [];
                if (_list.Children.Count == 0) _list.Children.Add(Hint(PlayerIcons.DownloadForOffline, "还没有下载", "下载好的电影和剧集会列在这里，播放不走网络", 48));
                return;
            }
            if (_blocks.Count == 0) _list.Children.Clear();
            for (var i = 0; i < entries.Count; i++)
            {
                if (!_blocks.TryGetValue(entries[i].Id, out var block))
                {
                    _blocks[entries[i].Id] = block = NewBlock(entries[i]);
                    _list.Children.Insert(i, block.View);
                }
                else if (!ReferenceEquals(_list.Children[i], block.View))
                {
                    _list.Children.Remove(block.View);
                    _list.Children.Insert(i, block.View);
                }
                Fill(block, _latest.Merge(entries[i]));
            }
            if (_order.SequenceEqual(entries.Select(e => e.Id))) return;
            _order = entries.Select(e => e.Id).ToArray();
            Order(["switches", .. _order]);
        }

        private Block NewBlock(DownloadEntry e)
        {
            var item = e.Item;
            var name = Words(string.Join("  ", new[] { item.SeriesName, PlayerRules.EpisodeCode(item), item.Name }.Where(s => !string.IsNullOrEmpty(s))), 22);
            AddMargin(name);
            var status = Words("", 18);
            AddMargin(status, 6);
            var bar = new Border { CornerRadius = new CornerRadius(3), Background = Brush(Accent), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            var track = new Border { Width = 640, Height = 6, CornerRadius = new CornerRadius(3), Background = Brush(0x22FFFFFF), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(Leading, 10, 0, 0), Child = bar };
            var buttons = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            return new Block { View = new StackPanel { Children = { name, status, track, buttons } }, Status = status, Track = track, Bar = bar, Buttons = buttons };
        }

        private void Fill(Block block, DownloadEntry e)
        {
            block.Item = e;
            var size = PlayerRules.FileSize(e.Total ?? e.Received);
            var part = e.Total is > 0 and var total ? Math.Clamp((double)e.Received / total, 0, 1) : (double?)null;
            var status = e.State switch
            {
                DownloadState.Done => e.Played ? $"{size} · 已看完" : e.PositionMs > 0 ? $"{size} · 看到 {PlayerRules.Clock(e.PositionMs / 1000.0)}" : size,
                DownloadState.Downloading => $"下载中 {(part is { } p ? $"{p * 100:0.0}%" : PlayerRules.FileSize(e.Received))} · {PlayerRules.FileSize(e.Received)} / {size}",
                DownloadState.Queued => "等待下载",
                DownloadState.Paused => $"已暂停 · {PlayerRules.FileSize(e.Received)} / {size}",
                _ => $"下载失败：{e.Error ?? "未知错误"}",
            };
            var attachments = string.Join(" · ", e.Attachments.Select(a =>
            {
                var title = a.Role switch { AttachmentRole.Primary => "主字幕", AttachmentRole.Secondary => "副字幕", _ => "弹幕" };
                return title + (a.State switch { AttachmentState.Ready => "已保存", AttachmentState.Pending => "保存中", _ => "：" + (a.Error ?? "失败") });
            }));
            block.Status.Text = $"{PlayerRules.Resolution(e.Source)} · {status}" + (attachments.Length > 0 ? $" · {attachments}" : "");
            block.Status.Foreground = Brush(e.State == DownloadState.Failed ? Bad : PlayerUi.TextTertiary);
            block.Track.Visibility = e.State != DownloadState.Done && part is not null ? Visibility.Visible : Visibility.Collapsed;
            block.Bar.Width = 640 * (part ?? 0);

            var goes = e.PositionMs > 0 && !e.Played;
            var retry = e.Attachments.Any(a => a.State == AttachmentState.Failed) && !e.Attachments.Any(a => a.State == AttachmentState.Pending);
            var drawn = $"{e.AddedMs} {e.State} {goes} {retry}";
            if (block.Drawn == drawn) return;
            block.Drawn = drawn;
            var id = e.Id;
            // The newest state counts when the button is pressed, not the one drawn with it.
            async void Now(Action<DownloadEntry> act)
            {
                var audience = shell.Engine.DownloadAudience;
                try
                {
                    var engine = shell.Engine;
                    var now = await Task.Run(() => engine.CurrentDownload(Dir, e));
                    if (!shell.Showing(this)) return;
                    if (audience == shell.Engine.DownloadAudience && now?.State == e.State) act(now);
                    else Draw();
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (shell.Showing(this)) shell.SayOnHome("无法读取下载任务：" + EngineTrialSession.Describe(error));
                }
            }
            var main = e.State switch
            {
                DownloadState.Done => Pill(goes ? "继续播放" : "播放", PlayerIcons.PlayArrow, () => Now(shell.PlayOffline)),
                DownloadState.Downloading or DownloadState.Queued => Pill("暂停", PlayerIcons.Pause, () => Now(row => _ = Pause(row))),
                DownloadState.Paused => Pill("继续下载", PlayerIcons.Download, () => Now(x => _ = Resume(x))),
                _ => Pill("重试", PlayerIcons.Refresh, () => Now(x => _ = Resume(x))),
            };
            var delete = Round(e.State == DownloadState.Done ? "删除下载的文件" : "取消下载", PlayerIcons.DeleteOutline, () => Now(x => _ = Remove(x)));
            var buttons = new List<(string, Control)> { ("main", main) };
            if (retry) buttons.Add(("attachments", Pill("补下失败附件", PlayerIcons.Refresh, () => Now(row => _ = RetryAttachments(row)))));
            buttons.Add(("delete", delete));
            Put(Buttons(id, buttons), block.Buttons);
        }

        private async Task RetryAttachments(DownloadEntry entry)
        {
            try { await shell.Engine.SaveAttachments(entry, Dir); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (shell.Showing(this)) shell.SayOnHome("附件补下失败：" + EngineTrialSession.Describe(e));
            }
            Draw();
        }

        private async Task Pause(DownloadEntry entry)
        {
            var queue = Queue;
            try { await Task.Run(() => queue.Pause(entry.Id)); }
            catch (EngineException e) { if (shell.Showing(this)) shell.SayOnHome(EngineTrialSession.Describe(e)); }
            Draw();
        }

        private async Task Resume(DownloadEntry e)
        {
            try { await shell.Engine.ResumeAnywhere(e, Dir); }
            catch (Exception failure) when (failure is not OutOfMemoryException) { shell.SayOnHome(EngineTrialSession.Describe(failure)); }
            if (shell.Showing(this)) Draw();
        }

        private async Task Remove(DownloadEntry entry)
        {
            // A finished file is gone for good; one still on its way starts again with a click.
            if (entry.State == DownloadState.Done && !await Ask("删除下载的文件？", $"《{EngineTrialSession.Caption(entry.Item)}》会从这台电脑上删除，要看的话得重新下载。", "删除", PlayerIcons.DeleteForever, dangerous: true)) return;
            var queue = Queue;
            try
            {
                var removed = await Task.Run(() => queue.RemoveIfCurrent(entry.Id, entry.AddedMs, entry.State));
                if (!removed && shell.Showing(this)) shell.SayOnHome("下载状态已变更，请重新选择操作");
            }
            catch (EngineException e) { shell.SayOnHome(EngineTrialSession.Describe(e)); }
            Draw();
        }
    }

    private async void PlayOffline(DownloadEntry entry)
    {
        try
        {
            if (await PrepareStream(new ServerItem(entry.ServerId, entry.Item), entry.Source.Id, requested: entry) is { } stream)
                OpenServerPlayer(stream);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { SayOnHome("离线播放失败：" + EngineTrialSession.Describe(e)); }
    }
}
#endif
