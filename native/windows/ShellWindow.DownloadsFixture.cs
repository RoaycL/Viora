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

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    // Supplied exclusively by the isolated smoke launch. The ordinary preview and Release
    // must not treat this PoC as migrated user Downloads or read any legacy data.
    internal string? DownloadsFixtureDirectory { get; init; }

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

    internal async Task VerifyDownloadsFixtureAsync(byte[] clip)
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
        async Task<Button> OpenDownloadsAsync()
        {
            Invoke(downloads);
            await WaitFor("verified Downloads row", () => _selected == ShellPage.Downloads &&
                _pageFocus is Button { IsLoaded: true, Content: "合成样片 · 离线播放" } row &&
                AutomationProperties.GetAutomationId(row) == "OfflineFixturePlay" &&
                _view.Children.OfType<TextBlock>().Any(block =>
                    AutomationProperties.GetAutomationId(block) == "OfflineFixtureStatus" &&
                    block.Text == DownloadNotice(DownloadsFixture.Outcome.Ready)));
            return (Button)_pageFocus!;
        }

        var stale = await OpenDownloadsAsync();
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
        var row = await OpenDownloadsAsync();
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
