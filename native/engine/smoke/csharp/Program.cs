using System.Net;
using System.Text;
using System.Text.Json;
using uniffi.viora_engine;

static void Check(bool ok, string what)
{
    if (!ok) throw new Exception("FAILED: " + what);
    Console.WriteLine("ok - " + what);
}

var port = Random.Shared.Next(20000, 60000);
var prefix = $"http://127.0.0.1:{port}/";
using var listener = new HttpListener();
listener.Prefixes.Add(prefix);
listener.Start();
var starts = new List<string>();
_ = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        var ctx = await listener.GetContextAsync();
        var path = ctx.Request.Url!.AbsolutePath;
        object body;
        var status = 200;
        if (path == "/emby/System/Info/Public")
            body = new { Id = "srv", ServerName = "Home", Version = "4.8", ProductName = "Emby Server" };
        else if (path == "/emby/Users/AuthenticateByName")
        {
            using var r = new StreamReader(ctx.Request.InputStream);
            var pw = JsonDocument.Parse(await r.ReadToEndAsync()).RootElement.GetProperty("Pw").GetString();
            body = pw == "pw" ? new { AccessToken = "tok", User = new { Id = "u1" } } : new { };
            if (pw != "pw") status = 401;
        }
        else if (path == "/emby/Users/u1/Views")
            body = new { Items = new[] { new { Id = "lib", Name = "电影", CollectionType = "movies" } } };
        else if (path == "/emby/Users/u1/Items")
        {
            var start = int.Parse(ctx.Request.QueryString["StartIndex"]!);
            lock (starts) starts.Add(start.ToString());
            var rows = Enumerable.Range(start, Math.Min(100, 150 - start))
                .Select(i => new { Id = $"i{i}", Name = $"T{i}", Type = "Movie" }).ToArray();
            body = new { Items = rows, TotalRecordCount = 150 };
        }
        else if (path == "/emby/Items/i0/PlaybackInfo")
            body = new { PlaySessionId = "ps", MediaSources = new[] { new { Id = "src", Container = "mp4", RunTimeTicks = 600_000_000L } } };
        else if (path == "/emby/Sessions/Playing/Stopped")
        {
            using var r = new StreamReader(ctx.Request.InputStream);
            var ticks = JsonDocument.Parse(await r.ReadToEndAsync()).RootElement.GetProperty("PositionTicks").GetInt64();
            lock (starts) starts.Add("stop@" + ticks);
            status = 204; body = new { };
        }
        else { status = 404; body = new { }; }
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }
});

var identity = new ClientIdentity("Viora", "Smoke PC", "install", "0.18.0", "Viora/0.18.0");
var logLines = new System.Collections.Concurrent.ConcurrentBag<string>();
VioraEngineMethods.SetLogger(new SmokeLogger(logLines));
using var account = new ServerAccount(ServerKind.Emby, prefix, "alice", identity);
var info = await account.PublicInfo();
Check(info.ServerId == "srv" && info.Kind == ServerKind.Emby, "public info");
try { await account.Login("wrong"); Check(false, "wrong password rejected"); }
catch (EngineException.AuthRejected) { Check(true, "wrong password rejected as AuthRejected"); }
var session = await account.Login("pw");
Check(session.UserId == "u1" && session.Token == "tok", "login returns session");
var libs = await account.Libraries();
Check(libs.Length == 1 && libs[0].Name == "电影", "libraries");
var items = await account.LibraryItems("lib");
Check(items.Length == 150 && string.Join(",", starts) == "0,100", "library items over two pages");
var playback = await account.PlaybackInfo("i0", true);
Check(playback.PlaySessionId == "ps" && playback.Sources[0].RuntimeMs == 60_000, "playback info");
var stream = await account.StreamRequest(playback.Sources[0], playback.PlaySessionId);
Check(stream.Url.Contains("/emby/Videos/i0/stream.mp4?") && stream.Url.Contains("api_key=tok")
      && stream.Headers.All(h => !h.Value.Contains("tok")), "stream url carries the token, headers do not");
await account.Report(ReportKind.Stopped, playback.Sources[0], 12_345, playback.PlaySessionId, false);
Check(starts.Contains("stop@123450000"), "stop report in ticks");
try { await account.Item("missing"); Check(false, "missing item"); }
catch (EngineException.ItemUnavailable) { Check(true, "missing item is ItemUnavailable"); }
var store = Store.InMemory();
var prefs = "{\"flutter.viora.config.v1\":\"{\\\"deviceId\\\":\\\"d1\\\",\\\"servers\\\":[{\\\"id\\\":\\\"s\\\",\\\"type\\\":\\\"plex\\\",\\\"name\\\":\\\"家\\\",\\\"lines\\\":[]}]}\"}";
var imported = store.ImportFlutterPrefs(prefs, new Dictionary<string, string> { ["viora.server.s.token"] = "old-tok" });
var servers = store.Servers();
Check(imported.ServersAdded == 1 && servers.Length == 1 && servers[0].Kind == ServerKind.Plex && servers[0].Name == "家"
      && store.DeviceId() == "d1", "store imports old prefs");
Check(imported.Secrets.Any(x => x.VaultKey == "viora.server.s.token" && x.Value == "old-tok"), "import takes the old vault's entries");
try { await account.Item(" "); Check(false, "blank id refused"); }
catch (EngineException.InvalidArgument e) { Check(e.Message.Contains("id is empty"), "blank id refused before any request: " + e.Message); }
try { await account.Item("missing"); }
catch (EngineException.ItemUnavailable e) { Check(e.Message.Contains("emby.item") && !e.Message.Contains("tok"), "error names the call, not the token: " + e.Message); }
var requests = logLines.Select(line => line.Split(' '))
    .Where(fields => fields.Contains("operation=http") && fields.Contains("provider=emby")
        && fields.Contains("method=GET") && fields.Contains("stage=headers")).ToArray();
Check(requests.Any(fields => fields.Contains("status=200")) && requests.Any(fields => fields.Contains("status=404")),
    "logger receives structured success and failure statuses");
Check(logLines.All(line => !line.Contains("/emby/") && !line.Contains('?') && !line.Contains("StartIndex")
    && !line.Contains("api_key") && !line.Contains("tok")), "logs omit request paths, queries and tokens");
Console.WriteLine("C# binding smoke passed");

class SmokeLogger(System.Collections.Concurrent.ConcurrentBag<string> lines) : EngineLogger
{
    public void Log(Level level, string message) => lines.Add($"{level} {message}");
}
