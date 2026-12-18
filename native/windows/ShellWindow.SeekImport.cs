using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private Button? _seekImportButton;

    private void AddSeekImport(Panel parent)
    {
        var button = new Button
        {
            Content = "导入快进 / 快退步长", FontFamily = BodyFont, AllowFocusWhenDisabled = true,
        };
        _seekImportButton = button;
        button.Click += async (_, _) => await SelectSeekImport(button);
        parent.Children.Add(button);
    }

    private async Task SelectSeekImport(Button button)
    {
        bool Current() => !_exiting && _selected == ShellPage.Settings && ReferenceEquals(_seekImportButton, button);
        if (_writingPreference || !Current() || button.XamlRoot is not { } root) return;
        _writingPreference = true;
        RefreshChoices();
        _preferenceNotice!.Text = "请选择 JSON 迁移计划（不选择原始设置文件）。";
        string notice = "已取消，未修改设置。";
        bool confirmed = false;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(".json");
            var file = await picker.PickSingleFileAsync();
            if (file is null || !Current()) return;

            string selectedPath = file.Path; // Read the WinRT picker result on the UI thread.
            var plan = await Task.Run(() => SeekImportPlan.Read(selectedPath));
            if (!Current()) return;
            var before = await Task.Run(_seekPreference.PrepareImport);
            if (!Current()) return;
            if (!before.Readable)
            {
                notice = "无法读取当前步长。请先在此页重新设置步长，再导入。";
                return;
            }
            if (before.Seconds == plan.Seconds)
            {
                notice = "当前步长与计划相同，未修改设置。";
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = root, FontFamily = BodyFont, Title = "导入快进 / 快退步长？",
                Content = new TextBlock
                {
                    Text = $"当前 {before.Seconds} 秒 → 导入 {plan.Seconds} 秒\n仅改变原生预览的步长，下次打开视频时生效。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "导入", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            confirmed = true;
            _preferenceNotice!.Text = "正在保存并验证步长…";
            var result = await Task.Run(() => _seekPreference.ConfirmImport(before, plan.Seconds));
            notice = result switch
            {
                SeekPreference.ImportResult.Saved => $"已导入 {plan.Seconds} 秒，下次打开视频时生效。",
                SeekPreference.ImportResult.Unchanged => "当前步长与计划相同，未修改设置。",
                SeekPreference.ImportResult.Stale => "步长在确认前已更改，未导入。请重新选择计划。",
                SeekPreference.ImportResult.Unreadable => "无法读取当前步长，未导入。",
                _ => "无法确认步长是否已保存，请检查当前设置。",
            };
            _ = ReadSeekStep();
        }
        catch (InvalidDataException)
        {
            notice = "计划无效：请选择有效的 JSON 迁移计划（最多 4 KiB，包含两端一致的步长）。";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException
            or InvalidOperationException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            notice = confirmed ? "无法确认步长是否已保存，请检查当前设置。" : "无法读取计划或当前步长，未导入。";
        }
        finally
        {
            _writingPreference = false;
            if (!_exiting && _selected == ShellPage.Settings && _preferenceNotice is { } status)
            {
                RefreshChoices();
                if (Current())
                {
                    status.Text = notice;
                    _ = button.Focus(FocusState.Programmatic);
                }
                else
                {
                    // The picker or dialog belonged to a settings page that was replaced.
                    _ = ReadSeekStep();
                    RefreshChoices();
                    status.Text = "仅用于原生预览，下次打开视频时生效。";
                }
            }
        }
    }
}
