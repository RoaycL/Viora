#if VIORA_ENGINE
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI;

// 下载, as the stable page: title, then one row per title with its state; click plays a finished
// one (no network) or pauses / resumes, right click deletes. The list follows the engine's downloader.
internal sealed partial class ShellWindow
{
    private sealed class DownloadsChanged(ShellWindow shell) : DownloadListener
    {
        public void Changed() => shell.DispatcherQueue.TryEnqueue(() =>
        {
            if (shell._selected == ShellPage.Downloads && shell._enginePage is not null && shell._engineBack.Count == 0) shell.ShowEngineDownloads();
        });
    }

    private DownloadsChanged? _downloadsChanged;

    private void ShowEngineDownloads()
    {
        System.IO.Directory.CreateDirectory(EngineTrialWindow.DownloadDir);
        var downloads = Engine.Downloads(EngineTrialWindow.DownloadDir);
        downloads.SetListener(_downloadsChanged ??= new DownloadsChanged(this));
        var entries = downloads.Entries();
        var column = new StackPanel { Spacing = 16 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Margin = new Thickness(0, 0, 0, 24) };
        header.Children.Add(Heading("下载"));
        header.Children.Add(Muted(entries.Length == 0 ? "" : $"{entries.Length} 项"));
        column.Children.Add(header);
        var note = Muted("", 18);
        if (entries.Length == 0)
        {
            column.Children.Add(new TextBlock { Text = "还没有下载", FontFamily = ChromeBold, FontSize = 32, Foreground = White, Margin = new Thickness(0, 60, 0, 0) });
            column.Children.Add(Muted("下载好的电影和剧集会列在这里，播放不走网络。在详情页点「下载」。"));
        }
        Button? first = null;
        foreach (var entry in entries)
        {
            var row = DownloadRow(entry, note);
            first ??= row;
            column.Children.Add(row);
        }
        column.Children.Add(note);
        column.Children.Add(Muted("单击：播放已下载的，或暂停 / 继续 · 右键：删除", 16));
        MountEnginePage(column);
        if (first is not null) FocusOnLoad(first);
    }

    private Button DownloadRow(DownloadEntry entry, TextBlock note)
    {
        var image = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
        var art = new Border { Width = 80, Height = 120, CornerRadius = new CornerRadius(10), Background = Brush(0xFF172336), Child = image };
        var text = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = EngineTrialSession.Caption(entry.Item), FontFamily = BodyFont, FontSize = 24, Foreground = White, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock
        {
            Text = EngineTrialSession.DownloadCaption(entry), FontFamily = BodyFont, FontSize = 18, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = entry.State == DownloadState.Failed ? Brush(0xFFFF8A80) : Brush(0x8CFFFFFF),
        });
        var body = new Grid { ColumnSpacing = 24 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(art);
        Grid.SetColumn(text, 1);
        body.Children.Add(text);
        var button = new Button
        {
            Content = body, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(16), CornerRadius = new CornerRadius(18), Background = Brush(0x14FFFFFF), BorderThickness = new Thickness(0),
            MaxWidth = 1200,
        };
        button.GotFocus += (_, _) => button.Background = Brush(0x29FFFFFF);
        button.LostFocus += (_, _) => button.Background = Brush(0x14FFFFFF);
        button.Click += async (_, _) =>
        {
            try
            {
                var downloads = Engine.Downloads(EngineTrialWindow.DownloadDir);
                switch (entry.State)
                {
                    case DownloadState.Done:
                        PlayOffline(entry);
                        break;
                    case DownloadState.Downloading or DownloadState.Queued:
                        downloads.Pause(entry.Id);
                        break;
                    default:
                        await Engine.ResumeDownload(entry, EngineTrialWindow.DownloadDir);
                        break;
                }
            }
            catch (Exception e) { note.Text = EngineTrialSession.Describe(e); }
        };
        button.RightTapped += async (_, _) =>
        {
            if (_root.XamlRoot is not { } root) return;
            var dialog = new ContentDialog
            {
                Title = "删除下载", Content = $"删除《{EngineTrialSession.Caption(entry.Item)}》和已下载的文件？",
                PrimaryButtonText = "删除", CloseButtonText = "取消", XamlRoot = root,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            Engine.Downloads(EngineTrialWindow.DownloadDir).Remove(entry.Id);
            ShowEngineDownloads();
        };
        _ = Paint();
        return button;

        async Task Paint()
        {
            if (await EngineImages.File(entry.Item, 240) is { } path) image.Source = Bitmap(path, 240);
        }
    }

    /// <summary>A finished download plays from the disk in the stable player; nothing is reported to a server.</summary>
    private void PlayOffline(DownloadEntry entry)
    {
        var playback = EngineTrialSession.Offline(entry);
        var window = _playerWindow ?? CreatePlayerWindow();
        window.Activate();
        window.OpenServerStream(new ServerStream(new Uri(playback.Url), playback.Title, playback.StartMs,
            (_, _) => Task.CompletedTask, _ => Task.CompletedTask, null));
    }

    /// <summary>详情 → 下载: the first version, into the downloads folder.</summary>
    private async Task<string> DownloadOnEngine(MediaItem item)
    {
        var info = await Engine.Versions(item);
        System.IO.Directory.CreateDirectory(EngineTrialWindow.DownloadDir);
        await Engine.Download(item, info, info.Sources[0], EngineTrialWindow.DownloadDir);
        return "已加入下载，在「下载」里看进度";
    }
}
#endif
