#!/usr/bin/env dotnet
#:include DebugPlayerSmoke.cs
#:include ProviderLoopbackFixture.cs
#:include ../ProviderDiscovery.cs
#:include ../SeekPosition.cs
#:include ../ProviderPreview.cs
#:include ../CatalogPreview.cs
#:include ../CatalogSearch.cs
#:include ../ProviderPlaybackInfo.cs
#:property PublishAot=false
using System.Runtime.InteropServices;
using Viora.WinUI;
using static Viora.WinUI.ProviderDiscovery;

if (args is not ([_, _] or [_, _, "--window", _]))
    throw new ArgumentException("Pass the Rust library and synthetic loopback clip; optionally --window <Debug exe>.");
string library = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(CatalogSearch).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(library) : IntPtr.Zero);

static void Check(bool pass, string what)
{
    if (!pass) throw new InvalidOperationException("Search: " + what);
}

var clip = File.ReadAllBytes(args[1]);
Check(CatalogPreview.IsFixtureClip(clip), "Expected the synthetic fixture only.");
using (var server = new ProviderLoopbackFixture(clip) { SearchSmoke = true })
{
    string endpoint = $"emby:{server.BaseUri.Port}";
    var items = await ProviderPreview.LoadAsync(endpoint, default);
    var catalog = CatalogSearch.Capture(endpoint, items) ?? throw new Exception("Valid snapshot rejected");
    Check(catalog.Count == 102 && catalog[101].Title == ProviderLoopbackFixture.WideCatalogTitle(101) &&
        catalog.Find("　１０１　").SequenceEqual([101]) && catalog.Find(catalog[101].Title).SequenceEqual([101]) &&
        catalog.Find("雪国").SequenceEqual(Enumerable.Range(0, 100)) && catalog.Find("不存在").Length == 0 &&
        catalog.Find("　 ").Length == 0, "Incomplete, reordered or fabricated results.");
    Check(server.Requests == 5 && server.WideCatalogAttempts.Select(x => x.Offset).SequenceEqual(["0", "100"]),
        "Search requested data beyond the two-page load.");
    var view = items[0].Library;
    var rows = new[] { new CatalogItem("0", "Skyfall", "Movie", view), new CatalogItem("1", "Sky", "Series", view) };
    var copy = CatalogSearch.Capture(endpoint, rows)!;
    rows[1] = rows[0];
    Check(copy.Find("ＳＫＹ").SequenceEqual([1, 0]) && copy[1].Id == "1", "Lost exact rank or immutable row identity.");
    Check(CatalogSearch.Capture($"jellyfin:{server.BaseUri.Port}", items) is null, "Wrong provider accepted.");
    var other = new LibraryView("films", "Movies", view.Owner, view.Revision);
    Check(CatalogSearch.Capture(endpoint, [items[0], new("x", "Guest", "Movie", other)]) is null, "Mixed views accepted.");
    try { copy.Find(new string('海', 86)); throw new Exception("Oversize query was accepted."); }
    catch (ArgumentOutOfRangeException) { }
    try { copy.Find("\ud800"); throw new Exception("Invalid UTF-16 passed through."); }
    catch (System.Text.EncoderFallbackException) { }
    try
    {
        var bad = CatalogSearch.Capture(endpoint, [items[0], new("x", new string('x', 513), "Movie", view)])!;
        bad.Find("雪国");
        throw new Exception("An invalid trailing title produced partial results.");
    }
    catch (InvalidDataException) { }
    await ListFixtureViewsAsync(view.Owner, TimeSpan.FromSeconds(5), default);
    Check(CatalogSearch.Capture(endpoint, items) is null, "Stale ownership accepted.");
    try { await ProviderPreview.LoadAsync(endpoint, default); throw new Exception("Failed refresh published a partial page."); }
    catch (InvalidDataException) { }
    var rebuilt = CatalogSearch.Capture(endpoint, await ProviderPreview.LoadAsync(endpoint, default));
    Check(rebuilt?.Find("１０１").Single() == 101 && server.Requests == 16, "Recovery did not refetch both pages.");
    server.ReturnForeignUser = true;
    try { await ProviderPreview.LoadAsync(endpoint, default); throw new Exception("Wrong account accepted."); }
    catch (UnauthorizedAccessException) { }
}
using (var server = new ProviderLoopbackFixture(clip))
{
    string endpoint = $"jellyfin:{server.BaseUri.Port}";
    var catalog = CatalogSearch.Capture(endpoint, await ProviderPreview.LoadAsync(endpoint, default));
    Check(catalog?.Find("third").Single() == 2 && server.Requests == 5, "Jellyfin page two or request count.");
    server.HideCatalogMovie = true;
    var empty = CatalogSearch.Capture(endpoint, await ProviderPreview.LoadAsync(endpoint, default));
    Check(empty is { Count: 0 } && empty.Find("third").Length == 0, "Verified empty catalog mistaken for unavailable.");
}
Console.WriteLine("Search projection: complete scoped Emby/Jellyfin catalogs and Rust title matching verified.");

if (args.Length == 4)
{
    using var server = new ProviderLoopbackFixture(clip) { SearchSmoke = true };
    await DebugPlayerSmoke.Run(args[3], "VerifySearchWindowAsync", "VIORA_DEBUG_SEARCH_SMOKE",
        "VIORA_WINUI_SEARCH_UI: snapshot interaction verified.", server.BaseUri.Port);
    Check(server.Requests == 15 && server.LoginCount == 3 &&
        server.WideCatalogAttempts.Select(x => x.Offset).SequenceEqual(["0", "100", "0", "100", "0", "100"]),
        "Expected only the initial load, failed page-two refresh and explicit recovery.");
    Console.WriteLine("VIORA_WINUI_SEARCH: explicit submit, second page and zero extra fixture requests verified.");
}
