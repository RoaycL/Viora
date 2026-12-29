#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// 设置 → 同步与备份 (lib/features/sync/sync_settings_section.dart): send to a TV, receive here, backup files, WebDAV.
internal sealed partial class ShellWindow
{
    private sealed partial class SettingsPage
    {
        private static string Stamp => $"{DateTime.Now:yyyyMMdd-HHmm}";

        private Action? _stopWebDav;
        private Action? _stopReceiver;

        private void StopWatchingWebDav()
        {
            _stopWebDav?.Invoke();
            _stopWebDav = null;
        }

        private void BuildSync()
        {
            Intro("把这台电脑上的服务器、反向代理、TMDB、弹幕、片头片尾设置一键发送到电视；也可以接收手机或其他电脑发来的配置。发送与接收只在局域网内直接传输，需要输入接收端的四位配对码。关闭页面或无操作五分钟后停止接收。传输未加密，请勿在公共 Wi-Fi 下使用。");
            Entry("发送到电视", "电视上先打开「设置 → 同步与备份 → 接收配置」", null, Send, 24);
            Entry("接收配置", "从手机或其他电脑导入（Windows 可能会询问防火墙权限）", null, Receive);
            Entry("配置备份", "导出全部配置到文件（含密码和 Key，请妥善保存）；导入时与现有配置合并", null, () => Do(Export), action: "导出", icon: PlayerIcons.FileDownloadOutlined,
                more: EngineForm.Small(PlayerIcons.FileUploadOutlined, "导入", "导入配置备份", () => Do(Import)));
            BuildWebDav();
        }

#if DEBUG
        internal async Task ShotOpenAsync(string what)
        {
            Choose(what is "menu" or "order" ? Playback : Sync);
            switch (what)
            {
                case "send": Send(); break;
                case "receive": Receive(); break;
                case "webdav": EditWebDav(); break;
                case "menu":
                case "order":
                    // Choose rebuilds the panel. Its navigation item can be loaded before the
                    // new picker, and a late refresh can replace the picker while we wait.
                    var label = what == "order" ? "资源排序" : "播放缓冲上限";
                    Button? Picker() => _parts.FirstOrDefault(p =>
                        p.Id.StartsWith(label, StringComparison.Ordinal))?.Stops[0].Target as Button;
                    for (var i = 0; i < 100 && Picker() is not { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 }; i++)
                        await Task.Delay(50);
                    if (Picker() is not { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 } picker)
                        throw new TimeoutException($"{label} picker unavailable after 5s, category={_category}, form={FormOpen}");
                    picker.Focus(what == "order" ? FocusState.Keyboard : FocusState.Programmatic);
                    ShellWindow.Invoke(picker);
                    for (var i = 0; i < 100 && !MenuOpen; i++) await Task.Delay(50);
                    if (!MenuOpen) throw new TimeoutException($"{label} picker did not open its options");
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(what));
            }
        }
#endif

        // ---- 发送到电视 ----

        private static readonly (SyncSection Section, string Name, string About)[] Sections =
        [
            (SyncSection.Servers, "媒体服务器", "地址、线路、账号密码"), (SyncSection.Network, "反向代理与播放 UA", "反代地址、播放 UA、客户端名称"),
            (SyncSection.Tmdb, "TMDB", "API Key、自定义地址"), (SyncSection.Danmaku, "弹幕", "弹幕服务器、屏蔽词（字号、条数等显示设置每台设备各自设置）"),
            (SyncSection.Segments, "片头片尾", "数据源开关与 API Key"), (SyncSection.Ratings, "外部评分", "数据源开关与地址；凭据需在「评分」里允许同步"),
            (SyncSection.Subtitles, "在线字幕", "射手网（伪）token、OpenSubtitles 账号"), (SyncSection.Webdav, "WebDAV 同步", "地址、账号、加密口令（电视收到后即可自动同步）"),
        ];

