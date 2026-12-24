using System.Net;
using System.Text.Json;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

static void Check(bool ok, string what)
{
    if (!ok) throw new Exception("FAILED: " + what);
    Console.WriteLine("ok - " + what);
}

var port = Random.Shared.Next(20000, 60000);
var address = $"http://127.0.0.1:{port}";
using var listener = new HttpListener();
listener.Prefixes.Add(address + "/");
listener.Start();
var seen = new List<string>();
_ = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        var ctx = await listener.GetContextAsync();
        var path = ctx.Request.Url!.AbsolutePath;
        var token = ctx.Request.Headers["X-Emby-Token"] ?? ctx.Request.QueryString["api_key"] ?? "";
        lock (seen) seen.Add($"{ctx.Request.HttpMethod} {path}");
        using var reader = new StreamReader(ctx.Request.InputStream);
        var body = await reader.ReadToEndAsync();
        object? reply = null;
        var status = 200;
        if (path == "/emby/Users/AuthenticateByName")
        {
            var pw = JsonDocument.Parse(body).RootElement.GetProperty("Pw").GetString();
            if (pw == "secret-pw") reply = new { AccessToken = "tok-1", User = new { Id = "u1" } };
            else status = 401;
        }
        else if (token != "tok-1") status = 401;
        else if (path == "/emby/Users/u1/Views")
            reply = new { Items = new[] { new { Id = "lib", Name = "电影", CollectionType = "movies" } }, TotalRecordCount = 1 };
        else if (path == "/emby/Users/u1/Items")
            reply = new
            {
                Items = new object[]
                {
                    new { Id = "m1", Name = "Movie", Type = "Movie", ProductionYear = 2020,
                          UserData = new { PlaybackPositionTicks = 600_000_000L, Played = false } },
                },
                TotalRecordCount = 1,
            };
        else if (path == "/emby/Items/m1/PlaybackInfo")
            reply = new { PlaySessionId = "ps", MediaSources = new[] { new { Id = "src", Container = "mp4", Protocol = "File", SupportsDirectPlay = true } } };
        else if (path.StartsWith("/emby/Sessions/Playing")) status = 204;
        else status = 404;
        ctx.Response.StatusCode = status;
        if (reply is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        ctx.Response.Close();
    }
});

var dir = Directory.CreateTempSubdirectory("viora-win-trial");
var db = Path.Combine(dir.FullName, "engine.sqlite");
var vault = new MemoryVault();
try
{
    using (var trial = new EngineTrialSession(db, "0.2.0", "CI", vault))
    {
        try { await trial.SignIn(ServerKind.Emby, address, "alice", "nope"); Check(false, "wrong password"); }
        catch (EngineException.AuthRejected e) { Check(EngineTrialSession.Describe(e) == "用户名或密码不对", "wrong password says so"); }
        Check(trial.ServerId is null, "failed sign-in keeps no account");
        var libs = await trial.SignIn(ServerKind.Emby, address + "/", " alice ", "secret-pw");
        Check(libs.Length == 1 && libs[0].Name == "电影", "sign in lists libraries");
        var items = await trial.Items("lib");
        Check(items.Length == 1 && EngineTrialSession.Caption(items[0]) == "Movie (2020)", "library items");
        var info = await trial.Versions(items[0]);
        var playback = await trial.Open(items[0], info, info.Sources[0]);
        Check(playback.StartMs == 60_000 && playback.Url.Contains("/emby/Videos/m1/stream.mp4?") && playback.Url.Contains("PlaySessionId=ps"),
            "stream opens at the saved position");
        await trial.Report(ReportKind.Start, playback, playback.StartMs, false);
        await trial.Report(ReportKind.Stopped, playback, 75_000, false);
        lock (seen) Check(seen.Contains("POST /emby/Sessions/Playing") && seen.Contains("POST /emby/Sessions/Playing/Stopped"), "start and stop reported");
        Check(vault.Get("pw." + trial.ServerId) == "secret-pw", "password in the vault");
    }
    var stored = File.ReadAllBytes(db);
    Check(!System.Text.Encoding.UTF8.GetString(stored).Contains("secret-pw") && !System.Text.Encoding.UTF8.GetString(stored).Contains("tok-1"),
        "no password or token in the engine store");

    lock (seen) seen.Clear();
    using (var trial = new EngineTrialSession(db, "0.2.0", "CI", vault))
    {
        Check(trial.LastServer() == new SavedServer(ServerKind.Emby, address, "alice"), "form remembers the server");
        var libs = await trial.Resume();
        Check(libs?.Length == 1, "restart resumes");
        lock (seen) Check(!seen.Contains("POST /emby/Users/AuthenticateByName"), "resume sends no password");
        var id = trial.ServerId!;
        vault.Put("session." + id, "{\"userId\":\"u1\",\"token\":\"expired\"}");
    }
    lock (seen) seen.Clear();
    using (var trial = new EngineTrialSession(db, "0.2.0", "CI", vault))
    {
        Check((await trial.Resume())?.Length == 1, "expired session falls back to the password");
        lock (seen) Check(seen.Contains("POST /emby/Users/AuthenticateByName"), "password sign-in after expiry");
        trial.ForgetCurrent();
        Check(await trial.Resume() is null, "forgotten: nothing to resume");
    }
    Console.WriteLine("Windows engine trial test passed");
}
finally
{
    listener.Stop();
    try { dir.Delete(true); } catch (IOException) { }
}
