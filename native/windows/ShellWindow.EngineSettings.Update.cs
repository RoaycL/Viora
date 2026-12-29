#if VIORA_ENGINE
using System;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    // A download outlives the settings page. Only the window can start an installer.
    private sealed class InstallerDownload(UpdateInfo info)
    {
        public readonly UpdateInfo Info = info;
        public long Received;
        public long? Total = info.Size;
        public bool Installing;
    }

    private InstallerDownload? _installer;
    private string? _installError;

    private void ReportDownload(InstallerDownload transfer, long received, long? total)
    {
        // A queued tick can arrive after verification failed or a retry started.
        if (_exiting || _installer != transfer || transfer.Installing || received < transfer.Received) return;
        transfer.Received = received;
        transfer.Total = total ?? transfer.Total;
        PaintDownload(progressOnly: true);
    }

    private void PaintDownload(bool progressOnly = false)
    {
        if (!_exiting && _enginePage is SettingsPage { IsLoaded: true } settings) settings.PaintUpdate(progressOnly);
    }

    private async void DownloadAndInstall(UpdateInfo info)
    {
        if (_installer is not null || _exiting) return;
        var transfer = _installer = new InstallerDownload(info);
        _installError = null;
        PaintDownload();
        try
        {
            var queue = DispatcherQueue;
            var path = await Engine.DownloadUpdate(info, Path.Combine(Path.GetTempPath(), "Viora", "update"),
                (received, total) => queue.TryEnqueue(() => ReportDownload(transfer, received, total)));
            if (_exiting) return;
            transfer.Installing = true;
            PaintDownload();
            using var installer = Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
            }) ?? throw new InvalidOperationException("未能启动更新安装包，请重试");
            Quit();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _installer = null;
            if (_exiting) return;
            _installError = e is InvalidOperationException ? e.Message : EngineTrialSession.Describe(e);
            AppLog.Write($"operation=update stage={(transfer.Installing ? "install" : "download")} outcome=failed received={transfer.Received} total={transfer.Total} errorCode={e.GetType().Name}");
            PaintDownload();
            if (_enginePage is not SettingsPage { OnAbout: true }) SayOnHome(_installError);
        }
    }

    private sealed partial class SettingsPage
    {
        private Action<bool>? _paintUpdateRow, _paintUpdateDialog;
        private object? _check;
        private string? _checkMessage;
        private bool _checkFailed;

        internal bool OnAbout => _category == About;

        private void LeaveUpdate()
        {
            _check = null;
            _paintUpdateRow = null;
            if (_paintUpdateDialog is not null) CloseForm();
        }

        internal void PaintUpdate(bool progressOnly = false)
        {
            _paintUpdateRow?.Invoke(progressOnly);
            _paintUpdateDialog?.Invoke(progressOnly);
        }

        private void UpdateRow()
        {
            var check = Pill("检查更新", PlayerIcons.Refresh, CheckNow);
            var meter = new UpdateMeter();
            var line = new Grid { ColumnSpacing = 24 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(meter, 1);
            line.Children.Add(check);
            line.Children.Add(meter);
            Put("check", line, 20, check);
            var hint = Engine.HasUpdateSource ? "" : "请先在「接口与网络 → 应用更新」里填写 latest.json 地址";
            _paintUpdateRow = progressOnly =>
            {
                var active = shell._installer;
                if (progressOnly && active is not null) { meter.Progress(active); return; }
                PillLabel(check, active is not null ? "查看进度" : _check is not null ? "检查中…" : "检查更新");
                meter.Show(active, shell._installError ?? _checkMessage ?? hint, shell._installError is not null || _checkFailed);
            };
            _paintUpdateRow(false);
        }

        private async void CheckNow()
        {
            if (_check is not null || HasOverlay || !OnAbout || !shell.Showing(this)) return;
            if (shell._installer is { } active)
            {
                ShowUpdate(active.Info);
                return;
            }
            var request = _check = new object();
            shell._installError = _checkMessage = null;
            _checkFailed = false;
            PaintUpdate();
            try
            {
                var info = await Engine.CheckUpdate();
                if (_check != request || !IsLoaded || !shell.Showing(this)) return;
                _checkMessage = info is null ? "已是最新版本" : $"发现新版本 {info.Label}";
                if (info is not null && !HasOverlay) ShowUpdate(info);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (_check != request) return;
                _checkFailed = true;
                _checkMessage = e is InvalidOperationException ? e.Message : EngineTrialSession.Describe(e);
            }
            finally
            {
                if (_check == request)
                {
                    _check = null;
                    if (IsLoaded && shell.Showing(this)) PaintUpdate();
                }
            }
        }

        private void ShowUpdate(UpdateInfo info)
        {
            var notes = Words(string.IsNullOrWhiteSpace(info.Notes) ? "（没有更新说明）" : info.Notes, 20, PlayerUi.TextSecondary, wrap: true);
            notes.LineHeight = 30;
            var meter = new UpdateMeter { Margin = new Thickness(0, 24, 0, 0) };
            var later = Pill("稍后", null, CloseForm);
            var install = Pill("下载并安装", PlayerIcons.Download, () => shell.DownloadAndInstall(info));
            void PaintDialog(bool progressOnly)
            {
                var active = shell._installer;
                if (progressOnly && active is not null) { meter.Progress(active); return; }
                var failed = shell._installError is not null;
                meter.Visibility = active is null && !failed ? Visibility.Collapsed : Visibility.Visible;
                meter.Show(active, shell._installError ?? "", failed);
                PillLabel(later, active is null ? "稍后" : "收起");
                PillLabel(install, active switch
                {
                    { Installing: true } => "安装中…",
                    not null => "下载中…",
                    null => failed ? "重试" : "下载并安装",
                });
                if (active is not null && install.FocusState != FocusState.Unfocused) later.Focus(FocusState.Programmatic);
                install.IsEnabled = active is null;
            }
            PaintDialog(false);
            ShowForm($"发现新版本 {info.Label}", null, [new FormRow(notes)], [later, install], 880,
                () => _paintUpdateDialog = null, new Thickness(44, 36, 44, 36), meter);
            _paintUpdateDialog = PaintDialog;
        }

        private sealed class UpdateMeter : StackPanel
        {
            private readonly TextBlock _text = PlayerUi.Text(20, color: PlayerUi.TextSecondary, tabular: true);
            private readonly ProgressBar _bar = new()
            {
                Minimum = 0, Maximum = 100, Height = 8, Foreground = PlayerUi.Brush(Accent),
                Background = PlayerUi.Brush(0x29FFFFFF), Visibility = Visibility.Collapsed,
            };

            public UpdateMeter()
            {
                VerticalAlignment = VerticalAlignment.Center;
                Spacing = 10;
                _text.TextWrapping = TextWrapping.Wrap;
                AutomationProperties.SetName(_bar, "更新下载进度");
                Children.Add(_text);
                Children.Add(_bar);
            }

            public void Show(InstallerDownload? download, string message, bool error)
            {
                _bar.Visibility = download is null ? Visibility.Collapsed : Visibility.Visible;
                _text.Foreground = PlayerUi.Brush(error ? Bad : PlayerUi.TextSecondary);
                if (download is null)
                {
                    _bar.IsIndeterminate = false;
                    _text.Text = message;
                }
                else if (download.Installing)
                {
                    _bar.IsIndeterminate = false;
                    _bar.Value = 100;
                    _text.Text = "校验通过，正在启动安装程序…";
                }
                else Progress(download);
            }

            public void Progress(InstallerDownload download)
            {
                var received = PlayerRules.FileSize(download.Received);
                _bar.IsIndeterminate = download.Total is not > 0;
                if (download.Total is > 0 and var total)
                {
                    var percent = Math.Clamp(download.Received * 100.0 / total, 0, 100);
                    _bar.Value = percent;
                    _text.Text = $"正在下载 · {received} / {PlayerRules.FileSize(total)}  ·  {(int)percent}%";
                }
                else _text.Text = $"正在下载 · {received}";
            }
        }
    }
}
#endif