        private void Send()
        {
            IReadOnlyList<LanTarget> found = [];
            LanTarget? target = null;
            var (open, looking) = (true, false);
            var wanted = Sections.Select(s => s.Section).ToHashSet();
            var address = new EngineForm.Field("没找到时手动输入电视上显示的地址", hint: "192.168.1.20:8090");
            var code = new EngineForm.Field("配对码（电视上的 4 位数字）");

            List<FormRow> Rows()
            {
                var state = Words(looking ? "正在查找局域网里的电视…" : $"找到 {found.Count} 台设备", 20, PlayerUi.TextTertiary);
                state.VerticalAlignment = VerticalAlignment.Center;
                var again = EngineForm.Small(PlayerIcons.Refresh, "重新查找", "重新查找", looking ? null : () => _ = Look());
                again.HorizontalAlignment = HorizontalAlignment.Right;
                var rows = new List<FormRow> { new(new Grid { Children = { state, again } }, again) };
                foreach (var device in found)
                {
                    var row = new EngineForm.Toggle(device.Name, target == device, on => { target = on ? device : null; Again(); },
                        $"{device.Host}:{device.Port}{(device.Version is { } v ? $" · v{v}" : "")}", compact: true);
                    rows.Add(new FormRow(row.View, row.View) { Gap = 8 });
                }
                if (!looking && found.Count == 0) rows.Add(address);
                rows.Add(code);
                rows.Add(new FormRow(Words("发送内容", 20, PlayerUi.TextTertiary)));
                foreach (var (section, name, about) in Sections)
                {
                    var toggle = new EngineForm.Toggle(name, wanted.Contains(section), on => { if (on) wanted.Add(section); else wanted.Remove(section); }, about, compact: true);
                    rows.Add(new FormRow(toggle.View, toggle.View) { Gap = 8 });
                }
                return rows;
            }
            void Again() { if (open && FormOpen && shell.Showing(this)) ChangeForm(Rows()); }
            async Task Look()
            {
                looking = true;
                var previous = target;
                target = null;
                found = [];
                Again();
                try { found = await Engine.LanDiscover(); }
                catch (EngineException e) { if (open && shell.Showing(this)) Say(EngineTrialSession.LanMessage(e)); }
                looking = false;
                target = found.Count == 1 ? found[0] : found.FirstOrDefault(t => t == previous);
                Again();
            }

            looking = true;
            OpenFormDialog("发送到电视", "电视上先打开「设置 → 同步与备份 → 接收配置」，选择电视并输入配对码。传输未加密，请使用可信局域网。", Rows(), async () =>
            {
                if (looking) { Say("正在查找电视，请稍后再发送"); return false; }
                // Never send to a stale device or a manual address hidden by the new scan.
                var to = target is { } t ? $"{t.Host}:{t.Port}" : found.Count == 0 ? address.Text.Trim() : "";
                var pin = code.Text.Trim();
                if (to.Length == 0) { Say("先选择一台电视，或输入电视上显示的地址"); return false; }
                if (pin.Length != 4 || !pin.All(char.IsAsciiDigit)) { Say("请输入电视上显示的 4 位配对码"); return false; }
                if (wanted.Count == 0) { Say("至少选择一项要发送的内容"); return false; }
                try
                {
                    Say("电视" + await Engine.LanSend(to, pin, Sections.Select(s => s.Section).Where(wanted.Contains)));
                    return true;
                }
                catch (EngineException e) { Say("发送失败：" + EngineTrialSession.LanMessage(e)); return false; }
            }, "发送", () => { open = false; Draw(); });
            _ = Look();
        }

        // ---- 接收配置 ----

