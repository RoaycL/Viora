#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Viora.WinUI;

public partial class App
{
    private async void RunSettingsSearchProof()
    {
        ShellWindow? shell = null;
        string? control = null;
        try
        {
            RateSmokeInput.RequireHostedProcess();
            string runner = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? "";
            string phase = Environment.GetEnvironmentVariable("VIORA_SETTINGS_SEARCH_PHASE") ?? "";
            int width = Environment.GetEnvironmentVariable("VIORA_SETTINGS_SEARCH_WIDTH") switch { "960" => 960, "1600" => 1600, _ => 0 };
            if (!Path.IsPathFullyQualified(runner) || width == 0 || phase is not ("search" or "appearance-save" or "appearance-reopen") ||
                Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/native/windows-settings-local-search-v2-proof" ||
                Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") != "push" ||
                Environment.GetEnvironmentVariable("GITHUB_JOB") != "runtime")
                throw new InvalidOperationException("Exact disposable Settings UI verification only.");
            string work = Path.Combine(runner,"viora-settings-search-proof");
            control = Path.Combine(work,$"{phase}-{width}");
            string profile = Path.Combine(work,phase == "search" ? $"profile-{width}" : "isolated-appearance");
            if (!File.Exists(Path.Combine(control,"owned-fixture")) ||
                !Directory.Exists(profile) ||
                (new DirectoryInfo(control).Attributes & FileAttributes.ReparsePoint) != 0 ||
                (new DirectoryInfo(profile).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Expected scoped local synthetic profile.");
            var seek = new SeekPreference(Path.Combine(profile,"seek-step-v1"));
            if (phase == "search")
            {
                seek.Write(10);
                new SubtitlePreference(profile).Write(SubtitleChoice.English);
                PreviewSetting.Write(Path.Combine(profile,"compact-navigation-v1"),0);
            }
            shell = new ShellWindow(seek,new ProviderDraftStore(Path.Combine(profile,"drafts")))
                { Title = "Viora owned Settings search aperture" };
            _window = shell;
            shell.Activate();
            await shell.VerifyOwnedSettingsSearch(control,profile,phase,width);
            Console.WriteLine($"VIORA_OWNED_SETTINGS_SEARCH {phase} {width}x{(width == 1600 ? 900 : 540)} pid={Environment.ProcessId}");
            Console.Out.Flush();
            await Task.Delay(170);
            SettingsSearchProofInput.AltF4(WinRT.Interop.WindowNative.GetWindowHandle(shell));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            if (control is not null && Directory.Exists(control)) File.WriteAllText(Path.Combine(control,"failed"),e.ToString());
            Environment.ExitCode = 1;
            Exit();
        }
    }
}

internal sealed partial class ShellWindow
{
    internal async Task VerifyOwnedSettingsSearch(string control,string profile,string phase,int width)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int height = width == 1600 ? 900 : 540;
        bool Owned() => RateSmokeInput.OwnsForeground(hwnd);
        object? FocusTarget() => FocusManager.GetFocusedElement(_root.XamlRoot);
        string FocusIdentity(FrameworkElement? node) => node is null ? "none" :
            node.GetType().Name + ":" + node.Name + "/'" +
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(node) + "'/" +
            (node is Control c ? $"focus={c.FocusState},stop={c.IsTabStop},index={c.TabIndex}" : "non-control");
        string FocusName() => FocusIdentity(FocusTarget() as FrameworkElement);
        void Need(bool yes,string step)
        {
            if (!yes) throw new InvalidOperationException(step + "; focus=" + FocusName() + "; selected=" + _selected);
        }
        async Task Wait(string stage,Func<bool> ready,int ms = 6500)
        {
            var time = Stopwatch.StartNew();
            while (!ready())
            {
                if (_exiting || time.ElapsedMilliseconds > ms)
                    throw new TimeoutException(stage + "; activeCategory=" + _settings?.ActiveCategory + "; focus=" + FocusName());
                await Task.Delay(20);
            }
        }
        void Trace(string line) => File.AppendAllText(Path.Combine(control,"trace.txt"),line + "\n");
        void Key(ushort key) => SettingsSearchProofInput.Key(hwnd,key);
        async Task Click(FrameworkElement target)
        {
            await Wait("actual visible owned pointer target measured: " + FocusIdentity(target), () => Owned() &&
                target.IsLoaded && target.ActualWidth > 0 && target.ActualHeight > 0 && target.Visibility == Visibility.Visible);
            var p = target.TransformToVisual(_root).TransformPoint(new Point(target.ActualWidth/2,target.ActualHeight/2));
            SettingsSearchProofInput.Move(hwnd,p,false);
            await Task.Delay(65);
            SettingsSearchProofInput.Click(hwnd);
        }
        async Task TabTo(FrameworkElement target)
        {
            await Wait("result participates in native layout before real Tab", () => target.IsLoaded &&
                target.ActualWidth > 0 && target.ActualHeight > 0 && target.Visibility == Visibility.Visible);
            Trace($"real Tab target {FocusIdentity(target)}; from {FocusName()}; " +
                $"root={_root.TabFocusNavigation}, results={_settings?.SearchView.ResultsHost.TabFocusNavigation}");
            for (int i = 0; i < 35 && !ReferenceEquals(FocusTarget(),target); i++)
            {
                Key(0x09);
                await Task.Delay(65);
                Trace($"real Tab hop {i + 1}: {FocusName()}; same={ReferenceEquals(FocusTarget(),target)}");
            }
            Need(ReferenceEquals(FocusTarget(),target),"Real Tab did not reach exact visible result");
            Trace($"real Tab exact result focus acquired: {FocusIdentity(target)}");
        }
        bool PopupOpen() => VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot)
            .Any(p => p.IsOpen && p.Child is not ToolTip);

        File.WriteAllText(Path.Combine(control,"ready"),Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        await Wait("actual exact 96-DPI viewport",() => File.Exists(Path.Combine(control,"start")) &&
            Owned() && AppWindow.ClientSize.Width == width && AppWindow.ClientSize.Height == height &&
            _root.XamlRoot.RasterizationScale == 1,16000);
        var settingsButton = _nav.Single(x => x.Page == ShellPage.Settings).Button;
        await Click(settingsButton);
        await Wait("actual Settings body mounted",() => _selected == ShellPage.Settings &&
            _settings is { Panel.IsLoaded:true, SearchView.Input.IsLoaded:true });
        var view = _settings!;
        var search = view.SearchView;
        var appearance = view.Categories.Single(x => x.SearchKey == SearchCategory.Appearance).Button;
        var playback = view.Categories.Single(x => x.SearchKey == SearchCategory.Playback).Button;
        if (phase != "search")
        {
            await Click(appearance);
            await Wait("actual appearance preference mounted",() => ReferenceEquals(view,_settings) &&
                view.ActiveCategory == 6 && view.Rows.Count == 1 && view.Rows[0].Options.Children.Count == 2);
            var compact = (Button)view.Rows[0].Options.Children[1];
            if (phase == "appearance-save")
            {
                Need(!_compactNavigation && _rail.VerticalAlignment != VerticalAlignment.Center,
                    "The independent appearance profile was not fresh");
                await Click(compact);
            }
            await Wait("true centered rail and native persisted readback",() => _compactNavigation &&
                _rail.VerticalAlignment == VerticalAlignment.Center &&
                PreviewSetting.Read(AppearancePath,0,static value => value is 0 or 1) == (1,true));
            Trace($"{phase} actual centered rail={_rail.VerticalAlignment}; persisted=1; PID={Environment.ProcessId}");
            File.WriteAllText(Path.Combine(control,"result"),Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            return;
        }

        string[] paths = ["subtitle-v1","seek-step-v1","compact-navigation-v1"];
        var before = paths.ToDictionary(x => x,x => (Bytes:File.ReadAllBytes(Path.Combine(profile,x)),
            Stamp:File.GetLastWriteTimeUtc(Path.Combine(profile,x)).Ticks));
        int writes = 0;
        using var watcher = new FileSystemWatcher(profile) {
            Filter = "*-v1*", NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
        };
        watcher.Changed += (_,_) => Interlocked.Increment(ref writes);
        watcher.Created += (_,_) => Interlocked.Increment(ref writes);
        watcher.Deleted += (_,_) => Interlocked.Increment(ref writes);
        watcher.Renamed += (_,_) => Interlocked.Increment(ref writes);
        watcher.EnableRaisingEvents = true;
        void NoWrites(string where)
        {
            Need(Volatile.Read(ref writes) == 0 && paths.All(name =>
                File.Exists(Path.Combine(profile,name)) &&
                File.GetLastWriteTimeUtc(Path.Combine(profile,name)).Ticks == before[name].Stamp &&
                File.ReadAllBytes(Path.Combine(profile,name)).SequenceEqual(before[name].Bytes)),
                "Settings search wrote a preference at " + where);
        }
        await Wait("native editor measured at the actual client size", () => view.Search.ActualWidth > 100 &&
            search.Input.ActualWidth > 50 && search.Input.ActualHeight > 10);
        bool boxFits = Math.Abs(view.Search.ActualWidth - 340 * search.Scale) <= 2 &&
            search.Input.ActualHeight <= view.Search.ActualHeight + .1;
        Trace($"actual box {view.Search.ActualWidth:F2}x{view.Search.ActualHeight:F2}, input {search.Input.ActualWidth:F2}x{search.Input.ActualHeight:F2}, scale={search.Scale:F3}, fits={boxFits}");
        async Task<string[]> Query(string word,int count)
        {
            if (!ReferenceEquals(FocusTarget(),search.Input)) await Click(search.Input);
            await Wait("real pointer focus reached the native TextBox", () => ReferenceEquals(FocusTarget(),search.Input));
            SettingsSearchProofInput.SelectAll(hwnd);
            if (word.Length == 0) Key(0x08);
            else SettingsSearchProofInput.CommittedText(hwnd,word);
            await Wait("native committed query and expected number of rows",() => search.Input.Text == word && search.Rows.Count == count &&
                search.ResultsHost.Visibility == (string.IsNullOrWhiteSpace(word) ? Visibility.Collapsed : Visibility.Visible) &&
                search.Rows.All(row => row.Button.IsLoaded && row.Button.ActualWidth > 0 && row.Button.ActualHeight > 0));
            var names = search.Rows.Select(row => row.Title.Text).ToArray();
            Trace($"committed input '{word}' -> rows [{string.Join(", ",names)}]");
            return names;
        }
        async Task Returned(int category)
        {
            await Wait("result routes category and restores harmless native text focus",() =>
                _selected == ShellPage.Settings && ReferenceEquals(view,_settings) &&
                view.ActiveCategory == category && ReferenceEquals(FocusTarget(),search.Input) &&
                search.Input.Text.Length == 0 && search.ResultsHost.Visibility == Visibility.Collapsed);
            NoWrites("result route to category " + category);
        }

        Need((await Query("导航",1)).Single() == "左侧导航栏","Expected actual supported appearance search result");
        Key(0x0d); // Enter in the editor is not a result activation.
        await Task.Delay(120);
        Need(view.ActiveCategory == 0 && ReferenceEquals(FocusTarget(),search.Input),"Editor Enter triggered a result");
        Key(0x1b); // Native editor keeps Escape; never sends it to the Shell back route.
        await Task.Delay(120);
        Need(_selected == ShellPage.Settings && ReferenceEquals(FocusTarget(),search.Input),"Editor Escape navigated the shell");
        NoWrites("editor Enter/Esc");
        _ = await Query("左侧 导航",1);
        var cross = search.Rows.Single().Button;
        await Click(cross);
        await Returned(6);
        Need(!_compactNavigation && _rail.VerticalAlignment != VerticalAlignment.Center,"Search clicked the actual navigation preference");

        Need((await Query("SUBTITLE",1)).Single() == "默认字幕","English search should match the existing subtitle setting");
        await TabTo(search.Rows.Single().Button);
        SettingsSearchProofInput.RepeatEnter(hwnd);
        await Returned(0);
        Key(0x0d);
        Key(0x0d);
        await Task.Delay(120);
        Need(ReferenceEquals(FocusTarget(),search.Input),"Repeated Enter escaped the harmless text editor");
        NoWrites("repeat Enter after actual result");

        Need((await Query("快进 秒",1)).Single() == "快进 / 快退步长","Expected committed Chinese AND terms");
        var staleButton = search.Rows.Single().Button;
        var stalePeer = FrameworkElementAutomationPeer.FromElement(staleButton) ??
            FrameworkElementAutomationPeer.CreatePeerForElement(staleButton);
        var stale = stalePeer?.GetPattern(PatternInterface.Invoke) as IInvokeProvider;
        _ = await Query("在线字幕",0);
        Need(search.Results.Children.OfType<TextBlock>().Single().Text == "没有找到已接入的设置",
            "Unsupported old setting showed a fabricated hit");
        if (stale is not null)
        {
            try { stale.Invoke(); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
            await Task.Delay(160);
        }
        Need(search.Input.Text == "在线字幕" && search.Rows.Count == 0 && view.ActiveCategory == 0,
            "A stale result from a preceding query activated");
        _ = await Query("导入",0);
        _ = await Query("TMDB",0);
        _ = await Query("",0);
        Need(search.CategoriesHost.Visibility == Visibility.Visible,"Clearing did not restore categories");
        NoWrites("unsupported/no results and real Ctrl+A+Backspace");

        _ = await Query("快进 秒",1);
        await TabTo(search.Rows.Single().Button);
        Key(0x0d);
        await Returned(0); // Same category must not focus the mutable original choice.
        Need(!PopupOpen(),"Search opened a picker or any other transient");
        if (view.SubtitleHelp is not { } info) throw new InvalidOperationException("Missing existing subtitle InfoTip.");
        await Click(info.Button);
        await Wait("existing actual Subtitle InfoTip opened",() => info.Details.IsOpen);
        Key(0x1b);
        await Wait("InfoTip retains its original first Escape priority",() => !info.Details.IsOpen && _selected == ShellPage.Settings);
        NoWrites("existing Subtitle InfoTip Escape");

        _ = await Query("导航",1);
        var oldView = view;
        await Click(_nav.Single(x => x.Page == ShellPage.Home).Button);
        await Wait("actual Home navigation unmounted the stale search",() => _selected == ShellPage.Home && _settings is null);
        await Click(settingsButton);
        await Wait("actual Settings entry mounted a new editor",() => _settings is { SearchView.Input.IsLoaded:true } mounted &&
            !ReferenceEquals(mounted,oldView));
        Need(_settings!.SearchView.Input.Text.Length == 0 && !_settings.SearchView.Composing,
            "The search leaked across Settings mounts");
        NoWrites("fresh Settings mount");
        Need(boxFits,"The measured native editor did not fit the old Settings search aperture");
        Trace("actual committed Unicode (not physical IME), unchanged preference bytes/timestamps and zero write events");
        File.WriteAllText(Path.Combine(control,"result"),Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }
}
#endif
