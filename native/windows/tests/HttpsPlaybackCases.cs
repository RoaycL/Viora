using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;
using Reason = Viora.WinUI.ProviderDiscovery.HttpsProvider.Reason;

internal static class HttpsPlaybackCases
{
    internal static async Task Run(Fixture server, Fixture alternate, System.Security.Cryptography.X509Certificates.X509Certificate2 root,
        string login, string token)
    {
        const string item = "film 1";
        const string source = "preferred";
        const string session = "session-1";
        const string expectedBody = """{"UserId":"a b"}""";
        const string requestPath = "/Items/film%201/PlaybackInfo?UserId=a%20b&IsPlayback=false&AutoOpenLiveStream=false";
        string redirect = alternate.Origin + "/not-a-media-client";
        const string row = """
            {"Id":"preferred","UserId":"a b","ItemId":"film 1","ServerId":"synthetic-server",
             "Container":"MP4","Protocol":"file","SupportsDirectPlay":true,
             "MediaStreams":[{"Type":"Video","Codec":"H264","Index":0,"IsExternal":false},{"Type":"Audio","Codec":"AaC","Index":1}]}
            """;
        string handles = "," + string.Join(',', new[] { "Path", "DirectStreamUrl", "TranscodingUrl", "EncoderPath" }
            .Select(k => JsonSerializer.Serialize(k) + ":" + JsonSerializer.Serialize(redirect + "?api_key=" + token)));
        string valid = row[..^1] + handles + """ ,"RequiredHttpHeaders":{},"OpenToken":"","LiveStreamId":null}""";
        static string Reply(string rows) =>
            """{"PlaySessionId":"session-1","ItemId":"film 1","UserId":"a b","ServerId":"synthetic-server","MediaSources":[""" + rows + "]}";

        static void Check(bool ok)
        {
            if (!ok) throw new InvalidOperationException("Synthetic PlaybackInfo receipt test failed.");
        }

        async Task Reject(Func<Task> call, Reason reason)
        {
            try { await call(); }
            catch (Client.Failure ex) when (ex.Code == reason)
            {
                string output = ex.ToString();
                Check(ex.InnerException is null && !output.Contains(token) && !output.Contains(redirect) &&
                    !output.Contains("fixture-password"));
                return;
            }
            throw new InvalidOperationException($"Expected PlaybackInfo rejection: {reason}");
        }

        async Task<(Client.Probe Probe, Client.Account Account)> SignIn(Client client, int provider, string prefix = "")
        {
            string product = provider == 1 ? "Emby Server" : "Jellyfin Server";
            server.Expect(provider, prefix + "/System/Info/Public", JsonSerializer.Serialize(new { Id = "synthetic-server", ProductName = product }));
            var probe = await client.DiscoverAsync();
            server.Expect(provider, prefix + "/Users/AuthenticateByName", login);
            return (probe, await client.LoginAsync(probe));
        }

        foreach (int provider in new[] { 1, 2 })
        {
            const string path = "/reverse/%E8%A7%86%E9%A2%91";
            string prefix = provider == 1 ? path + "/emby" : path;
            using var client = new Client(server.Origin + path, provider, server.Port, root);
            using var foreign = new Client(alternate.Origin + path, provider, alternate.Port, root);
            var (_, account) = await SignIn(client, provider, prefix);
            await Reject(() => foreign.InspectPlaybackAsync(account, item, source), Reason.Stale);
            await Reject(() => client.InspectPlaybackAsync(account, token, source), Reason.InvalidEndpoint);
            await Reject(() => client.InspectPlaybackAsync(account, "../movie", source), Reason.InvalidEndpoint);
            await Reject(() => client.InspectPlaybackAsync(account, item, " "), Reason.InvalidEndpoint);
            await Reject(() => client.InspectPlaybackAsync(account, item, new string('媒', 86)), Reason.InvalidEndpoint);
            // The unsupported unselected row remains inert. The requested second row is the receipt.
            server.Expect(provider, prefix + requestPath, Reply("""{"Id":"other","Protocol":"Http"},""" + valid),
                token, chunked: true, postBody: expectedBody);
            var receipt = await client.InspectPlaybackAsync(account, item, source);
            Check(client.OwnsPlayback(account, receipt) && !foreign.OwnsPlayback(account, receipt) &&
                !client.OwnsPlayback(account, new Client.PlaybackReceipt(item, source, session)) &&
                receipt.Matches(item, source, session) && !receipt.Matches(item, "other", session) &&
                !receipt.ToString()!.Contains(token) && !receipt.ToString()!.Contains(redirect));
            client.Dispose();
            Check(!client.OwnsPlayback(account, receipt));
            server.Verify();
            alternate.Verify(); // URL fields and secondary origin were never sent a request.
        }

        using var api = new Client(server.Origin, 2, server.Port, root);
        var (_, active) = await SignIn(api, 2);
        async Task Invalid(string response, Reason reason = Reason.InvalidResponse, int status = 200,
            bool chunked = false, byte[]? raw = null)
        {
            server.Expect(2, requestPath, response, token, status, status == 307 ? redirect : null,
                chunked, raw, postBody: expectedBody);
            await Reject(() => api.InspectPlaybackAsync(active, item, source), reason);
            server.Verify();
            alternate.Verify();
        }
        await Invalid(Reply(valid), Reason.Redirect, 307);
        await Invalid(Reply(valid), Reason.Unavailable, 503);
        await Invalid(Reply(valid), raw: [.. Encoding.UTF8.GetBytes(Reply(valid)[..^1] + ",\"unused\":\""), 0xff, 34, 125]);
        await Invalid(Reply(valid).PadRight(256 * 1024 + 1));
        await Invalid(Reply(valid).PadRight(256 * 1024 + 1), chunked: true);
        await Invalid(Reply(valid)[..^1] + ",\"deep\":" + new string('[', 32) + "0" + new string(']', 32) + "}");
        await Invalid(Reply(valid)[..^1] + ""","ErrorCode":"failure"}""");
        await Invalid(Reply(valid)[..^1] + ""","PlaySessionId":"other"}""");
        await Invalid(Reply(valid).Replace("\"PlaySessionId\":\"session-1\",", ""));
        await Invalid(Reply(valid).Replace("session-1", ""));
        await Invalid(Reply(valid).Replace("session-1", new string('媒', 86)));
        await Invalid(Reply(valid).Replace("session-1", token));
        await Invalid(Reply(valid).Replace("session-1", "\\ud800"));
        await Invalid(Reply(valid + "," + row));
        await Invalid(Reply(string.Join(',', Enumerable.Range(0, 33).Select(i => "{\"Id\":\"s" + i + "\"}"))));
        await Invalid(Reply(row.Replace("\"Index\":1", "\"Index\":0")));
        await Invalid(Reply(row.Replace("}]", "}," + string.Join(',', Enumerable.Repeat("""{"Type":"Subtitle"}""", 63)) + "]")));
        await Invalid(Reply(valid).Replace("\"ItemId\":\"film 1\"", "\"ItemId\":\"other\""));
        await Invalid(Reply(valid.Replace("\"UserId\":\"a b\"", "\"UserId\":\"other\"")));
        await Invalid(Reply(valid.Replace("\"ServerId\":\"synthetic-server\"", "\"ServerId\":\"other\"")));
        await Invalid(Reply(row.Replace("\"Index\":1", "\"Index\":1,\"ItemId\":\"other\"")));
        await Invalid(Reply(row.Replace("preferred", "other")), Reason.SourceUnavailable);
        await Invalid(Reply(row.Replace("preferred", "other") + "," + row.Replace("\"file\"", "\"Http\"")),
            Reason.UnsupportedSource);
        await Invalid(Reply(""), Reason.SourceUnavailable);
        foreach (string field in new[] { "IsRemote", "IsInfiniteStream", "RequiresOpening", "RequiresClosing", "RequiresLooping",
            "RequiresProbing", "IsLiveStream", "RequiresAuthentication" })
        {
            await Invalid(Reply(row[..^1] + ",\"" + field + "\":true}"), Reason.UnsupportedSource);
            await Invalid(Reply(row[..^1] + ",\"" + field + "\":\"false\"}"), Reason.UnsupportedSource);
        }
        foreach (string changed in new[]
        {
            row.Replace("\"file\"", "\"Http\""), row.Replace("\"MP4\"", "\"mkv\""),
            row.Replace("\"SupportsDirectPlay\":true", "\"SupportsDirectPlay\":false"),
            row.Replace("\"IsExternal\":false", "\"IsExternal\":true"),
            row.Replace("\"H264\"", "\"vp9\""), row.Replace("\"AaC\"", "\"flac\""),
            row.Replace("\"Type\":\"Audio\"", "\"Type\":\"Subtitle\""),
            row[..^1] + ""","RequiredHttpHeaders":{"Authorization":"inert"}}""",
            row[..^1] + ""","OpenToken":"not-allowed"}""",
            row[..^1] + ""","LiveStreamId":"not-allowed"}""",
        })
            await Invalid(Reply(changed), Reason.UnsupportedSource);

        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try { await api.InspectPlaybackAsync(active, item, source, cancel.Token); Check(false); }
            catch (OperationCanceledException e) when (e.CancellationToken == cancel.Token) { }
            server.Verify();
        }

