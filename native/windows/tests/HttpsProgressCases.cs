using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Viora.WinUI;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;
using Reason = Viora.WinUI.ProviderDiscovery.HttpsProvider.Reason;
using State = Viora.WinUI.ProviderDiscovery.HttpsProvider.ProgressState;

internal static class HttpsProgressCases
{
    private const string User = "fixture-user-tv";
    private const string Server = "fixture-server-tv";
    private const string A = "film-tv";
    private const string B = "film-decoy-a"; // Same title, distinct item ID.
    private const string Source = "clip-tv";
    private const string TestPath = "/fixture";
    private const string Positive = """{"Id":"film-tv","UserData":{"PlaybackPositionTicks":2500999,"Played":false}}""";
    private const string Zero = """{"Id":"film-tv","UserData":{"PlaybackPositionTicks":0,"Played":true}}""";

    private static string Target(string prefix, int provider, string item = A, string user = User) =>
        prefix + $"/Users/{user}/Items/{item}?Fields=UserData" +
        (provider == 1 ? ",UserDataPlayCount,UserDataLastPlayedDate" : "");

    internal static async Task Run(Fixture server, Fixture alternate, X509Certificate2 root, X509Certificate2 leaf,
        X509Certificate2 wrongName)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string tokenB = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string redirect = alternate.Origin + "/no-progress-redirect";
        const string userB = "other-fixture-user";
        void ExpectDiscovery(int provider, string prefix)
        {
            string product = provider == 1 ? "Emby Server" : "Jellyfin Server";
            server.Expect(provider, prefix + "/System/Info/Public", JsonSerializer.Serialize(new { Id = Server, ProductName = product }));
        }

        async Task<Client.Account> SignIn(Client client, int provider, string prefix, string user = User, string? credential = null)
        {
            ExpectDiscovery(provider, prefix);
            var probe = await client.DiscoverAsync();
            server.Expect(provider, prefix + "/Users/AuthenticateByName",
                JsonSerializer.Serialize(new { ServerId = Server, User = new { Id = user }, AccessToken = credential ?? token }));
            return await client.LoginAsync(probe);
        }

        async Task<Client.PlaybackReceipt> Select(Client client, Client.Account account, int provider, string prefix,
            string item = A, string? credential = null)
        {
            string metadata = """
                {"PlaySessionId":"progress-fixture","MediaSources":[
                    {"Id":"clip-tv","Container":"mp4","Protocol":"File","SupportsDirectPlay":true,
                     "MediaStreams":[{"Type":"Video","Codec":"h264"},{"Type":"Audio","Codec":"aac"}]}]}
                """;
            server.Expect(provider, prefix + $"/Items/{item}/PlaybackInfo?UserId={account.UserId}&IsPlayback=false&AutoOpenLiveStream=false",
                metadata, credential ?? token, postBody: JsonSerializer.Serialize(new { account.UserId }));
            return await client.InspectPlaybackAsync(account, item, Source);
        }

        async Task Reject(Func<Task> call, Reason reason)
        {
            try { await call(); }
            catch (Client.Failure ex) when (ex.Code == reason)
            {
                Check(ex.InnerException is null && !ex.ToString().Contains(token) &&
                    !ex.ToString().Contains(tokenB) && !ex.ToString().Contains("fixture-password"));
                return;
            }
            throw new InvalidOperationException($"Expected scoped progress rejection: {reason}");
        }

        foreach (int provider in new[] { 1, 2 })
        {
            // Start after the actual typed catalog selection; there are two
            // identically titled movies but only the exact receipt may be read.
            string prefix = provider == 1 ? TestPath + "/emby" : TestPath;
            using var client = new Client(server.Origin + TestPath, provider, server.Port, root);
            using var foreign = new Client(alternate.Origin + TestPath, provider, alternate.Port, root);
            HttpsCatalogCases.ExpectWindow(server, provider, prefix, token);
            var account = await client.LoginAsync(await client.DiscoverAsync());
            var view = (await client.ListCatalogViewsAsync(account)).Single();
            var rows = await client.ListCatalogItemsAsync(account, view);
            Check(rows.Count == 3 && rows[0].Label == rows[2].Label && rows[0].Id == B && rows[2].Id == A);
            var version = client.OfferCatalogVersion(account, rows[2]);
            var receipt = await client.OpenCatalogPlaybackAsync(account, version);
            await Reject(() => foreign.ObserveProgressAsync(account, receipt), Reason.Stale);
            await Reject(() => client.ObserveProgressAsync(account, new Client.PlaybackReceipt(A, Source, "same")), Reason.Stale);
            server.Expect(provider, Target(prefix, provider), Positive, token, chunked: true);
            var observed = await client.ObserveProgressAsync(account, receipt);
            Check(observed.State == State.Positive && observed.Ticks == 2_500_999 &&
                client.OwnsProgress(account, receipt, observed) &&
                !client.OwnsProgress(account, receipt, new Client.ProgressObservation(observed.Ticks)));
            await Reject(() => client.ObserveProgressAsync(account, receipt), Reason.Stale);
            client.DismissCatalogVersion(account, version);
            Check(!client.OwnsProgress(account, receipt, observed));
            server.Verify();
            alternate.Verify();
        }

