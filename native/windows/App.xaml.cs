using System;
using Microsoft.UI.Xaml;
#if VIORA_ENGINE
using Viora.WinUI.EngineTrial;
#endif

namespace Viora.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
#if VIORA_ENGINE
        // Observe, never mark a failing XAML operation as handled.
        UnhandledException += (_, e) => AppLog.Fault("Xaml", e.Exception);
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (e.Exception.HResult is unchecked((int)0x80070490) or unchecked((int)0xC000027B))
                AppLog.XamlFailure(e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Fault("AppDomain", e.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) => AppLog.Fault("Task", e.Exception);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppLog.Stop();
#endif
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if DEBUG
        var arguments = System.Environment.GetCommandLineArgs();
        if (HttpsFixtureLaunch.Requested(arguments))
        {
            RunHttpsFixtureWindow(arguments);
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_AUDIO_SMOKE") == "1")
        {
            RunAudioSmoke();
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_RATE_SMOKE") == "1")
        {
            RunPlaybackRateSmoke();
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_SUBTITLE_SMOKE") == "1")
        {
            RunSubtitleSmoke();
            return;
        }
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_DOWNLOADS_SMOKE") == "1")
        {
            RunDownloadsSmoke();
            return;
        }
        var search = System.Environment.GetEnvironmentVariable("VIORA_DEBUG_SEARCH_SMOKE");
        if (search is "1" or "play" || System.Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG_SMOKE") == "1")
        {
            RunCatalogSmoke(search);
            return;
        }
#endif
#if VIORA_ENGINE
        StartShell();
    }

    /// <summary>One Viora however often it is started: a second start brings the first one's window back.</summary>
    private async void StartShell()
    {
        if (System.Environment.GetEnvironmentVariable("VIORA_SHOTS_DIR") is not { Length: > 0 })
        {
            var first = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey("viora-main");
            if (!first.IsCurrent)
            {
                await first.RedirectActivationToAsync(Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs());
                Exit();
                return;
            }
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            first.Activated += (_, _) => queue.TryEnqueue(() => (_window as ShellWindow)?.Restore());
        }
        AppLog.Start(EnginePlaces.LogDir);
        var shell = new ShellWindow();
        _window = shell;
        shell.Closed += (_, _) => { _window = null; AppLog.Write("operation=window stage=closed"); };
        shell.Activate();
        shell.StartDesktop();
    }
#else
        _window = new ShellWindow();
        _window.Activate();
    }
#endif

#if DEBUG
    private async void RunHttpsFixtureWindow(string[] arguments)
    {
        Window? host = null;
        HttpsFixtureCatalog? fixture = null;
        System.IO.DirectoryInfo? scratch = null;
        System.Security.Cryptography.X509Certificates.X509Certificate2? root = null;
        bool closed = false, keepDetached = false;
        void CleanupProfile()
        {
            if (scratch is not { } owned) return;
            scratch = null;
            owned.Delete(recursive: true);
        }
        try
        {
            var launch = HttpsFixtureLaunch.Parse(arguments);
            if (launch.InShell)
            {
                RateSmokeInput.RequireHostedProcess();
                if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") == "1")
                    throw new System.InvalidOperationException("Do not combine scoped HTTPS with the legacy catalog fixture.");
            }
            root = launch.LoadRoot();
            if (launch.InShell)
            {
                // Only the owned hosted shell uses this disposable settings/drafts profile.
                scratch = System.IO.Directory.CreateTempSubdirectory("viora-https-shell-");
                var shell = new ShellWindow(new SeekPreference(System.IO.Path.Combine(scratch.FullName, "seek")),
                    new ProviderDraftStore(System.IO.Path.Combine(scratch.FullName, "drafts")));
                host = shell;
                shell.OfferSyntheticLibrary(launch);
            }
            else
            {
                host = new Window { Title = "Viora · HTTPS 合成片库" };
                fixture = new HttpsFixtureCatalog(host, launch, root);
                root = null; // The catalog owns this process-only root.
                host.Content = fixture.Surface;
            }
            host.Closed += (_, _) =>
            {
                closed = true;
                fixture?.Dispose();
                CleanupProfile();
            };
            _window = host;
            host.Activate();
            if (host is ShellWindow shellHost)
            {
                await shellHost.VerifySyntheticLibraryAsync();
                System.Console.WriteLine("viora_https_winui_shell_library=passed");
            }
            else
            {
                await fixture!.LoadDetachedAsync();
                if (!launch.Smoke) { keepDetached = true; return; }
                await fixture.VerifyAsync();
            }
            System.Console.WriteLine(launch.ResumeCase is null ?
                "viora_https_winui_window=passed" : "viora_https_winui_resume=passed");
        }
        catch (System.OperationCanceledException) when (closed) { }
        catch (System.Exception error)
        {
            string stage = error is System.TimeoutException ? error.Message : error.GetType().Name;
            System.Console.Error.WriteLine($"Synthetic HTTPS window failed: {stage}");
            System.Environment.ExitCode = 1;
        }
        finally
        {
            root?.Dispose();
            if (!keepDetached)
            {
                try { if (!closed) host?.Close(); }
                finally
                {
                    fixture?.Dispose();
                    CleanupProfile();
                    Exit();
                }
            }
        }
    }

    private async void RunCatalogSmoke(string? search)
    {
        ShellWindow? shell = null;
        System.IO.DirectoryInfo? data = null;
        try
        {
            data = System.IO.Directory.CreateTempSubdirectory("viora-winui-smoke-");
            shell = new ShellWindow(new SeekPreference(System.IO.Path.Combine(data.FullName, "seek")),
                                    new ProviderDraftStore(System.IO.Path.Combine(data.FullName, "drafts")));
            _window = shell;
            shell.Activate();
            if (search is "1" or "play")
            {
                await shell.VerifySearchWindowAsync(search == "play");
                System.Console.WriteLine(search == "play"
                    ? "VIORA_WINUI_SEARCH_PLAY_UI: sample returned to its focused result."
                    : "VIORA_WINUI_SEARCH_UI: snapshot interaction verified.");
                return;
            }
            await shell.VerifyCatalogWindowAsync();
            System.Console.WriteLine("VIORA_WINUI_SMOKE: catalog rows, player HWND, decoded frame, and return focus verified.");
        }
        catch (System.Exception error)
        {
            System.Console.Error.WriteLine($"VIORA_WINUI_SMOKE failed: {error}");
            System.Environment.ExitCode = 1;
        }
        finally
        {
            try { shell?.Close(); }
            finally
            {
                data?.Delete();
                Exit();
            }
        }
    }
#endif
}
