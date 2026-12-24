#if VIORA_ENGINE
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI;

// The engine's settings inside the stable 设置 page: each section of the stable app gets its
// rows (title, what is set now, click to change). Changing opens the same dialogs the engine
// pages use, over this window; the result shows under the rows.
internal sealed partial class ShellWindow
{
    private EngineTrialWindow? _settingsDialogs;
    private TextBlock? _engineSettingsNote;

    private void PopulateEngineSettings(SettingsView settings, int category)
    {
        var name = settings.Categories[category].Label.Text;
        var engine = Engine;
        var s = engine.Settings;
        string Or(string value, string empty) => string.IsNullOrWhiteSpace(value) ? empty : value;
        (string Title, string Now, Func<Task> Change)[] rows = name switch
        {
            "播放" =>
            [
                ("播放 User-Agent", Or(s.UserAgent, "Viora 自己的"), () => Dialog(1)),
                ("在线字幕（OpenSubtitles / 射手网）",
                    s.Subtitles is var sub && (sub.OsUsername.Length > 0 || sub.AssrtToken.Length > 0) ? "已填账号" : "没有填账号，搜索不到时用不了", () => Dialog(3)),
            ],
            "片头片尾" =>
            [
                ("片头片尾数据源", string.Join(" → ", s.Segments().Sources.Where(p => p.Enabled).Select(p => p.Label)) is { Length: > 0 } order ? order : "都没开",
                    () => Dialog(10)),
            ],
            "弹幕" => [("弹幕", s.Danmaku.Enabled ? $"开 · {s.Danmaku.Servers.Length} 个自己的服务器" + (s.Danmaku.UseBuiltin ? " · 内置弹弹play" : "") : "关", () => Dialog(6))],
            "媒体服务器" =>
            [
                ("服务器（登录、切换、删除保存的密码）", $"{engine.Servers().Length} 台", () => { OpenEngine(EngineMode.Library); return Task.CompletedTask; }),
                ("资源库", "服务器卡片、媒体库和海报墙", () => { SelectPage(ShellPage.Library); return Task.CompletedTask; }),
            ],
            "接口与网络" =>
            [
                ("反向代理", Or(s.ProxyBase, "不用"), () => Dialog(0)),
                ("TMDB", (s.Tmdb.ApiKey.Length > 0 ? "自己的 Key" : "内置 Key") + (s.Tmdb.UseProxy ? " · 经反向代理" : ""), () => Dialog(2)),
                ("外部评分（OMDb / Trakt / MDBList）", "IMDb、烂番茄、Metacritic、Trakt", () => Dialog(4)),
            ],
            "同步与备份" =>
            [
                ("WebDAV 同步", Or(engine.WebDav().Url, "没设置"), () => Dialog(7)),
                ("接收配置（手机扫码 / 别的设备发来）", "在局域网里打开一个配对码", () => Dialog(11)),
                ("发送配置到局域网里的设备", "找开着「接收配置」的电视或电脑", () => Dialog(12)),
                ("从稳定版导入", "服务器、设置、播放时间", () => Dialog(9)),
            ],
            "家长控制" => [("儿童模式", s.Parental() is { Enabled: true } kids ? $"已开启 · {kids.MaxAge} 岁以下" : "关", () => Dialog(5))],
            "关于与更新" => [("检查更新", $"当前版本 {engine.AppVersion}", () => Dialog(8))],
            _ => [],
        };
        if (rows.Length == 0) return;
        foreach (var (title, now, change) in rows) settings.Section.Children.Add(SettingRow(title, now, change, settings, category));
        double k = ShellLayout.Scale(_root.ActualWidth > 0 ? _root.ActualWidth : 1920);
        _engineSettingsNote = new TextBlock { FontFamily = BodyFont, Foreground = SettingsMuted, TextWrapping = TextWrapping.Wrap, FontSize = 17 * k };
        settings.Section.Children.Add(_engineSettingsNote);
        settings.Section.Children.Add(new TextBlock
        {
            Text = "密码和 Key 存在 Windows 凭据管理器，不进数据库；WebDAV 同步会带上这些设置。",
            FontFamily = BodyFont, Foreground = SettingsMuted, TextWrapping = TextWrapping.Wrap, FontSize = 15 * k, Margin = new Thickness(0, 12 * k, 0, 0),
        });
        if (_pageFocus is null && settings.Section.Children.OfType<Button>().FirstOrDefault() is { } first) _pageFocus = first;
    }

    private Button SettingRow(string title, string now, Func<Task> change, SettingsView settings, int category)
    {
        // Sized like the shell's own settings rows (LayoutSettings scales by the window width).
        double k = ShellLayout.Scale(_root.ActualWidth > 0 ? _root.ActualWidth : 1920);
        var body = new Grid { ColumnSpacing = 16 * k, IsHitTestVisible = false };
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { Spacing = 4 * k };
        text.Children.Add(new TextBlock { Text = title, FontFamily = BodyFont, Foreground = White, FontSize = 19 * k, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = now, FontFamily = BodyFont, Foreground = SettingsMuted, FontSize = 16 * k, TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(text);
        var chevron = new FontIcon { Glyph = "\uE76C", FontSize = 16 * k, Foreground = SettingsMuted, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 1);
        body.Children.Add(chevron);
        var button = new Button
        {
            Content = body, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center, Background = SettingsChoiceFill, BorderThickness = new Thickness(0),
            MinHeight = 56 * k, CornerRadius = new CornerRadius(14 * k), Padding = new Thickness(20 * k, 8 * k, 20 * k, 8 * k),
            Margin = new Thickness(0, 0, 0, ShellSettingsLayout.GroupGap * k),
        };
        button.Click += async (_, _) =>
        {
            try { await change(); }
            catch (Exception e) { SayInSettings(EngineTrialSession.Describe(e)); }
            // The row texts follow what was saved.
            if (_selected == ShellPage.Settings && ReferenceEquals(_settings, settings) && settings.ActiveCategory == category)
            {
                var note = _engineSettingsNote?.Text;
                Show(ShellPage.Settings);
                if (category != 0) SelectSettingsCategory(category);
                if (!string.IsNullOrEmpty(note)) SayInSettings(note);
            }
        };
        return button;
    }

    private void SayInSettings(string text)
    {
        if (_engineSettingsNote is { } note) note.Text = text;
    }

    /// <summary>One of the engine's settings dialogs, shown over this window.</summary>
    private Task Dialog(int index)
    {
        if (_root.XamlRoot is not { } root) return Task.CompletedTask;
        _settingsDialogs ??= new EngineTrialWindow(EngineMode.Settings, Engine);
        return _settingsDialogs.OpenSettingFor(index, root, SayInSettings);
    }
}
#endif
