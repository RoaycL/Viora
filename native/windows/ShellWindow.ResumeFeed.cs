#if DEBUG
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private CancellationTokenSource? _resumeStop;
    private Action? _reloadResume;

    private static string? ResumeEndpoint() =>
        Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") == "1" &&
        Environment.GetEnvironmentVariable("VIORA_DEBUG_PROVIDER") is { } endpoint &&
        endpoint.StartsWith("emby:", StringComparison.Ordinal) ? endpoint : null;

    private Button AddResumeSection(Panel body, string endpoint)
    {
        var refresh = new Button { Content = "刷新观看记录", FontFamily = BodyFont };
        var notice = new TextBlock { FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var rows = new StackPanel { Spacing = 8 };
        var playedNotice = new TextBlock { FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(playedNotice, AutomationLiveSetting.Polite);
        var playedRows = new StackPanel { Spacing = 8 };
        AutomationProperties.SetAutomationId(rows, "ResumeRows");
        AutomationProperties.SetAutomationId(playedRows, "PlayedRows");
        body.Children.Add(new TextBlock { Text = "继续观看 · 模拟 Emby", FontFamily = BodyFont, Foreground = White, FontSize = 24 });
        body.Children.Add(refresh);
        body.Children.Add(notice);
        body.Children.Add(rows);
        body.Children.Add(new TextBlock { Text = "最近看过", FontFamily = BodyFont, Foreground = White, FontSize = 24 });
        body.Children.Add(playedNotice);
        body.Children.Add(playedRows);
        string summary = "";
        bool busy = false;

        void ClearHistory(string reason)
        {
            rows.Children.Clear();
            playedRows.Children.Clear();
            summary = notice.Text = reason;
            playedNotice.Text = "";
        }

        bool Current(CancellationToken cancel)
        {
            if (cancel.IsCancellationRequested || _exiting || _selected != ShellPage.History) return false;
            if (ResumeEndpoint() == endpoint) return true;
            ClearHistory("模拟服务已更改，请重新进入观看记录。");
            return false;
        }

        static void DisableResumeRows(StackPanel section)
        {
            foreach (var row in section.Children)
                if (row is Button button) button.IsEnabled = false;
        }

        void Failed(Exception error, bool refreshing = false)
        {
            if (error is UnauthorizedAccessException)
            {
                _searchCatalog = null;
                ClearHistory("测试账号已失效，请重新进入观看记录。");
                return;
            }
            notice.Text = error is InvalidDataException ? error.Message : $"无法读取测试服务。 (0x{error.HResult:X8})";
            if (refreshing)
            {
                DisableResumeRows(rows);
                playedNotice.Text = playedRows.Children.Count > 0 ? "同步失败，仍显示上次结果。" : "同步失败，请刷新观看记录。";
            }
            if (rows.Children.Count > 0) notice.Text += " 仍显示上次结果。";
        }

        async Task PlayAsync(Button source, ProviderDiscovery.ResumeItem row)
        {
            if (busy || !source.IsEnabled || !source.IsLoaded || !rows.Children.Contains(source) || _resumeStop is null) return;
            var cancel = _resumeStop.Token;
            if (!Current(cancel)) return;
            if (_playerWindow is not null)
            {
                notice.Text = "请先关闭播放窗口，再继续观看。";
                return;
            }
            busy = true;
            notice.Text = "正在确认最新进度…";
            try
            {
                if (_catalogStopReport is { } report) await report.WaitAsync(cancel);
                var sample = await Task.Run(() => ProviderPreview.ReadResumeSampleAsync(endpoint, row, cancel), cancel);
                if (!Current(cancel)) return;
                if (_playerWindow is not null)
                {
                    notice.Text = "已打开其他播放窗口，未切换视频。";
                    return;
                }
                notice.Text = summary;
                PlaySample(sample);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Current(cancel)) Failed(error);
            }
            finally { if (!cancel.IsCancellationRequested) busy = false; }
        }

        static string SectionFailed(StackPanel section, ProviderDiscovery.Result reason)
        {
            if (reason is not (ProviderDiscovery.Result.Unavailable or ProviderDiscovery.Result.TimedOut))
                section.Children.Clear();
            DisableResumeRows(section);
            return $"读取失败：{reason}。" + (section.Children.Count > 0 ? " 仅显示上次结果，请刷新。" : " 请刷新观看记录。");
        }

        async Task RefreshAsync()
        {
            _resumeStop?.Cancel();
            _resumeStop?.Dispose();
            _resumeStop = new CancellationTokenSource();
            var cancel = _resumeStop.Token;
            busy = true;
            try
            {
                if (!Current(cancel)) return;
                notice.Text = playedNotice.Text = "同步中…";
                if ((_playerWindow?.CatalogStopReport ?? _catalogStopReport) is { } report) await report.WaitAsync(cancel);
                var history = await Task.Run(() => ProviderPreview.LoadHistoryAsync(endpoint, cancel), cancel);
                if (!Current(cancel)) return;
                if (history.Played.Items is { } played)
                {
                    playedRows.Children.Clear();
                    foreach (var item in played)
                    {
                        var title = item.SeriesName is { } series ? $"{series} · {item.Name}" :
                            item.Year is { } year ? $"{item.Name} ({year})" : item.Name;
                        playedRows.Children.Add(new TextBlock { Text = title, FontFamily = BodyFont,
                            Foreground = Secondary, TextTrimming = TextTrimming.CharacterEllipsis });
                    }
                    playedNotice.Text = played.Count == 0 ? "当前没有已看完的测试记录。" : $"{played.Count} 项 · 仅供查看。";
                }
                else playedNotice.Text = SectionFailed(playedRows, history.Played.Result);
                if (history.Resume.Items is not { } items)
                {
                    summary = notice.Text = SectionFailed(rows, history.Resume.Result);
                    return;
                }
                bool restore = _root.XamlRoot is { } root &&
                    IsDescendant(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) as DependencyObject, rows);
                rows.Children.Clear();
                Button? resume = null;
                foreach (var item in items)
                {
                    var caption = FormattableString.Invariant($"{item.Name} · 已看 {item.PositionMs / 1000m:0.###} 秒");
                    if (!ProviderPreview.CanResume(item))
                    {
                        rows.Children.Add(new TextBlock { Text = caption, FontFamily = BodyFont, Foreground = Secondary,
                            TextTrimming = TextTrimming.CharacterEllipsis });
                        continue;
                    }
                    var button = new Button { Content = caption, FontFamily = BodyFont };
                    button.Click += async (_, _) => await PlayAsync(button, item);
                    rows.Children.Add(button);
                    resume = button;
                }
                summary = notice.Text = items.Count == 0 ? "当前没有可继续观看的测试记录。" : $"{items.Count} 项 · 仅指定样片可播放。";
                if (restore) (resume ?? refresh).Focus(FocusState.Programmatic);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Current(cancel)) Failed(error, refreshing: true);
            }
            finally { if (!cancel.IsCancellationRequested) busy = false; }
        }

        _reloadResume = () => _ = RefreshAsync();
        refresh.Click += async (_, _) =>
        {
            if (!busy && _reloadResume is not null && refresh.IsLoaded) await RefreshAsync();
        };
        _reloadResume();
        return refresh;
    }
}
#endif
