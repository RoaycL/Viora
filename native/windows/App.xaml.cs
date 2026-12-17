using Microsoft.UI.Xaml;

namespace Viora.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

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
        _window = new ShellWindow();
        _window.Activate();
    }

#if DEBUG
    private async void RunHttpsFixtureWindow(string[] arguments)
    {
        HttpsFixtureWindow? fixture = null;
        System.Security.Cryptography.X509Certificates.X509Certificate2? root = null;
        bool finish = true;
        try
        {
            var launch = HttpsFixtureLaunch.Parse(arguments);
            root = launch.LoadRoot();
            fixture = new HttpsFixtureWindow(launch, root);
            root = null; // The window owns this process-only root.
            _window = fixture;
            fixture.Activate();
            await fixture.LoadAsync();
            if (!launch.Smoke) { finish = false; return; }
            await fixture.VerifyAsync();
            System.Console.WriteLine(launch.ResumeCase is null ?
                "viora_https_winui_window=passed" : "viora_https_winui_resume=passed");
        }
        catch (System.OperationCanceledException) when (fixture is { IsFixtureClosed: true }) { }
        catch (System.Exception error)
        {
            string stage = error is System.TimeoutException ? error.Message : error.GetType().Name;
            System.Console.Error.WriteLine($"Synthetic HTTPS window failed: {stage}");
            System.Environment.ExitCode = 1;
        }
        finally
        {
            root?.Dispose();
            if (finish)
            {
                if (fixture is { IsFixtureClosed: false }) fixture.Close();
                Exit();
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
