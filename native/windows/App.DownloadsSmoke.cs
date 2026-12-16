#if DEBUG
using System;
using System.IO;

namespace Viora.WinUI;

public partial class App
{
    private async void RunDownloadsSmoke()
    {
        ShellWindow? shell = null;
        DirectoryInfo? data = null;
        try
        {
            if (Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") != "1" ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VIORA_DEBUG_PROVIDER")))
                throw new InvalidOperationException("Offline Downloads smoke requires the debug player and no provider.");

            data = Directory.CreateTempSubdirectory("viora-winui-downloads-smoke-");
            using var embedded = typeof(CatalogPreview).Assembly.GetManifestResourceStream("Viora.Debug.Loopback.mp4")
                ?? throw new InvalidDataException("Missing embedded offline fixture.");
            var clip = new byte[CatalogPreview.FixtureClipLength];
            embedded.ReadExactly(clip);
            if (embedded.ReadByte() != -1 || !CatalogPreview.IsFixtureClip(clip))
                throw new InvalidDataException("Invalid embedded offline fixture.");
            File.WriteAllText(Path.Combine(data.FullName, DownloadsFixture.IndexFile), DownloadsFixture.CompletedIndex);
            File.WriteAllBytes(Path.Combine(data.FullName, DownloadsFixture.MediaFile), clip);

            shell = new ShellWindow(new SeekPreference(Path.Combine(data.FullName, "seek")),
                                    new ProviderDraftStore(Path.Combine(data.FullName, "drafts")))
            {
                DownloadsFixtureDirectory = data.FullName,
            };
            _window = shell;
            shell.Activate();
            await shell.VerifyDownloadsFixtureAsync(clip);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"VIORA_WINUI_DOWNLOADS failed: {error}");
            Environment.ExitCode = 1;
        }
        finally
        {
            try
            {
                shell?.Close();
                if (data is not null)
                {
                    File.Delete(Path.Combine(data.FullName, DownloadsFixture.MediaFile));
                    File.Delete(Path.Combine(data.FullName, DownloadsFixture.IndexFile));
                    // Never recursively delete anything, and fail if the smoke made unexpected writes.
                    data.Delete();
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"VIORA_WINUI_DOWNLOADS cleanup failed: {error}");
                Environment.ExitCode = 1;
            }
            finally
            {
                if (Environment.ExitCode == 0) Console.WriteLine(DownloadsFixture.WindowMarker);
                Exit();
            }
        }
    }
}
#endif