        private void Receive()
        {
            var queue = DispatcherQueue;
            LanReceiver? receiver = null;
            string? trouble = null;
            var closed = false;
            var opening = false;
            var log = new List<string>();
            var code = new Border { Width = 400, Height = 400, Padding = new Thickness(20), CornerRadius = new CornerRadius(14), Background = PlayerUi.Brush(0xFFFFFFFF), VerticalAlignment = VerticalAlignment.Top };
            var state = new StackPanel { Margin = new Thickness(0, 24, 0, 0) };
            var lines = new StackPanel { Spacing = 6, Margin = new Thickness(0, 20, 0, 0) };
            var done = Pill("完成", PlayerIcons.Check, CloseForm);
            Button again = null!;
            again = Pill("重新开始接收", PlayerIcons.Refresh, () => _ = Open());
            var words = new StackPanel { Children = { Words("接收配置", 36, bold: true), Step("1", "手机和这台电脑连同一个 Wi-Fi，用手机相机扫描二维码", 20),
                Step("2", "在打开的网页里填写服务器、代理、Key，点「发送到电视」"), Step("3", "或者在其他电脑的 Viora 里：设置 → 同步与备份 → 发送到电视"), state, lines,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(0, 24, 0, 0), Children = { done, again } } } };
            var row = new Grid { ColumnSpacing = 48 };
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.SizeChanged += (_, e) =>
            {
                // The two action buttons need their own row beside a 400 unit QR.
                var narrow = e.NewSize.Width < 900;
                SetColumnSpan(code, narrow ? 2 : 1);
                SetRow(words, narrow ? 1 : 0);
                SetColumn(words, narrow ? 0 : 1);
                SetColumnSpan(words, narrow ? 2 : 1);
                words.Margin = new Thickness(0, narrow ? 24 : 0, 0, 0);
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(words, 1);
            row.Children.Add(code);
            row.Children.Add(words);
            Paint();
            // Leaving via the navigation rail can unload the whole page without
            // invoking the dialog's close callback.
            row.Unloaded += (_, _) => Stop();
            _stopReceiver = Stop;
            ShowForm(null, null, [new FormRow(row, done, again)], [], 1240, () =>
            {
                Stop();
                if (shell.Showing(this)) Draw();
            }, new Thickness(48));
            _ = Open();

            void Stop()
            {
                if (closed) return;
                closed = true;
                _stopReceiver = null;
                receiver?.Stop();
                receiver?.Dispose();
                receiver = null;
            }

            async Task Open()
            {
                // A second open before the first bind completes would orphan a live receiver.
                if (closed || opening || !shell.Showing(this)) return;
                opening = true;
                var old = receiver;
                (receiver, trouble) = (null, null);
                old?.Stop();
                old?.Dispose();
                Paint();
                try
                {
                    var next = await Engine.LanReceive(() => Ui(Paint), text => Ui(() =>
                    {
                        log.Insert(0, text);
                        if (log.Count > 6) log.RemoveAt(6);
                        Say(text);
                        Paint();
                    }));
                    if (closed || !shell.Showing(this)) { next.Stop(); next.Dispose(); return; }
                    receiver = next;
                    if (next.Addresses().Length == 0) trouble = "没有找到局域网地址：请确认已连接 Wi-Fi 或网线";
                }
                catch (EngineException e) { trouble = "无法开启接收：" + EngineTrialSession.LanMessage(e); }
                finally { opening = false; }
                if (!closed && shell.Showing(this)) Paint();
            }

            // The receiver calls from its own thread.
            void Ui(Action run) => queue.TryEnqueue(() => { if (!closed && shell.Showing(this)) run(); });

            void Paint()
            {
                var running = receiver?.IsRunning() == true;
                var url = running ? receiver!.Url() : null;
                if (url is not null) code.Child = Qr(url, 360);
                else
                {
                    var text = Words(trouble ?? (receiver is null ? "正在开启…" : "已停止"), 22, PlayerUi.Ink, wrap: true);
                    (text.TextAlignment, text.HorizontalAlignment, text.VerticalAlignment) = (TextAlignment.Center, HorizontalAlignment.Center, VerticalAlignment.Center);
                    code.Child = text;
                }
                state.Children.Clear();
                if (url is not null)
                {
                    state.Children.Add(Words("配对码", 20, PlayerUi.TextTertiary));
                    var digits = Words(receiver!.Code(), 72, bold: true);
                    digits.FontWeight = FontWeights.ExtraBold;
                    digits.CharacterSpacing = 250;
                    state.Children.Add(digits);
                    var all = receiver.Addresses();
                    var where = Words($"地址：{all[0]}:{receiver.Port()}{(all.Length > 1 ? $"（其他：{string.Join("、", all.Skip(1).Take(2))}）" : "")}", 22, PlayerUi.TextSecondary, wrap: true);
                    where.Margin = new Thickness(0, 8, 0, 0);
                    state.Children.Add(where);
                }
                else if (receiver?.ClosedByTimeout() == true) state.Children.Add(Words("5 分钟没有操作，已自动停止接收", 22, PlayerUi.TextSecondary, wrap: true));
                lines.Children.Clear();
                foreach (var line in log) lines.Children.Add(Words("· " + line, 18, PlayerUi.TextSecondary, wrap: true));
                again.Visibility = !running && (receiver is not null || trouble is not null) ? Visibility.Visible : Visibility.Collapsed;
            }

            static FrameworkElement Step(string number, string text, double top = 12)
            {
                var mark = Words(number, 18, bold: true);
                (mark.HorizontalAlignment, mark.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
                var line = new Grid { ColumnSpacing = 14, Margin = new Thickness(0, top, 0, 0) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition());
                var say = Words(text, 22, wrap: true);
                SetColumn(say, 1);
                line.Children.Add(new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Background = PlayerUi.Brush(0x29FFFFFF), Child = mark, VerticalAlignment = VerticalAlignment.Top });
                line.Children.Add(say);
                return line;
            }
        }

