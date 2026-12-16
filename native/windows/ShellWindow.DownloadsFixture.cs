#if DEBUG
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Phase = Viora.WinUI.DownloadRangeLoopback.Phase;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    // Supplied exclusively by the isolated smoke launch. The ordinary preview and Release
    // must not treat this PoC as migrated user Downloads or read any legacy data.
    internal string? DownloadsFixtureDirectory { get; init; }
    internal DownloadRangeLoopback? DownloadsTransfer { get; init; }

    private static string DownloadNotice(DownloadsFixture.Outcome outcome) => outcome switch
    {
        DownloadsFixture.Outcome.Empty => "离线测试 · 暂无下载",
        DownloadsFixture.Outcome.Ready => "离线测试 · 1 项已验证下载",
        DownloadsFixture.Outcome.IndexMissing => "离线测试 · 找不到下载记录",
        DownloadsFixture.Outcome.InvalidIndex => "离线测试 · 下载记录不可读取",
        DownloadsFixture.Outcome.FileMissing => "离线测试 · 下载文件已丢失",
        _ => "离线测试 · 下载未通过校验，无法播放",
    };

    private void ShowDownloadsFixture(string directory)
    {
        var snapshot = DownloadsFixture.Read(directory);
        var notice = new TextBlock
        {
            Text = DownloadNotice(snapshot.Result), FontFamily = BodyFont, Foreground = Secondary,
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetAutomationId(notice, "OfflineFixtureStatus");
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        _view.Children.Add(notice);
        if (DownloadsTransfer is { State: not Phase.Completed } transfer)
        {
            ShowDownloadButtons(transfer, notice);
            return;
        }
        if (snapshot.Result != DownloadsFixture.Outcome.Ready) return;

        var row = new Button { Content = "合成样片 · 离线播放", FontFamily = BodyFont };
        AutomationProperties.SetAutomationId(row, "OfflineFixturePlay");
        row.Click += (_, _) =>
        {
            if (_exiting || _selected != ShellPage.Downloads || row != _pageFocus) return;
            // The listed status is not a lease. Re-open and verify the same selected
            // copy now, then pass the actual verified bytes without reopening by path.
            var current = DownloadsFixture.Read(directory);
            notice.Text = DownloadNotice(current.Result);
            if (current is not { Result: DownloadsFixture.Outcome.Ready, Clip: { } clip })
            {
                _pageFocus = null;
                SelectedRailButton().Focus(FocusState.Programmatic);
                _view.Children.Remove(row);
                return;
            }
            if (_playerWindow is not null)
            {
                notice.Text = "请先关闭当前播放器，再播放离线样片。";
                return;
            }
            row.Focus(FocusState.Programmatic);
            PlaySample(new ProviderPreview.Sample(clip, ResumeTicks: 0, Ticket: null));
        };
        _view.Children.Add(row);
        _pageFocus = row;
    }

    private void ShowDownloadButtons(DownloadRangeLoopback transfer, TextBlock notice)
    {
        var action = new Button { FontFamily = BodyFont };
        AutomationProperties.SetAutomationId(action, "DownloadFixtureAction");
        _view.Children.Add(action);
        _pageFocus = action;
        bool Current() => !_exiting && _selected == ShellPage.Downloads && action == _pageFocus;
        void Refresh()
        {
            var state = transfer.State;
            if (state == Phase.Completed)
            {
                Show(ShellPage.Downloads);
                SelectPage(ShellPage.Downloads);
                return;
            }
            var progress = $"{transfer.Received} / {CatalogPreview.FixtureClipLength} B";
            (action.Content, notice.Text) = state switch
            {
                Phase.Idle => ("开始下载", "合成样片 · 未下载"),
                Phase.Downloading => ("暂停", "下载中 · " + progress),
                Phase.Paused => ("继续下载", "已暂停 · " + progress),
                Phase.Cancelled => ("已取消", "本次下载已取消"),
                _ => ("无法继续", "下载未通过校验，无法播放"),
            };
            action.IsEnabled = state is Phase.Idle or Phase.Downloading or Phase.Paused;
        }
        action.Click += async (_, _) =>
        {
            if (!Current() || !action.IsEnabled) return;
            action.IsEnabled = false;
            var phase = transfer.State;
            notice.Text = phase switch
            {
                Phase.Idle => "正在连接测试源…",
                Phase.Downloading => "正在暂停…",
                _ => "正在继续下载…",
            };
            try
            {
                if (phase == Phase.Idle) await transfer.StartAsync();
                else if (phase == Phase.Downloading) await transfer.PauseAsync();
                else if (phase == Phase.Paused) await transfer.ResumeAsync();
            }
            catch (InvalidDataException) when (transfer.State is Phase.Cancelled or Phase.Failed)
            {
                // A timeout or navigation invalidated the previously displayed action.
            }
            if (!Current()) return; // navigation and close invalidate the prior control
            Refresh();
            if (Current() && action.IsEnabled) action.Focus(FocusState.Programmatic);
        };
        Refresh();
    }

    private async Task VerifyDownloadButtonsAsync(Func<string, Func<bool>, Task> waitFor, bool pauseOnly, bool restored)
    {
        var transfer = DownloadsTransfer!;
        foreach (var (text, phase) in new[]
        {
            ("开始下载", Phase.Idle), ("暂停", Phase.Downloading), ("继续下载", Phase.Paused),
        })
        {
            if (restored && phase != Phase.Paused) continue;
            await waitFor(text, () => transfer.Failure != null || _selected == ShellPage.Downloads &&
                _pageFocus is Button { IsLoaded: true, IsEnabled: true } action && action.Content as string == text &&
                AutomationProperties.GetAutomationId(action) == "DownloadFixtureAction");
            if (transfer.State != phase || transfer.Failure != null)
                throw new InvalidDataException($"Unexpected transfer phase before {text}: {transfer.State}.", transfer.Failure);
            if (phase == Phase.Paused)
            {
                if (transfer.RequestCount != (restored ? 0 : 1) || transfer.Received != DownloadRangeLoopback.Cut ||
                    DownloadsFixture.Read(transfer.Root).Result != DownloadsFixture.Outcome.Paused)
                    throw new InvalidDataException("Lost checkpoint or unexpected automatic request.");
                if (pauseOnly) return;
            }
            Invoke((Button)_pageFocus!);
        }
        await waitFor("resume", () => transfer.State is Phase.Completed or Phase.Failed);
        if (transfer.State != Phase.Completed || transfer.RequestCount != (restored ? 1 : 2))
            throw new InvalidDataException("Resume did not verify the file.", transfer.Failure);
    }

    internal async Task VerifyDownloadsFixtureAsync(byte[] clip, bool pauseOnly, bool restored)
    {
        var budget = Stopwatch.StartNew();
        async Task WaitFor(string stage, Func<bool> ready)
        {
            while (!ready())
            {
                if (budget.Elapsed > TimeSpan.FromSeconds(24))
                    throw new TimeoutException($"Offline Downloads smoke timed out at {stage}.");
                await Task.Delay(40);
            }
        }

        await WaitFor("visible WinUI shell", () => Hwnd(this) != IntPtr.Zero && AppWindow.IsVisible &&
            _root.XamlRoot is { IsHostVisible: true } && _root.ActualWidth > 0);
        var downloads = _nav.Single(page => page.Page == ShellPage.Downloads).Button;
        async Task<Button> FindPlayAsync()
        {
            await WaitFor("verified Downloads row", () => _selected == ShellPage.Downloads &&
                _pageFocus is Button { IsLoaded: true, Content: "合成样片 · 离线播放" } row &&
                AutomationProperties.GetAutomationId(row) == "OfflineFixturePlay" &&
                _view.Children.OfType<TextBlock>().Any(block =>
                    AutomationProperties.GetAutomationId(block) == "OfflineFixtureStatus" &&
                    block.Text == DownloadNotice(DownloadsFixture.Outcome.Ready)));
            return (Button)_pageFocus!;
        }

        Invoke(downloads);
        if (DownloadsTransfer != null)
        {
            await VerifyDownloadButtonsAsync(WaitFor, pauseOnly, restored);
            if (pauseOnly) return;
        }
        else
        {
            var stale = await FindPlayAsync();
            var media = Path.Combine(DownloadsFixtureDirectory!, DownloadsFixture.MediaFile);
            File.Delete(media);
            Invoke(stale);
            await WaitFor("missing file causes row removal and rail focus", () => _pageFocus is null &&
                !_view.Children.Contains(stale) && ReferenceEquals(downloads, FocusManager.GetFocusedElement(_root.XamlRoot)));
            if (_playerWindow is not null || !_view.Children.OfType<TextBlock>().Any(block =>
                AutomationProperties.GetAutomationId(block) == "OfflineFixtureStatus" &&
                block.Text == DownloadNotice(DownloadsFixture.Outcome.FileMissing)))
                throw new InvalidOperationException("A vanished offline object remained playable or failed silently.");

            File.WriteAllBytes(media, clip);
            Invoke(_nav.Single(page => page.Page == ShellPage.Home).Button);
            await WaitFor("Home before reload", () => _selected == ShellPage.Home);
            Invoke(downloads);
        }
        var row = await FindPlayAsync();
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalogSmokeFrame = frame;
        try
        {
            Invoke(row);
            await WaitFor("distinct native player HWND and decoded frame",
                () => _playerWindow is { } player && Hwnd(player) != IntPtr.Zero && Hwnd(player) != Hwnd(this) &&
                    player.AppWindow.IsVisible && player.Content.XamlRoot is { IsHostVisible: true } && frame.Task.IsCompleted);
            await frame.Task;
            var opened = _playerWindow!;
            opened.Close();
            await WaitFor("focus returns to the same Downloads row", () => _playerWindow is null &&
                _selected == ShellPage.Downloads && ReferenceEquals(row, FocusManager.GetFocusedElement(_root.XamlRoot)));
            if (opened.CatalogStopReport is not null)
                throw new InvalidOperationException("Offline player attempted a provider stop.");
        }
        finally { _catalogSmokeFrame = null; }
    }
}
#endif
