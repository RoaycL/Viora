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

static async Task RejectSample(CatalogSearch catalog, int index, Func<string?> binding)
{
    try { await catalog.ReadSampleAsync(index, binding, default); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException("Search resolved a stale, unavailable or out-of-scope result.");
}

foreach (string provider in new[] { "emby", "jellyfin" })
{
    using var fixture = new ProviderLoopbackFixture(clip, previewResume: "saved", withholdJellyfinStopAck: false);
    string endpoint = $"{provider}:{fixture.BaseUri.Port}";
    var items = await ProviderPreview.LoadAsync(endpoint, default);
    var catalog = CatalogSearch.Capture(endpoint, items)!;
    var view = items[0].Library;
    Check(catalog.Find("i").SequenceEqual([0, 2]) && catalog.HasSample(0) &&
        CatalogSearch.Capture(endpoint, [items[0], items[0]]) is null, "Wrong result identity or duplicate.");
    var owner = new FixtureSession(new Uri(fixture.BaseUri, "unrelated/"), view.Owner.Provider, view.Owner.UserId, "");
    var revision = owner.BeginViews();
    Check(owner.PublishViews(revision) && CatalogSearch.Capture(endpoint,
        [new("a", "First", "Movie", new("films", "Films", owner, revision))]) is null, "Wrong loopback route.");
    foreach (int index in new[] { -1, 1, 2, 3 })
        await RejectSample(catalog, index, () => endpoint);
    await RejectSample(catalog, 0, () => null);
    await RejectSample(catalog, 0, () => provider == "emby" ? $"jellyfin:{fixture.BaseUri.Port}" : $"emby:{fixture.BaseUri.Port}");
    Check(fixture.Requests == 5 && fixture.LoginCount == 1, "Invalid activation or search caused traffic.");

    var sample = await catalog.ReadSampleAsync(catalog.Find("First").Single(), () => endpoint, default);
    Check(sample.Ticket is { Item: "a", Version: "second", Session: "visit-return", Library.Id: "films" } ticket &&
        !ReferenceEquals(ticket.Library.Owner, view.Owner) && sample.ResumeTicks == 2_500_000 && sample.Bytes.SequenceEqual(clip) &&
        fixture.Requests == 13 && fixture.LoginCount == 2 && fixture.PlaybackInfoReads == 1 &&
        fixture.ProgressReads == 1 && fixture.FixtureStopAttempts.IsEmpty, "No unique reauthenticated version/resume.");
    var stop = await ProviderPreview.ReportStopAsync(sample.Ticket!, 167);
    Check(stop.Response == StopResult.Confirmed && fixture.Requests == 14 && fixture.FixtureStopAttempts.Count == 1,
        "Reauthenticated stop was not accepted exactly once.");

    var renamed = CatalogSearch.Capture(endpoint, [new("a", "Replacement", "Movie", view), items[1], items[2]])!;
    await RejectSample(renamed, 0, () => endpoint);
    await RejectSample(CatalogSearch.Capture(endpoint, [items[0]])!, 0, () => endpoint);
    int checks = 0;
    await RejectSample(catalog, 0, () => ++checks == 1 ? endpoint : null);
    fixture.HideCatalogMovie = true;
    await RejectSample(catalog, 0, () => endpoint);
    fixture.ReturnForeignUser = true;
    try { await catalog.ReadSampleAsync(0, () => endpoint, default); throw new Exception("Foreign login opened movie."); }
    catch (UnauthorizedAccessException) { }
    Check(fixture.PlaybackInfoReads == 1 && fixture.ProgressReads == 1 && fixture.FixtureStopAttempts.Count == 1,
        "Stale or foreign result reached playback.");
}

using (var paused = new ProviderLoopbackFixture(clip, previewResume: "pause"))
{
    string endpoint = $"emby:{paused.BaseUri.Port}";
    var catalog = CatalogSearch.Capture(endpoint, await ProviderPreview.LoadAsync(endpoint, default))!;
    using var cancel = new CancellationTokenSource();
    var opening = catalog.ReadSampleAsync(0, () => endpoint, cancel.Token);
    try
    {
        await paused.ProgressEntered.Task.WaitAsync(TimeSpan.FromSeconds(6));
        cancel.Cancel();
        try { await opening.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("Canceled search published a sample."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }
    finally { paused.ReleaseProgress.TrySetResult(); }
    Check(paused.ProgressReads == 1 && paused.FixtureStopAttempts.IsEmpty, "Canceled activation wrote progress.");
}
Console.WriteLine("Search activation: fresh scoped movie, unavailable/stale/foreign rejection and in-flight cancellation verified.");

if (args.Length == 4)
{
    using var server = new ProviderLoopbackFixture(clip) { SearchSmoke = true };
    await DebugPlayerSmoke.Run(args[3], "VerifySearchWindowAsync", "VIORA_DEBUG_SEARCH_SMOKE",
        "VIORA_WINUI_SEARCH_UI: snapshot interaction verified.", server.BaseUri.Port);
    Check(server.Requests == 15 && server.LoginCount == 3 &&
        server.WideCatalogAttempts.Select(x => x.Offset).SequenceEqual(["0", "100", "0", "100", "0", "100"]),
        "Expected only the initial load, failed page-two refresh and explicit recovery.");
    Console.WriteLine("VIORA_WINUI_SEARCH: explicit submit, second page and zero extra fixture requests verified.");

    using var play = new ProviderLoopbackFixture(clip, previewResume: "saved");
    await DebugPlayerSmoke.Run(args[3], "VerifySearchPlaybackWindowAsync", "VIORA_DEBUG_SEARCH_SMOKE",
        "VIORA_WINUI_SEARCH_PLAY_UI: sample returned to its focused result.", play.BaseUri.Port, flagValue: "play");
    Check(play.Requests == 14 && play.LoginCount == 2 && play.PlaybackInfoReads == 1 &&
        play.ProgressReads == 1 && play.FixtureStopAttempts.SequenceEqual(["valid-emby"]),
        "Expected one load, one reauthenticated two-page movie resolution and one stop.");
    Console.WriteLine("VIORA_WINUI_SEARCH_PLAY: focused result, decoded frame and Back focus verified.");
}
