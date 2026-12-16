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
        var refresh = new Button { Content = "刷新继续观看", FontFamily = BodyFont };
        var notice = new TextBlock { FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var rows = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = "继续观看 · 模拟 Emby", FontFamily = BodyFont, Foreground = White, FontSize = 24 });
        body.Children.Add(refresh);
        body.Children.Add(notice);
        body.Children.Add(rows);
        string summary = "";
        bool busy = false;

        bool Current(CancellationToken cancel)
        {
            if (cancel.IsCancellationRequested || _exiting || _selected != ShellPage.History) return false;
            if (ResumeEndpoint() == endpoint) return true;
            rows.Children.Clear();
            summary = notice.Text = "模拟服务已更改，请重新进入观看记录。";
            return false;
        }

        void Failed(Exception error)
        {
            if (error is UnauthorizedAccessException)
            {
                rows.Children.Clear();
                summary = notice.Text = "测试账号已失效，请重新进入观看记录。";
                return;
            }
            notice.Text = error is InvalidDataException ? error.Message : $"无法读取测试服务。 (0x{error.HResult:X8})";
            if (rows.Children.Count > 0) notice.Text += " 仍显示上次结果。";
        }

        async Task PlayAsync(Button source, ProviderDiscovery.ResumeItem row)
        {
            if (busy || !source.IsLoaded || !rows.Children.Contains(source) || _resumeStop is null) return;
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
                notice.Text = "正在读取继续观看…";
                if ((_playerWindow?.CatalogStopReport ?? _catalogStopReport) is { } report) await report.WaitAsync(cancel);
                var items = await Task.Run(() => ProviderPreview.LoadResumeAsync(endpoint, cancel), cancel);
                if (!Current(cancel)) return;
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
                summary = notice.Text = items.Count == 0 ? "当前没有可继续观看的测试记录。" : "最多显示 20 项，仅指定样片可播放。";
                if (restore) (resume ?? refresh).Focus(FocusState.Programmatic);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Current(cancel)) Failed(error);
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