        async Task<(Task<Client.PlaybackReceipt> Task, TaskCompletionSource Unblock)> Hold(CancellationToken cancel = default)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Expect(2, requestPath, Reply(valid), token, hold: ctx =>
            {
                started.SetResult();
                return release.Task.WaitAsync(ctx.RequestAborted);
            }, postBody: expectedBody);
            var result = api.InspectPlaybackAsync(active, item, source, cancel);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (result, release);
        }

        // Exact size accepted, one selection supersedes an earlier in-flight selection.
        var earlier = await Hold();
        server.Expect(2, requestPath, Reply(valid).PadRight(256 * 1024), token, chunked: true, postBody: expectedBody);
        var winner = await api.InspectPlaybackAsync(active, item, source);
        earlier.Unblock.SetResult();
        await Reject(() => earlier.Task, Reason.Stale);
        Check(api.OwnsPlayback(active, winner));
        using (var cancel = new CancellationTokenSource())
        {
            var pending = await Hold(cancel.Token);
            Check(!api.OwnsPlayback(active, winner));
            cancel.Cancel();
            try { await pending.Task; Check(false); }
            catch (OperationCanceledException e) when (e.CancellationToken == cancel.Token) { }
            pending.Unblock.TrySetResult();
        }

        var stale = await Hold();
        var (_, newer) = await SignIn(api, 2); // same origin/account ID, different opaque generation
        stale.Unblock.SetResult();
        await Reject(() => stale.Task, Reason.Stale);
        await Reject(() => api.InspectPlaybackAsync(active, item, source), Reason.Stale);
        active = newer;
        await Invalid(Reply(valid), Reason.Unauthorized, 401);
        await Reject(() => api.InspectPlaybackAsync(active, item, source), Reason.Stale);
        server.Verify();
        alternate.Verify();
        Console.WriteLine("viora_https_playback_info=passed");
    }
}