        using var api = new Client(server.Origin, 2, server.Port, root);
        var current = await SignIn(api, 2, "");
        foreach (var (body, state, ticks, duration, seekable, result) in new (string, State, long?, long, bool, long)[]
        {
            (Zero, State.ExplicitZero, 0, -1, false, 0),
            (Positive, State.Positive, 2_500_999, 500, true, 250),
            ("""{"UserData":{"PlaybackPositionTicks":9999}}""", State.Positive, 9999, 500, true, -1),
            ("""{"UserData":{"PlaybackPositionTicks":5000000}}""", State.Positive, 5_000_000, 500, true, -1),
            ("""{"UserData":{"PlaybackPositionTicks":9223372036854775807}}""", State.Positive, long.MaxValue, 922337203685478, true, 922337203685477),
            ("""{"UserData":{"Id":"provider-userdata-id","PlaybackPositionTicks":2500000}}""", State.Positive, 2_500_000, -1, false, -1),
            ("{}", State.Unavailable, null, 500, true, -1),
            ("""{"PlaybackPositionTicks":0}""", State.Unavailable, null, 500, true, -1),
            ("""{"UserData":null}""", State.Unavailable, null, 500, true, -1),
            ("""{"UserData":{}}""", State.Unavailable, null, 500, true, -1),
            ("""{"UserData":{"PlaybackPositionTicks":null}}""", State.Unavailable, null, 500, true, -1),
            ("""
                {"Id":"film-tv","ItemId":"film-tv","ServerId":"fixture-server-tv","UserId":"fixture-user-tv","MediaSourceId":"clip-tv",
                 "UserData":{"ItemId":"film-tv","ServerId":"fixture-server-tv","UserId":"fixture-user-tv","MediaSourceId":"clip-tv",
                 "PlaybackPositionTicks":1250000,"Played":false}}
                """, State.Positive, 1_250_000, 500, true, 125),
        })
        {
            var pick = await Select(api, current, 2, "");
            server.Expect(2, Target("", 2), body, token);
            var observed = await api.ObserveProgressAsync(current, pick);
            Check(observed.State == state && observed.Ticks == ticks && api.OwnsProgress(current, pick, observed));
            // Only this independent test supplies a known synthetic timeline;
            // the observation code never fabricates one or seeks a player.
            Check(SeekPosition.ProviderResumeMs(observed.Ticks ?? -1L, duration, seekable) == result);
        }

        foreach (string body in new[]
        {
            "[]", """{"UserData":false}""", """{"UserData":"0"}""", """{"UserData":[]}""",
            """{"Id":"film-decoy-a","UserData":{"PlaybackPositionTicks":0}}""",
            """{"Id":"film-tv","ItemId":"film-decoy-a","UserData":{"PlaybackPositionTicks":0}}""",
            """{"ServerId":"wrong","UserData":{"PlaybackPositionTicks":0}}""",
            """{"ServerId":null,"UserData":{"PlaybackPositionTicks":0}}""",
            """{"userid":"other-account","UserData":{"PlaybackPositionTicks":0}}""",
            """{"UserId":"fixture-user-tv","userid":"fixture-user-tv","UserData":{"PlaybackPositionTicks":0}}""",
            """{"UserData":{"Userid":"other-account","PlaybackPositionTicks":0}}""",
            """{"UserData":{"ServerId":"wrong","PlaybackPositionTicks":0}}""",
            """{"UserData":{"ItemId":"film-decoy-a","PlaybackPositionTicks":0}}""",
            """{"UserData":{"MediaSourceId":"wrong-video","PlaybackPositionTicks":0}}""",
            """{"MediaSourceId":"wrong-video","UserData":{"PlaybackPositionTicks":0}}""",
            """{"Id":"film-tv","Id":"film-tv","UserData":{"PlaybackPositionTicks":0}}""",
            """{"UserData":{"PlaybackPositionTicks":0},"userdata":{"PlaybackPositionTicks":20}}""",
            """{"UserData":{"PlaybackPositionTicks":0,"PlaybackPositionTicks":2000000}}""",
            """{"UserData":{"PlaybackPositionTicks":0,"PlaybackPosition\u0054icks":2000000}}""",
            """{"UserData":{"PlaybackPositionTicks":0,"Played":false,"played":false}}""",
            """{"UserData":{"PlaybackPositionTicks":-0}}""", """{"UserData":{"PlaybackPositionTicks":-1}}""",
            """{"UserData":{"PlaybackPositionTicks":0.0}}""", """{"UserData":{"PlaybackPositionTicks":25e5}}""",
            """{"UserData":{"PlaybackPositionTicks":"0"}}""", """{"UserData":{"PlaybackPositionTicks":false}}""",
            """{"UserData":{"PlaybackPositionTicks":9223372036854775808}}""",
            """{"UserData":{"PlaybackPositionTicks":0,"Played":"false"}}""",
            """{"UserData":{"PlaybackPositionTicks":0,"Played":null}}""",
            """{"UserData":{"PlaybackPositionTicks":4,"Played":true}}""",
            """{"UserData":{"UserId":"\ud800","PlaybackPositionTicks":0}}""",
            """{"errorCODE":"failed","UserData":{"PlaybackPositionTicks":0}}""",
            """{"UserData":{"Error":"failed","PlaybackPositionTicks":0}}""",
            Zero + " {}",
            Zero.PadRight(32 * 1024 + 1),
        })
        {
            var pick = await Select(api, current, 2, "");
            server.Expect(2, Target("", 2), body, token, chunked: true);
            await Reject(() => api.ObserveProgressAsync(current, pick), Reason.InvalidResponse);
            await Reject(() => api.ObserveProgressAsync(current, pick), Reason.Stale);
        }
        var malformed = await Select(api, current, 2, "");
        server.Expect(2, Target("", 2), "", token,
            raw: [.. Encoding.UTF8.GetBytes(Zero[..^1] + ",\"unused\":\""), 0xff, 34, 125]);
        await Reject(() => api.ObserveProgressAsync(current, malformed), Reason.InvalidResponse);
        foreach (int status in new[] { 200, 204, 307, 404, 503 })
        {
            // 200/empty and 204 both lack a validated DTO; 404 is not explicit zero.
            var pick = await Select(api, current, 2, "");
            server.Expect(2, Target("", 2), "", token, status: status, location: status == 307 ? redirect : null);
            await Reject(() => api.ObserveProgressAsync(current, pick), status switch
            {
                307 => Reason.Redirect, 503 => Reason.Unavailable, _ => Reason.InvalidResponse,
            });
        }

