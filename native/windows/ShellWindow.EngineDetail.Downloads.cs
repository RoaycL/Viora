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
            var panel = new StackPanel { Spacing = 10 };
            var options = tracks.Select(t => $"{t.track.Title ?? t.track.Language ?? $"字幕 {t.track.Index}"} · {t.track.Codec}")
                .Prepend("不保存").ToArray();
            ComboBox Choice(string label) => new()
            {
                Header = label, ItemsSource = options, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var main = Choice("主字幕");
            var second = Choice("副字幕");
            var comments = new CheckBox { Content = "保存弹幕" };
            var dialog = PlayerUi.Dress(new ContentDialog
            {
                XamlRoot = View.XamlRoot, Title = "下载此版本", Content = panel, PrimaryButtonText = "开始下载", CloseButtonText = "取消",
            });
            if (tracks.Length > 0)
            {
                panel.Children.Add(main);
                panel.Children.Add(second);
                var error = new TextBlock { Text = "主副字幕请选择不同的轨道", Visibility = Visibility.Collapsed };
                panel.Children.Add(error);
                void Validate()
                {
                    var same = main.SelectedIndex > 0 && main.SelectedIndex == second.SelectedIndex;
                    dialog.IsPrimaryButtonEnabled = !same;
                    error.Visibility = same ? Visibility.Visible : Visibility.Collapsed;
                }
                main.SelectionChanged += (_, _) => Validate();
                second.SelectionChanged += (_, _) => Validate();
            }
            if (Engine.DanmakuReady) panel.Children.Add(comments);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            uint? Pick(ComboBox box) => box.SelectedIndex > 0 ? (uint)tracks[box.SelectedIndex - 1].index : null;
            return new(Pick(main), Pick(second), comments.IsChecked == true);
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
                var mode = new ComboBox { ItemsSource = new[] { "本季未看", "从本集开始" }, SelectedIndex = 0 };
                var list = new StackPanel();
                var budget = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var panel = new StackPanel { Spacing = 12 };
                var scroller = new ScrollViewer { Content = list, MaxHeight = 300 };
                var previous = new Button { Content = "上一页" };
                var next = new Button { Content = "下一页" };
                var pageNumber = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { mode } };
                const int perPage = 40;
                int page = 0, pages = (preview.Rows.Length + perPage - 1) / perPage;
                if (pages > 1)
                {
                    header.Children.Add(previous);
                    header.Children.Add(pageNumber);
                    header.Children.Add(next);
                }
                panel.Children.Add(header);
                panel.Children.Add(scroller);
                panel.Children.Add(budget);
                var dialog = PlayerUi.Dress(new ContentDialog
                {
                    Title = "批量下载视频", Content = panel, XamlRoot = View.XamlRoot,
                    PrimaryButtonText = "加入下载", CloseButtonText = "取消",
                });
                var selected = new HashSet<string>(StringComparer.Ordinal);
                void Update()
                {
                    var (allowed, message) = SeasonDownload.Budget(preview.Selected(selected), preview.Free);
                    budget.Text = message;
                    dialog.IsPrimaryButtonEnabled = allowed;
                }
                void Page(int at)
                {
                    page = Math.Clamp(at, 0, Math.Max(0, pages - 1));
                    previous.IsEnabled = page > 0;
                    next.IsEnabled = page + 1 < pages;
                    pageNumber.Text = $"{page + 1}/{pages}";
                    list.Children.Clear();
                    foreach (var row in preview.Rows.Skip(page * perPage).Take(perPage))
                    {
                        var box = new CheckBox
                        {
                            IsEnabled = row.Available, IsChecked = selected.Contains(row.Item.Id),
                            Content = new TextBlock { Text = row.Label, TextWrapping = TextWrapping.Wrap },
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                        };
                        box.Click += (_, _) =>
                        {
                            if (box.IsChecked == true) selected.Add(row.Item.Id);
                            else selected.Remove(row.Item.Id);
                            Update();
                        };
                        list.Children.Add(box);
                    }
                    if (scroller.IsLoaded) scroller.ChangeView(null, 0, null, true);
                }
                void Preset()
                {
                    var from = mode.SelectedIndex == 1 ? current.Item.EpisodeNumber : null;
                    selected.Clear();
                    foreach (var row in preview.Rows)
                        if (row.Preselected(from)) selected.Add(row.Item.Id);
                    var first = Array.FindIndex(preview.Rows, r => selected.Contains(r.Item.Id));
                    Page(Math.Max(0, first) / perPage);
                    Update();
                }
                mode.SelectionChanged += (_, _) => Preset();
                previous.Click += (_, _) => Page(page - 1);
                next.Click += (_, _) => Page(page + 1);
                Preset();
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
    }
}
#endif
