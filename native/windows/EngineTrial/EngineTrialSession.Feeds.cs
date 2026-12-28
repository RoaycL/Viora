// Only complete, per-account replies can replace the previous view. Never
// serialize a ServerAccount, session token, playback URL or XAML object.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed partial class EngineTrialSession
{
    private enum FeedKind { History, Favorites, Resume }
    private sealed record Snapshot(string Owner, MediaItem[] Items);
    // Only successful replies advance Accepted. An unsuccessful visit to
    // History must not cancel a successful Home refresh already in flight.
    private sealed class FeedFile(string path)
    {
        public string Path { get; } = path;
        public long Requested, Accepted;
        public Task Write = Task.CompletedTask;
    }
    private readonly record struct FeedRead(FeedFile File, long Turn, Task Prior);
    private readonly Dictionary<string, FeedFile> _feedWrites = [];
    private const int MaxFeedBytes = 8 << 20;

    // A user id in a synced profile alone does not authorize offline reading.
    // The active or saved session must agree with the original source.
    private string? FeedOwner(string id)
    {
        if (Record(id) is not { } record || !VioraEngineMethods.ParentalServerVisible(record)
            || LocalUser(id) is not { Length: > 0 } user) return null;
        var kids = Settings.Parental();
        return $"{VioraEngineMethods.AccountScope(id, record.Kind, record.Username, user)}-{kids.Enabled}-{kids.MaxAge}-{kids.BlockUnrated}";
    }

    private string FeedPath(string server, FeedKind kind)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server)));
        return Path.Combine(_storePath + ".feeds", $"{id}.{kind}.json");
    }

    private FeedRead BeginFeed(string id, FeedKind kind)
    {
        var path = FeedPath(id, kind);
        lock (_feedWrites)
        {
            if (!_feedWrites.TryGetValue(path, out var file)) _feedWrites.Add(path, file = new(path));
            return new(file, ++file.Requested, file.Write);
        }
    }

    // Serialize edits to one file, not the network requests or other servers.
    // A comparison with the initial snapshot is valid only if nobody else wrote.
    private Task CommitFeed(FeedRead request, Func<Snapshot?> update, bool unchanged = false)
    {
        var file = request.File;
        lock (_feedWrites)
        {
            if (_feedWrites.GetValueOrDefault(file.Path) != file || request.Turn < file.Accepted) return Task.CompletedTask;
            file.Accepted = request.Turn;
            var pending = file.Write;
            if (unchanged && pending == request.Prior) return pending;
            return file.Write = Task.Run(async () =>
            {
                await pending;
                if (update() is { } data) SaveFeed(file, data);
            });
        }
    }

    private void ForgetFeed(string id, FeedKind kind)
    {
        var path = FeedPath(id, kind);
        lock (_feedWrites)
        {
            _feedWrites.Remove(path);
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"operation=feed stage=remove errorCode={e.GetType().Name}");
            }
        }
    }

    // A confirmed unfavorite must also disappear when a later refresh fails.
    // Edit only this server's existing complete snapshot, never seed a partial one.
    private Task AdjustFavorites(string id, MediaItem item, bool favorite)
    {
        if (FeedOwner(id) is not { } owner) return Task.CompletedTask;
        var request = BeginFeed(id, FeedKind.Favorites);
        return CommitFeed(request, () =>
        {
            if (ReadFeed(request.File.Path, owner) is not { } before) return null;
            var updated = before.Items.Where(i => i.Id != item.Id);
            if (favorite)
                updated = updated.Prepend(item with { UserData = (item.UserData ?? new UserData(0, false, false)) with { Favorite = true } });
            return new(owner, updated.ToArray());
        });
    }

    private static Snapshot? ReadFeed(string path, string? owner)
    {
        if (owner is null || !File.Exists(path)) return null;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxFeedBytes) return null;
            var saved = JsonSerializer.Deserialize<Snapshot>(stream);
            return saved?.Owner == owner && saved.Items is { Length: <= 10000 } &&
                saved.Items.All(i => i is { Id.Length: > 0, Name: not null, Genres: not null } && Enum.IsDefined(i.Kind)) ? saved : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write($"operation=feed stage=read errorCode={e.GetType().Name}");
            return null;
        }
    }

    private void SaveFeed(FeedFile file, Snapshot data)
    {
        // An empty snapshot confirms removal of the last favorite even if the
        // next refresh fails. Never persist a truncated collection as complete.
        var path = file.Path;
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            bool replace = data.Items.Length <= 10000;
            if (replace)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var output = File.Create(tmp);
                JsonSerializer.Serialize(output, data);
                replace = output.Length <= MaxFeedBytes;
            }
            lock (_feedWrites)
            {
                if (_feedWrites.GetValueOrDefault(path) != file) return;
                if (replace) File.Move(tmp, path, overwrite: true);
                else File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write($"operation=feed stage=write errorCode={e.GetType().Name}");
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Resolve each row once, off the UI thread. The server can still show
    // yesterday's position after a crash or an unconfirmed stop.
    private void ApplyBookmarks(string scope, MediaItem[] items)
    {
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var remote = item.UserData;
            if (_store.LastPlayed(scope, item.Id) is not { } at || remote?.LastPlayedMs > at) continue;
            var position = _store.ResumePosition(scope, item.Id, remote);
            if (position == (remote is { Played: false } ? remote.PositionMs : 0) && remote?.LastPlayedMs is not null) continue;
            items[i] = item with { UserData = new UserData(position, position == 0 && remote?.Played == true, remote?.Favorite == true, at) };
        }
    }

    // One file per server and feed. The home row and history use the same
    // unsorted history replies. The single-server page uses its own Resume API.
    private async Task<ServerFeed> Everywhere(FeedKind kind, Func<ServerAccount, Task<MediaItem[]>> read,
        Action<ServerFeed>? partial = null, Task<bool>? homeReady = null, string? only = null)
    {
        var records = VisibleServers().Where(r => only is null ? r.Aggregate : r.Id == only).ToArray();
        var requests = records.ToDictionary(r => r.Id, r => BeginFeed(r.Id, kind));

        var snapshots = records.Select(r =>
        {
            var owner = FeedOwner(r.Id);
            var request = requests[r.Id];
            var scope = owner is null || kind == FeedKind.Favorites ? null : ScopeOf(r.Id);
            return Task.Run(async () =>
            {
                await request.Prior;
                var snapshot = ReadFeed(request.File.Path, owner);
                if (snapshot is not null && scope is not null) ApplyBookmarks(scope, snapshot.Items);
                return snapshot;
            });
        }).ToArray();
        var offline = records.Where(r => Offline(r.Id)).Select(r => r.Id).ToHashSet();
        var ready = homeReady ?? Ready(offline);
        var primary = _primaryId;
        async Task<ServerReply> Fetch(ServerRecord r)
        {
            if (offline.Contains(r.Id)) return new(r.Id, null, null);
            var reply = await ReadServer(r, read, SideTimeout * 2, r.Id == primary ? ready : null);
            if (kind != FeedKind.Favorites && Current(reply))
            {
                var scope = ScopeOf(r.Id);
                await Task.Run(() => ApplyBookmarks(scope, reply.Items!));
            }
            return reply;
        }
        var pending = records.Select(Fetch).ToArray();

        var saved = await Task.WhenAll(snapshots);
        var cached = new Dictionary<string, Snapshot>();
        for (var i = 0; i < saved.Length; i++)
            if (saved[i] is { } snapshot && snapshot.Owner == FeedOwner(records[i].Id))
                cached[records[i].Id] = snapshot;
        var replies = new Dictionary<string, ServerReply>();
        var writes = new List<Task>();
        Exception? failure = null;

        ServerFeed Merge()
        {
            var items = new List<ServerItem>();
            var missed = new List<string>();
            foreach (var record in records)
            {
                MediaItem[]? source = null;
                if (replies.TryGetValue(record.Id, out var reply))
                {
                    if (Current(reply)) source = reply.Items;
                    else missed.Add(NameOf(record));
                }
                if (source is null && cached.TryGetValue(record.Id, out var old))
                {
                    if (old.Owner == FeedOwner(record.Id)) source = old.Items;
                    else cached.Remove(record.Id);
                }
                if (source is not null) items.AddRange(source.Select(item => new ServerItem(record.Id, item)));
            }
            return new(items, missed);
        }

        var hadSnapshot = cached.Count > 0;
        if (partial is not null && hadSnapshot && Merge() is { Items.Count: > 0 } previous)
            partial(previous);
        await foreach (var task in Task.WhenEach(pending))
        {
            var reply = await task;
            replies.Add(reply.Id, reply);
            failure ??= reply.Error;
            if (!Current(reply)) continue;
            if (FeedOwner(reply.Id) is { } owner)
            {
                var before = cached.GetValueOrDefault(reply.Id);
                var next = reply.Items!;
                var unchanged = before?.Owner == owner && SameMedia(before.Items, next);
                writes.Add(CommitFeed(requests[reply.Id], () => new(owner, next), unchanged));
                if (unchanged || before is null && next.Length == 0) continue;
            }
            if (partial is not null && pending.Any(t => !t.IsCompleted) && Merge() is { Items.Count: > 0 } batch)
                partial(batch);
        }
        await Task.WhenAll(writes);
        var result = Merge();
        // An invalidated account must clear its previously presented cards even
        // when no other server answered. Throwing would leave the old wall up.
        if (!hadSnapshot && failure is not null && !replies.Values.Any(Current)) throw failure;
        return result;
    }
}
