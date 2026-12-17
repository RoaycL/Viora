using Microsoft.UI.Xaml;

namespace Viora.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if DEBUG
        if (System.Environment.GetEnvironmentVariable("VIORA_DEBUG_AUDIO_SMOKE") == "1")
        {
            RunAudioSmoke();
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
        bool search = System.Environment.GetEnvironmentVariable("VIORA_DEBUG_SEARCH_SMOKE") == "1";
        if (search || System.Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG_SMOKE") == "1")
        {
            RunCatalogSmoke(search);
            return;
        }
#endif
        _window = new ShellWindow();
        _window.Activate();
    }

#if DEBUG
    private async void RunCatalogSmoke(bool search)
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
            if (search)
            {
                await shell.VerifySearchWindowAsync();
                System.Console.WriteLine("VIORA_WINUI_SEARCH_UI: snapshot interaction verified.");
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