        var tlsPick = await Select(api, current, 2, "");
        server.SetCertificate(wrongName);
        try { await Reject(() => api.ObserveProgressAsync(current, tlsPick), Reason.Untrusted); }
        finally { server.SetCertificate(leaf); }
        await Reject(() => api.ObserveProgressAsync(current, tlsPick), Reason.Stale);

        var stalled = await Select(api, current, 2, "");
        server.Expect(2, Target("", 2), Positive, token,
            hold: ctx => Task.Delay(Timeout.Infinite, ctx.RequestAborted));
        await Reject(() => api.ObserveProgressAsync(current, stalled), Reason.TimedOut);
        await Reject(() => api.ObserveProgressAsync(current, stalled), Reason.Stale);

        async Task<(Task<Client.ProgressObservation> Pending, TaskCompletionSource Release)> Hold(
            Client.Account account, Client.PlaybackReceipt receipt, int status, CancellationToken cancel = default)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Expect(2, Target("", 2), Positive, token, status: status, beforeReply: ctx =>
            {
                started.SetResult();
                return release.Task.WaitAsync(ctx.RequestAborted);
            });
            var work = api.ObserveProgressAsync(account, receipt, cancel);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (work, release);
        }

        using (var cancel = new CancellationTokenSource())
        {
            var pick = await Select(api, current, 2, "");
            var pending = await Hold(current, pick, 200, cancel.Token);
            cancel.Cancel();
            try { await pending.Pending; Check(false); }
            catch (OperationCanceledException error) when (error.CancellationToken == cancel.Token) { }
            pending.Release.TrySetResult();
            await Reject(() => api.ObserveProgressAsync(current, pick), Reason.Stale);
        }

        foreach (bool reauthenticate in new[] { false, true })
        foreach (int oldStatus in new[] { 200, 401 })
        {
            var oldAccount = current;
            var old = await Select(api, oldAccount, 2, "");
            var delayed = await Hold(oldAccount, old, oldStatus);

            // Re-examine B, then return to exactly the same textual IDs for A.
            // In the same-account case the 401 from the old A must still be denied.
            var accountB = reauthenticate ? await SignIn(api, 2, "", userB, tokenB) : oldAccount;
            await Select(api, accountB, 2, "", B, reauthenticate ? tokenB : token);
            current = reauthenticate ? await SignIn(api, 2, "") : oldAccount;
            var newer = await Select(api, current, 2, "");
            server.Expect(2, Target("", 2), Zero, token);
            var fresh = await api.ObserveProgressAsync(current, newer);
            delayed.Release.SetResult();
            await Reject(() => delayed.Pending, Reason.Stale);
            Check(fresh.State == State.ExplicitZero && api.OwnsProgress(current, newer, fresh) &&
                !api.OwnsProgress(oldAccount, old, fresh));
            server.Verify();
        }

        var unauthorized = await Select(api, current, 2, "");
        server.Expect(2, Target("", 2), "", token, status: 401);
        await Reject(() => api.ObserveProgressAsync(current, unauthorized), Reason.Unauthorized);
        await Reject(() => api.ObserveProgressAsync(current, unauthorized), Reason.Stale);
        server.Verify();
        alternate.Verify();
        Console.WriteLine("viora_https_progress=passed");
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Synthetic HTTPS progress verification failed.");
    }
}
