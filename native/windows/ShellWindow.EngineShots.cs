#if VIORA_ENGINE && DEBUG
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Windows.Graphics.Imaging;

namespace Viora.WinUI;

// CI only (Debug builds): VIORA_SHOTS_DIR=<dir> walks the server pages and saves a PNG of
// each, to set beside the stable app's. VIORA_SHOTS_JELLYFIN=<address> signs in to a public
// demo server (user "demo", no password) when nothing is saved. Then the window closes.
internal sealed partial class ShellWindow
{
    private void StartEngineShots()
    {
        if (Environment.GetEnvironmentVariable("VIORA_SHOTS_DIR") is not { Length: > 0 } dir) return;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1920, 1080));
        _ = Run();

        async Task Run()
        {
            var log = Path.Combine(dir, "shots.log");
            Directory.CreateDirectory(dir);
            void Note(string line) => File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
            Viora.WinUI.Mpv.MpvTrace.Sink = Note;
            try
            {
                if (Engine.LastServer() is null && Environment.GetEnvironmentVariable("VIORA_SHOTS_JELLYFIN") is { Length: > 0 } demo)
                {
                    await Engine.SignIn(ServerKind.Jellyfin, demo, "demo", "");
                    Note("signed in to the demo server");
                }
                Show(ShellPage.Home);
                await Shot("1-home", 15);
                SelectPage(ShellPage.Library);
                await Shot("2-library", 3);
                var record = Engine.Servers().First();
                var libraries = await Engine.OpenServer(record.Id) ?? [];
                GoDeeper(ShowEngineLibrary);
                ShowEngineServer(record, libraries);
                await Shot("3-server", 10);
                var library = libraries.FirstOrDefault(l => l.Name.Length > 0);
                if (library is not null)
                {
                    await OpenEngineLibrary(library);
                    await Shot("4-library-grid", 8);
                    var items = await Engine.Items(library.Id);
                    if (items.FirstOrDefault() is { } item)
                    {
                        OpenEngineDetail(new HomeTile.Item(item), Brush(0xFF172336));
                        await Shot("5-detail", 8);
                        ClosePopulatedDetail();
                        try
                        {
                            await PlayOnEngine(item);
                            if (_mpvWindow is { } mpv)
                            {
                                mpv.AppWindow.Resize(new Windows.Graphics.SizeInt32(1920, 1080));
                                await Task.Delay(TimeSpan.FromSeconds(12));
                                await Shot("5b-player", 1, mpv.ShotRoot);
                                Note($"player state: {mpv.ShotState}");
                                var probe = await mpv.ShotProbe();
                                Note($"mpv picture: {(probe is { } p ? $"top 0x{p.Top:X8} bottom 0x{p.Bottom:X8}" : "none")}");
                                await mpv.OpenTestPattern();
                                await Task.Delay(TimeSpan.FromSeconds(6));
                                var pattern = await mpv.ShotProbe();
                                Note($"mpv test pattern (blue over red): {(pattern is { } q ? $"top 0x{q.Top:X8} bottom 0x{q.Bottom:X8}" : "none")}; {mpv.ShotState}");
                                await Shot("5c-mpv-pattern", 1, mpv.ShotRoot);
                                mpv.Close();
                            }
                            else if (_playerWindow is { } player)
                            {
                                player.AppWindow.Resize(new Windows.Graphics.SizeInt32(1920, 1080));
                                await Shot("5b-player", 4, player.ShotRoot);
                                await Task.Delay(TimeSpan.FromSeconds(8));
                                Note($"player state: {player.ShotState}");
                                player.Close();
                            }
                        }
                        catch (Exception e) { Note($"player: {e.GetType().Name}: {EngineTrialSession.Describe(e)}"); }
                    }
                }
                SelectPage(ShellPage.History);
                await Shot("6-history", 6);
                SelectPage(ShellPage.Favorites);
                await Shot("7-favorites", 6);
                SelectPage(ShellPage.Search);
                await RunSearch("the");
                await Shot("8-search", 6);
                SelectPage(ShellPage.Downloads);
                await Shot("8b-downloads", 3);
                SelectPage(ShellPage.Settings);
                await Shot("9-settings", 3);
                SelectSettingsCategory(4);
                await Shot("10-settings-network", 3);
                Note("done");
            }
            catch (Exception e)
            {
                Note($"failed: {e.GetType().Name}: {EngineTrialSession.Describe(e)}");
                await Shot("failed", 1);
            }
            finally
            {
                Close();
            }

            async Task Shot(string name, int settleSeconds, UIElement? what = null)
            {
                await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
                var capture = new RenderTargetBitmap();
                await capture.RenderAsync(what ?? _root);
                var pixels = (await capture.GetPixelsAsync()).ToArray();
                using var stream = File.Create(Path.Combine(dir, name + ".png")).AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)capture.PixelWidth, (uint)capture.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
                Note($"{name}: {capture.PixelWidth}x{capture.PixelHeight}");
            }
        }
    }
}
#endif
