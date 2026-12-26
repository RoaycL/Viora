using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Viora.WinUI.ProviderDiscovery;

namespace Viora.WinUI;

// Debug-only: the fixture supplies a port, never a URI, credentials, or a media path.
internal static class ProviderPreview
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    internal static (int Provider, Uri Origin) ParseEndpoint(string endpoint)
    {
        var parts = endpoint.Split(':');
        if (parts.Length != 2 || parts[0] is not ("emby" or "jellyfin") ||
            !ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port < 1024 || parts[1] != port.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("测试服务配置无效，请使用 emby:端口 或 jellyfin:端口。");
        int provider = parts[0] == "emby" ? 1 : 2;
        string scenario = provider == 1 ? "valid-emby" : "jellyfin";
        return (provider, new Uri($"http://127.0.0.1:{port}/fixture/login/{scenario}/"));
    }

    private static async Task<FixtureSession> AuthenticateAsync(string endpoint, CancellationToken cancel,
        FixtureLogin loginKind)
    {
        var (provider, origin) = ParseEndpoint(endpoint);
        var probe = await ProbeAsync(origin, provider, Deadline, cancel);
        if (probe != Result.Identified) throw new InvalidDataException($"测试服务发现失败：{probe}。");
        var login = await SignInFixtureAsync(origin, provider, Deadline, cancel, loginKind);
        if (login.Result == Result.Rejected) throw new UnauthorizedAccessException();
        return login.Session ?? throw new InvalidDataException($"测试登录失败：{login.Result}。");
    }

    internal static async Task<IReadOnlyList<CatalogItem>> LoadAsync(string endpoint, CancellationToken cancel,
        FixtureLogin loginKind = FixtureLogin.Primary)
    {
        var account = await AuthenticateAsync(endpoint, cancel, loginKind);
        // A substituted identity must not publish even an empty catalog.
        if (account.UserId != (loginKind == FixtureLogin.OtherAccount ? "fixture-other-id" : "fixture-user-id"))
            throw new UnauthorizedAccessException();
        return await LoadCatalogAsync(account, cancel);
    }

    private static async Task<IReadOnlyList<CatalogItem>> LoadCatalogAsync(FixtureSession account, CancellationToken cancel)
    {
        var views = await ListFixtureViewsAsync(account, Deadline, cancel);
        if (views.Views is null) throw new InvalidDataException($"测试片库列表读取失败：{views.Result}。");
        var films = views.Views.SingleOrDefault(view => view.Id == "films")
            ?? throw new InvalidDataException("未找到指定测试片库 films。");
        var catalog = await ListFixtureItemsAsync(account, films, Deadline, cancel);
        cancel.ThrowIfCancellationRequested();
        return catalog.Items ?? throw new InvalidDataException($"测试片库分页读取失败：{catalog.Result}。");
    }

    internal static bool HasSample(string id, string type) => id == "a" && type == "Movie";

    internal static bool CanPlay(CatalogItem item) =>
        HasSample(item.Id, item.Type) && item.Library.Id == "films" && item.Library.Owner.OwnsView(item.Library);

    private static async Task<FixtureSession> CollectionAccountAsync(string endpoint, CancellationToken cancel,
        FixtureLogin login)
    {
        var account = await AuthenticateAsync(endpoint, cancel, login);
        if (account.Provider != 1 || account.UserId != "fixture-user-id") throw new UnauthorizedAccessException();
        return account;
    }

    internal static async Task<(Result Result, IReadOnlyList<FavoriteItem>? Items)> LoadFavoritesAsync(
        string endpoint, CancellationToken cancel)
    {
        var account = await CollectionAccountAsync(endpoint, cancel, FixtureLogin.Primary);
        return await ListFixtureFavoritesAsync(account, TimeSpan.FromSeconds(10), cancel);
    }

    internal readonly record struct History(
        (Result Result, IReadOnlyList<ResumeItem>? Items) Resume,
        (Result Result, IReadOnlyList<PlayedItem>? Items) Played);

    internal static async Task<History> LoadHistoryAsync(string endpoint, CancellationToken cancel)
    {
        var account = await CollectionAccountAsync(endpoint, cancel, FixtureLogin.Primary);
        var resume = ListFixtureResumeAsync(account, Deadline, cancel);
        var played = ListFixturePlayedAsync(account, Deadline, cancel);
        await Task.WhenAll(resume, played);
        cancel.ThrowIfCancellationRequested();
        var history = new History(await resume, await played);
        if (history.Resume.Result == Result.Rejected || history.Played.Result == Result.Rejected)
            throw new UnauthorizedAccessException();
        return history;
    }

    internal static bool CanResume(ResumeItem row) => HasSample(row.Id, row.Type);

    internal static async Task<Sample> ReadResumeSampleAsync(string endpoint, ResumeItem row, CancellationToken cancel)
    {
        // A list entry is not a playback capability. Re-read membership under a fresh login, then
        // bind the current catalog's own item (and version), never the feed's cached time or title.
        if (!CanResume(row)) throw new InvalidDataException("此记录不支持测试播放。");
        var account = await CollectionAccountAsync(endpoint, cancel, FixtureLogin.ReturningClient);
        var feed = await ListFixtureResumeAsync(account, Deadline, cancel);
        cancel.ThrowIfCancellationRequested();
        if (feed.Result == Result.Rejected) throw new UnauthorizedAccessException();
        if (feed.Items is null) throw new InvalidDataException($"继续观看读取失败：{feed.Result}。");
        if (!feed.Items.Any(current => current.Id == row.Id && current.Type == row.Type))
            throw new InvalidDataException("此记录已更新，请刷新继续观看。");
        var catalog = await LoadCatalogAsync(account, cancel);
        var item = catalog.SingleOrDefault(current => current.Id == row.Id && current.Type == row.Type && CanPlay(current))
            ?? throw new InvalidDataException("当前片库找不到此影片。");
        var sample = await ReadSampleAsync(item, cancel);
        cancel.ThrowIfCancellationRequested();
        if (sample.ResumeTicks < TimeSpan.TicksPerMillisecond)
            throw new InvalidDataException("无法确认最新进度，请刷新继续观看。");
        return sample;
    }

    // -1 means unavailable; distinguish it from a confirmed start at zero.
    internal readonly record struct Sample(byte[] Bytes, long ResumeTicks, FixturePlayback? Ticket = null);

    internal readonly record struct StopObservation(StopResult Response, bool MatchingReadback, long PositionMs);

    internal static long? StopPosition(long ticks, long durationMs, long lastPositionMs, bool canSeek)
    {
        long observedMs = ticks / TimeSpan.TicksPerMillisecond;
        return !canSeek || ticks < 0 || observedMs >= durationMs || observedMs == 0 && lastPositionMs > 0
            ? null : observedMs;
    }

    internal static async Task<StopObservation> ReportStopAsync(FixturePlayback ticket, long positionMs)
    {
        var account = ticket.Library.Owner;
        // Small timeout for the synthetic loopback; a delayed response never allows a retry POST.
        var response = await ReportFixtureStopAsync(account, ticket, positionMs, TimeSpan.FromMilliseconds(500), default)
            .ConfigureAwait(false);
        if (response != StopResult.Unknown) return new(response, false, positionMs);
        var read = await ObserveFixtureProgressAsync(account, ticket, Deadline, default).ConfigureAwait(false);
        return new(response, read == (Result.Identified, checked(positionMs * TimeSpan.TicksPerMillisecond)), positionMs);
    }

    internal static async Task<Sample> ReadSampleAsync(CatalogItem item, CancellationToken cancel)
    {
        if (!CanPlay(item)) throw new InvalidDataException("此测试影片不可播放，请返回重试。");
        var account = item.Library.Owner;
        var info = await ReadFixturePlaybackInfoAsync(account, item, "second", Deadline, cancel);
        if (info.Playback is not { Version: "second", Session: not null } ticket)
            throw new InvalidDataException($"无法确认指定的测试版本：{info.Result}。");
        var stream = await ReadFixtureClipAsync(account, ticket, null, Deadline, cancel);
        cancel.ThrowIfCancellationRequested();
        if (stream.Bytes is not { } bytes)
            throw new InvalidDataException($"测试样片读取失败：{stream.Result}。");
        if (!CatalogPreview.IsFixtureClip(bytes))
            throw new InvalidDataException("测试样片校验失败，已取消播放。");
        var progress = await ObserveFixtureProgressAsync(account, ticket, Deadline, cancel);
        if (progress.Result == Result.StaleSelection || !CanPlay(item))
            throw new InvalidDataException("测试片库已更新，请重新选择影片。");
        return new Sample(bytes, progress is (Result.Identified, long ticks) ? ticks : -1, ticket);
    }
}