        /// <summary>A QR code, drawn at whole pixels per module so it scans at any window size.</summary>
        private static Image Qr(string text, double size)
        {
            var matrix = VioraEngineMethods.QrMatrix(text);
            int n = (int)matrix.Size, k = Math.Max(1, 720 / n);
            var bitmap = new WriteableBitmap(n * k, n * k);
            var pixels = new byte[n * k * n * k * 4];
            for (var y = 0; y < n * k; y++)
                for (var x = 0; x < n * k; x++)
                {
                    var ink = matrix.Dark[y / k * n + x / k] ? (byte)0 : (byte)255;
                    var at = (y * n * k + x) * 4;
                    (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = (ink, ink, ink, 255);
                }
            using (var stream = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(bitmap.PixelBuffer)) stream.Write(pixels);
            bitmap.Invalidate();
            var image = new Image { Source = bitmap, Width = size, Height = size };
            AutomationProperties.SetName(image, "接收页面的二维码");
            return image;
        }

        // ---- 配置备份 ----

        private async Task Export()
        {
            if (await SaveAs($"viora-backup-{Stamp}.json", "Viora 备份", ".json") is not { } path) return;
            await File.WriteAllTextAsync(path, Engine.Backup());
            Say("配置已导出：" + path);
        }

        private async Task Import()
        {
            var picker = new FileOpenPicker(shell.AppWindow.Id) { CommitButtonText = "导入" };
            picker.FileTypeFilter.Add(".json");
            if (await picker.PickSingleFileAsync() is not { } file) return;
            Say(Engine.Restore(await File.ReadAllTextAsync(file.Path)));
        }

        private async Task<string?> SaveAs(string name, string kind, string extension)
        {
            var picker = new FileSavePicker(shell.AppWindow.Id) { SuggestedFileName = Path.GetFileNameWithoutExtension(name), DefaultFileExtension = extension };
            picker.FileTypeChoices.Add(kind, [extension]);
            return (await picker.PickSaveFileAsync())?.Path;
        }

        // ---- WebDAV ----

        private void BuildWebDav()
        {
            if (_stopWebDav is null)
            {
                // Auto-sync raises this from a worker. Capture the UI dispatcher here.
                var queue = DispatcherQueue;
                var session = Engine;
                void Changed() => queue.TryEnqueue(() =>
                {
                    if (_stopWebDav is not null && _category == Sync && shell.Showing(this) && !FormOpen && !Busy) Draw();
                });
                session.WebDavChanged += Changed;
                _stopWebDav = () => session.WebDavChanged -= Changed;
            }
            var c = Engine.WebDav();
            var now = Engine.WebDavNow;
            var (set, on) = (c.Url.Length > 0, Engine.WebDavEnabled);
            var host = Uri.TryCreate(c.Url, UriKind.Absolute, out var url) ? url.Host : c.Url;
            var note = !set ? "把全部配置存到 WebDAV（坚果云、群晖、Alist 等），多台设备自动保持一致"
                : !on ? $"已关闭，不再同步（{host}，设置保留，打开开关即可继续）"
                : string.Join(" · ", new[]
                {
                    host, Engine.WebDavAuto ? "自动同步" : "手动同步", c.Passphrase.Length > 0 ? "已加密" : "",
                    now.Message is { } message ? $"{(now.At is { } at ? PlayerRules.Ago(at.ToUnixTimeMilliseconds(), DateTimeOffset.Now) + "：" : "")}{message}" : "",
                }.Where(s => s.Length > 0));
            var more = new List<Control>();
            if (set && on)
            {
                more.Add(EngineForm.Small(PlayerIcons.Sync, "立即同步", "立即同步", now.Running ? null : () => Run(SyncMode.Auto)));
                Button? options = null;
                options = EngineForm.Small(PlayerIcons.MoreHoriz, null, "WebDAV 同步选项", now.Running ? null : () => OpenMenu("WebDAV 同步", () =>
                [
                    new PlayerMenuItem("用本机配置覆盖云端", PlayerIcons.CloudUploadOutlined, () => Run(SyncMode.Upload)) { ClosesAll = true },
                    new PlayerMenuItem("用云端配置覆盖本机", PlayerIcons.CloudDownloadOutlined, () => Run(SyncMode.Download)) { ClosesAll = true },
                ], options!));
                more.Add(options);
            }
            if (set) more.Add(EngineForm.Switch("WebDAV 同步", on, v =>
            {
                Engine.WebDavEnabled = v;
                Say(v ? "已打开 WebDAV 同步" : "已关闭 WebDAV 同步，不再同步");
                Draw();
            }));
            Entry("WebDAV 同步", note, now.Running ? "同步中…" : null, EditWebDav, more: more.ToArray());

            void Run(SyncMode mode) => Do(async () =>
            {
                try { Say(await Engine.SyncNow(mode)); }
                catch (EngineException e) { Say(EngineTrialSession.LanMessage(e)); }
            });
        }

        private void EditWebDav()
        {
            var c = Engine.WebDav();
            var auto = Engine.WebDavAuto;
            var url = new EngineForm.Field("WebDAV 地址", c.Url, "https://dav.jianguoyun.com/dav/",
                help: "所有设备填写同一地址即可同步服务器、反向代理、播放 UA、TMDB、弹幕和片头片尾设置。缓冲等设备相关设置不会同步。");
            var user = new EngineForm.Field("用户名", c.Username);
            var password = new EngineForm.Field("密码（坚果云填应用密码）", c.Password, secret: true);
            var path = new EngineForm.Field("文件路径", c.Path, "Viora/viora-config.json");
            var phrase = new EngineForm.Field("加密口令（可选，所有设备一致）", c.Passphrase, secret: true);
            Form("WebDAV 同步", "同步文件含有服务器密码，建议在所有设备上设置相同的加密口令。",
                "保存并同步", async () =>
            {
                var next = new WebDavConfig(url.Text, path.Text, user.Text, password.Text, phrase.Text);
                try { await Engine.SaveWebDav(next, auto); }
                catch (EngineException e) { Say(EngineTrialSession.LanMessage(e)); return false; }
                if (url.Text.Trim().Length == 0) Say("已关闭 WebDAV 同步");
                else if (!Engine.WebDavEnabled) Say("已保存（WebDAV 同步当前是关闭的）");
                else Do(async () =>
                {
                    try { Say(await Engine.SyncNow(SyncMode.Auto)); }
                    catch (EngineException e) { Say(EngineTrialSession.LanMessage(e)); }
                });
                return true;
            }, url, FormRow.Pair(user, password), FormRow.Pair(path, phrase), new EngineForm.Toggle("自动同步", auto, v => auto = v, "启动时同步一次，修改配置后自动上传", compact: true));
        }
    }
}
#endif
