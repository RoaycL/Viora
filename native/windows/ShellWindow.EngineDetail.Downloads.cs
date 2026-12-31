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

internal sealed partial class ShellWindow
{
    private sealed partial class EngineDetail
    {
        private bool _downloadDialog;
        private bool CanDownload => _open && !_shell._exiting && _shell.TopDetail == this &&
            View.IsLoaded && View.XamlRoot is { IsHostVisible: true } root && ReferenceEquals(root, _shell._root.XamlRoot);

        private async Task<DownloadSelection?> ChooseDownload(MediaSource source)
        {
            var tracks = source.Streams.Select((track, index) => (track, index))
                .Where(t => t.track.Kind == StreamKind.Subtitle && t.track.IsExternal &&
                    (EngineTrialSession.WindowsShowsSubtitle(t.track.Codec) || t.track.Codec?.ToLowerInvariant() is "ass" or "ssa")).ToArray();
            if (tracks.Length == 0 && !Engine.DanmakuReady) return new(null, null, false);
            var (dialog, picked) = DownloadDialog(View.XamlRoot,
                tracks.Select(t => $"{t.track.Title ?? t.track.Language ?? $"字幕 {t.track.Index}"} · {t.track.Codec}").ToArray(), Engine.DanmakuReady);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            var (main, second, comments) = picked();
            uint? Pick(int at) => at > 0 ? (uint)tracks[at - 1].index : null;
            return new(Pick(main), Pick(second), comments);
        }

        /// <summary>下载此版本. The answer: 主字幕 and 副字幕 (0 = 不保存, else the track after it) and 弹幕.</summary>
        internal static (ContentDialog Dialog, Func<(int Main, int Second, bool Comments)> Picked) DownloadDialog(XamlRoot root, string[] tracks, bool danmaku)
        {
            DialogParts.Choices? main = null, second = null;
            var comments = false;
            var panel = DialogParts.Stack(18);
            if (tracks.Length > 0)
            {
                string[] options = ["不保存", .. tracks];
                // One track can't be both: choosing it in one list takes it out of the other.
                main = new("主字幕", options, at => { if (at > 0 && second!.At == at) second.At = 0; });
                second = new("副字幕", options, at => { if (at > 0 && main.At == at) main.At = 0; });
                panel.Children.Add(main.View);
                panel.Children.Add(second.View);
            }
            if (danmaku)
            {
                DialogParts.Card? card = null;
                card = new("保存弹幕", false, many: true, () => card!.On = comments = !comments);
                panel.Children.Add(card.View);
            }
            var dialog = PlayerUi.Dress(new ContentDialog
            {
                XamlRoot = root, Title = "下载此版本", Content = panel, PrimaryButtonText = "开始下载", CloseButtonText = "取消",
            });
            return (dialog, () => (main?.At ?? 0, second?.At ?? 0, comments));
        }

        private async void BatchDownload(PlayerSource current)
        {
            if (_downloadDialog || !CanDownload) return;
            _downloadDialog = true;
            try
            {
                var known = _copies.Where(c => c.ServerId == current.ServerId && c.Item.Id == current.Item.SeriesId)
                    .SelectMany(c => _episodes.GetValueOrDefault(Key(c)) ?? []).ToArray();
                _shell.SayOnHome("正在核对本季剧集和可用空间…");
                var dir = EnginePlaces.DownloadDir;
                var version = current.VersionKey;
                var selection = _chosen;
                bool Current() => CanDownload && _chosen == selection && _options.Any(o => o.VersionKey == version);
                var preview = await Engine.PreviewSeason(current, known, dir, Current);
                if (!Current()) return;
                var (dialog, selected) = SeasonDialog(View.XamlRoot, preview, current.Item.EpisodeNumber);
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
                var result = await Engine.EnqueueSeason(preview, selected, dir, Current);
                if (!Current()) return;
                var reason = result.TooLarge > 0 ? $"（其中 {result.TooLarge} 集空间不足）" : "";
                _shell.SayOnHome($"已加入 {result.Added} 集，跳过 {result.Skipped} 集，失败 {result.Failed} 集{reason}");
                ShowButtons();
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (CanDownload) _shell.SayOnHome("批量下载失败：" + EngineTrialSession.Describe(e));
            }
            finally { _downloadDialog = false; }
        }

        /// <summary>批量下载视频. The set holds the ticked episodes' ids, also while the dialog is open.</summary>
        internal static (ContentDialog Dialog, HashSet<string> Selected) SeasonDialog(XamlRoot root, SeasonDownload preview, int? episode)
        {
            const int perPage = 40;
            int page = 0, pages = (preview.Rows.Length + perPage - 1) / perPage;
            var selected = new HashSet<string>(StringComparer.Ordinal);
            var list = DialogParts.Stack(6);
            var budget = DialogParts.Words("", 14);
            var scroller = new ScrollViewer { Content = list, MaxHeight = 300, Padding = new Thickness(0, 0, 12, 0) };
            var number = DialogParts.Words("", 14, PlayerUi.TextTertiary);
            var previous = DialogParts.Pill("上一页");
            var next = DialogParts.Pill("下一页");
            var dialog = PlayerUi.Dress(new ContentDialog
            {
                Title = "批量下载视频", XamlRoot = root, PrimaryButtonText = "加入下载", CloseButtonText = "取消",
            });
            previous.Click += (_, _) => Page(page - 1);
            next.Click += (_, _) => Page(page + 1);
            var panel = DialogParts.Stack(14, DialogParts.Segments("选择剧集", ["本季未看", "从本集开始"], 0, Preset), scroller);
            if (pages > 1)
                panel.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, Children = { previous, number, next },
                });
            panel.Children.Add(budget);
            dialog.Content = panel;
            Preset(0);
            return (dialog, selected);

            void Update()
            {
                var (allowed, message) = SeasonDownload.Budget(preview.Selected(selected), preview.Free);
                budget.Text = message;
                budget.Foreground = PlayerUi.Brush(allowed ? PlayerUi.TextSecondary : PlayerUi.Warn);
                dialog.IsPrimaryButtonEnabled = allowed;
            }
            void Page(int at)
            {
                page = Math.Clamp(at, 0, Math.Max(0, pages - 1));
                previous.IsEnabled = page > 0;
                next.IsEnabled = page + 1 < pages;
                number.Text = $"{page + 1}/{pages}";
                list.Children.Clear();
                foreach (var row in preview.Rows.Skip(page * perPage).Take(perPage))
                {
                    var id = row.Item.Id;
                    DialogParts.Card? card = null;
                    card = new(row.Label, selected.Contains(id), many: true, () =>
                    {
                        card!.On = selected.Add(id) || !selected.Remove(id);
                        Update();
                    }, row.Available);
                    list.Children.Add(card.View);
                }
                if (scroller.IsLoaded) scroller.ChangeView(null, 0, null, true);
            }
            void Preset(int mode)
            {
                var from = mode == 1 ? episode : null;
                selected.Clear();
                foreach (var row in preview.Rows)
                    if (row.Preselected(from)) selected.Add(row.Item.Id);
                var first = Array.FindIndex(preview.Rows, r => selected.Contains(r.Item.Id));
                Page(Math.Max(0, first) / perPage);
                Update();
            }
        }
    }
}
#endif
