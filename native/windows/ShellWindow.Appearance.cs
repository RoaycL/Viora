using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private const string AppearanceKey = "compact-navigation-v1";
    private bool _compactNavigation;
    private bool _writingAppearance;
    private bool _appearanceReadable = true;

    private string AppearancePath => Path.Combine(_seekPreference.ProfileDirectory, AppearanceKey);

    private void ReadAppearancePreference()
    {
        var (value, readable) = PreviewSetting.Read(AppearancePath, 0, static value => value is 0 or 1);
        _compactNavigation = value == 1;
        _appearanceReadable = readable;
    }

    private void PopulateAppearanceSettings(SettingsView settings)
    {
        var heading = new TextBlock { Text = "左侧导航栏", FontFamily = BodyFont, Foreground = SettingsMuted };
        settings.Section.Children.Add(heading);
        var scroll = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, IsTabStop = false,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        scroll.Content = row;
        settings.Section.Children.Add(scroll);
        settings.Rows.Add((heading, scroll, row));
        var notice = new TextBlock
        {
            FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap,
            Text = _appearanceReadable ? "居中时，导航栏随项目高度收起。" : "未能读取原生导航栏设置，当前使用默认布局。",
        };
        settings.Section.Children.Add(notice);
        _preferenceNotice = notice;
        var standard = AddChoice("默认");
        var compact = AddChoice("居中");
        WireChoice(standard, false);
        WireChoice(compact, true);
        Refresh();
        Button AddChoice(string text)
        {
            var control = new Button
            {
                Style = (Style)Application.Current.Resources["VioraShellChromeButton"],
                Content = new TextBlock { Text = text, FontFamily = BodyFont },
                AllowFocusWhenDisabled = true,
                VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            AutomationProperties.SetName(control, text);
            row.Children.Add(control);
            return control;
        }

        void WireChoice(Button control, bool value)
        {
            control.GotFocus += (_, _) => PaintSettingChoice(control, _compactNavigation == value);
            control.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() => PaintSettingChoice(control, _compactNavigation == value));
            control.Click += async (_, _) =>
            {
                if (_exiting || _writingAppearance || !ReferenceEquals(_settings, settings) || _compactNavigation == value) return;
                _writingAppearance = true;
                Refresh();
                bool saved = false;
                try
                {
                    await Task.Run(() => PreviewSetting.Write(AppearancePath, value ? 1 : 0));
                    _compactNavigation = value;
                    _appearanceReadable = saved = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // The existing layout stays unchanged when an atomic save fails.
                }
                finally
                {
                    _writingAppearance = false;
                    if (!_exiting)
                    {
                        if (ReferenceEquals(_settings, settings))
                        {
                            Refresh();
                            notice.Text = saved ? "已保存导航栏设置。" : "保存失败，仍使用此前的导航栏布局。";
                        }
                        Layout();
                    }
                }
            };
        }

        void Refresh()
        {
            standard.IsEnabled = compact.IsEnabled = !_writingAppearance;
            PaintSettingChoice(standard, !_compactNavigation);
            PaintSettingChoice(compact, _compactNavigation);
            AutomationProperties.SetItemStatus(standard, _compactNavigation ? "" : "已选择");
            AutomationProperties.SetItemStatus(compact, _compactNavigation ? "已选择" : "");
            _pageFocus = _compactNavigation ? compact : standard;
        }
    }
}
