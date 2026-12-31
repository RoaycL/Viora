// Only complete, per-account replies can replace the previous view. Never
// serialize a ServerAccount, session token, playback URL or XAML object.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed partial class EngineTrialSession
{
    private enum FeedKind { History, Favorites, Resume, Calendar }
    private sealed record Snapshot(string Owner, MediaItem[] Items);
    // Only successful replies advance Accepted. An unsuccessful visit to
    // History must not cancel a successful Home refresh already in flight.
    private sealed class FeedFile(string path)
    {
        public string Path { get; } = path;
        public long Accepted;
        public Task Write = Task.CompletedTask;
    }
    private readonly record struct FeedRead(FeedFile File, long Turn, Task Prior);
    private readonly Dictionary<string, FeedFile> _feedWrites = [];
    private long _feedTurn;
    private volatile object _feedAudience = new();
    private const int MaxFeedBytes = 8 << 20;

    // A user id in a synced profile alone does not authorize offline reading.
    // The active or saved session must agree with the original source.
    private (string Owner, string Scope)? FeedIdentity(ServerRecord? record)
    {
        if (record is null || !VioraEngineMethods.ParentalServerVisible(record)
            || LocalUser(record.Id) is not { Length: > 0 } user) return null;
        var scope = VioraEngineMethods.AccountScope(record.Id, record.Kind, record.Username, user);
        return ($"{scope}-{Settings.ParentalScope}", scope);
    }

    private string? FeedOwner(string id) => FeedIdentity(Record(id))?.Owner;

    private string FeedPath(string server, FeedKind kind)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server)));
        return Path.Combine(_storePath + ".feeds", $"{id}.{kind}.json");
    }

    private FeedRead BeginFeed(string id, FeedKind kind, long turn)
    {
        var path = FeedPath(id, kind);
        lock (_feedWrites)
        {
            if (!_feedWrites.TryGetValue(path, out var file)) _feedWrites.Add(path, file = new(path));
            return new(file, turn, file.Write);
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

    // Played may be confirmed while an add is still in flight and the item
    // isn't in Favorites yet. Keep that confirmation only until the add ends.
    private sealed class FavoriteAdd(ServerAccount account, string id, string parental)
    {
        public bool? Played;
        public bool Matches(ServerAccount other, string item, string scope) =>
            ReferenceEquals(account, other) && id == item && parental == scope;
    }
    private readonly List<FavoriteAdd> _addingFavorites = [];

    private async Task SetItemMark(string server, MediaItem item, bool value, bool isFavorite)
    {
        var account = On(server);
        var parental = Settings.ParentalScope;
        var add = isFavorite && value ? new FavoriteAdd(account, item.Id, parental) : null;
        if (add is not null) lock (_feedWrites) _addingFavorites.Add(add);
        try
        {
            if (isFavorite) await account.SetFavorite(item.Id, value);
            else await account.SetPlayed(item.Id, value);
            try
            {
                if (parental != Settings.ParentalScope || !ReferenceEquals(account, AccountOf(server)) ||
                    FeedOwner(server) is not { } owner) return;
                Task write;
                lock (_feedWrites)
                {
                    if (!isFavorite)
                    {
                        foreach (var pending in _addingFavorites)
                            if (pending.Matches(account, item.Id, parental)) pending.Played = value;
                    }
                    write = AdjustFavorites(server, owner, item, isFavorite ? value : null, isFavorite ? add?.Played : value);
                }
                await write;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The server has already committed. A disk failure must not revert the button.
                AppLog.Write($"operation=feed stage=adjustFavorites outcome=failed errorCode={e.GetType().Name}");
            }
        }
        finally
        {
            if (add is not null) lock (_feedWrites) _addingFavorites.Remove(add);
        }
    }

    // Edit only this server's existing complete snapshot, never seed a partial one.
    private Task AdjustFavorites(string id, string owner, MediaItem item, bool? favorite, bool? played)
    {
        var request = BeginFeed(id, FeedKind.Favorites, Interlocked.Increment(ref _feedTurn));
        return CommitFeed(request, () =>
        {
            if (ReadFeed(request.File.Path, owner) is not { } before) return null;
            var rows = before.Items;
            var i = Array.FindIndex(rows, row => row.Id == item.Id);
            if (favorite == false)
                return i < 0 ? null : new(owner, rows.Where(row => row.Id != item.Id).ToArray());
            if (favorite is null && i < 0) return null;
            var current = i < 0 ? item : rows[i];
            var data = current.UserData ?? new UserData(0, false, true);
            if (played is bool seen) data = data with { Played = seen, PositionMs = 0 };
            if (favorite == true) data = data with { Favorite = true };
            var updated = current with { UserData = data };
            if (i < 0) return new(owner, [updated, .. rows]);
            rows[i] = updated;
            return before;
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
            if (_store.LocalPlay(scope, item.Id, remote) is { } local)
                items[i] = item with { UserData = local };
            else if (remote?.LastPlayedMs is null)
                items[i] = item with { UserData = new UserData(remote?.PositionMs ?? 0, remote?.Played == true, remote?.Favorite == true, at) };
        }
    }

    // Allocate the turn before dispatch: a late worker must never overwrite a
    // newer visit. Only page callbacks run on the caller's synchronization context.
    private Task<(T Items, IReadOnlyList<string> Missed)> Everywhere<T>(FeedKind kind, Func<ServerAccount, Task<MediaItem[]>> read,
        Func<ServerItem[], T> project, Action<T>? partial = null, Task<bool>? homeReady = null, string? only = null,
        bool missedIds = false, IReadOnlySet<string>? retry = null)
    {
        var turn = Interlocked.Increment(ref _feedTurn);
        var login = _loginScope;
        var audience = _feedAudience;
        var parental = Settings.ParentalScope;
        bool Valid() => login == _loginScope && audience == _feedAudience && parental == Settings.ParentalScope;
        var target = partial is null || SynchronizationContext.Current is null ? null : TaskScheduler.FromCurrentSynchronizationContext();
        Task Publish(T items)
        {
            void Deliver() { if (Valid()) partial!(items); }
            if (target is not null)
                return Task.Factory.StartNew(Deliver, CancellationToken.None, TaskCreationOptions.DenyChildAttach, target);
            Deliver();
            return Task.CompletedTask;
        }
        return Task.Run(() => CollectFeed(kind, read, project, partial is null ? null : Publish, homeReady, only, turn, Valid, missedIds, retry));
    }

    private async Task<(T Items, IReadOnlyList<string> Missed)> CollectFeed<T>(FeedKind kind, Func<ServerAccount, Task<MediaItem[]>> read,
        Func<ServerItem[], T> project, Func<T, Task>? publish, Task<bool>? homeReady, string? only, long turn, Func<bool> valid,
        bool missedIds, IReadOnlySet<string>? retry)
    {
        var started = Environment.TickCount64;
        if (!valid()) return (project([]), []);
        var records = VisibleServers().Where(r => only is null || r.Id == only).ToArray();
        var requests = records.ToDictionary(r => r.Id, r => BeginFeed(r.Id, kind, turn));
        var snapshots = records.Select(r => Task.Run(async () =>
        {
            var request = requests[r.Id];
            await request.Prior;
            if (FeedIdentity(r) is not { } identity) return null;
            var snapshot = ReadFeed(request.File.Path, identity.Owner);
            if (snapshot is not null && kind != FeedKind.Favorites) ApplyBookmarks(identity.Scope, snapshot.Items);
            return snapshot;
        })).ToArray();
        if (!valid()) return (project([]), []);
        // A manual retry still merges every account's owned snapshot, but only
        // restores sessions or reads history for the explicitly failed accounts.
        var offline = records.Where(r => retry is null ? Offline(r.Id) : !retry.Contains(r.Id)).Select(r => r.Id).ToHashSet();
        var ready = homeReady ?? Ready(offline);
        var primary = _primaryId;
        async Task<ServerReply> Fetch(ServerRecord r)
        {
            if (offline.Contains(r.Id)) return new(r.Id, null, null);
            var reply = await ReadServer(r, read, SideTimeout * 2, r.Id == primary ? ready : null, manual: retry is not null);
            if (kind != FeedKind.Favorites && Current(reply)) ApplyBookmarks(ScopeOf(r.Id), reply.Items!);
            return reply;
        }
        var pending = records.Select((r, index) => (r, index)).Where(p => retry is null || retry.Contains(p.r.Id))
            .ToDictionary(p => Fetch(p.r), p => p.index);

        var saved = await Task.WhenAll(snapshots);
        var replies = new ServerReply?[records.Length];
        var writes = new List<Task>();
        Exception? failure = null;
        var hadSnapshot = false;
        var batches = 0;
        long firstMs = -1, nextPublish = 0;
        MediaItem[]?[]? shown = null;
        T displayed = default!;

        // Resolve ownership on every publication, including the final result.
        // Reuse the projection only for the exact same set of accepted arrays.
        (T Items, List<string> Missed, bool Changed) Merge()
        {
            var sources = new MediaItem[]?[records.Length];
            var missed = new List<string>();
            for (var i = 0; i < records.Length; i++)
            {
                var record = records[i];
                if (replies[i] is { } reply)
                {
                    if (Current(reply)) sources[i] = reply.Items;
                    else missed.Add(missedIds ? record.Id : NameOf(record));
                }
                if (sources[i] is null && saved[i] is { } old)
                {
                    if (old.Owner == FeedOwner(record.Id))
                    {
                        sources[i] = old.Items;
                        hadSnapshot = true;
                    }
                    else saved[i] = null;
                }
            }
            if (shown is not null && shown.SequenceEqual(sources)) return (displayed, missed, false);
            shown = sources;
            var items = new ServerItem[sources.Sum(s => s?.Length ?? 0)];
            var index = 0;
            for (var i = 0; i < records.Length; i++)
                if (sources[i] is { } rows)
                    foreach (var row in rows) items[index++] = new(records[i].Id, row);
            displayed = project(items);
            return (displayed, missed, items.Length > 0);
        }

        async Task Publish()
        {
            if (publish is null || !valid()) return;
            var batch = Merge();
            if (!batch.Changed) return;
            if (batches++ == 0) firstMs = Environment.TickCount64 - started;
            nextPublish = Environment.TickCount64 + 60;
            await publish(batch.Items);
        }

        if (saved.Any(s => s is not null)) await Publish();
        while (pending.Count > 0)
        {
            await Task.WhenAny(pending.Keys);
            // First usable response is immediate. Coalesce subsequent bursts,
            // without waiting for a slow server to finish.
            var wait = nextPublish - Environment.TickCount64;
            if (wait > 0 && pending.Keys.Any(t => !t.IsCompleted))
                await Task.WhenAny(Task.WhenAll(pending.Keys), Task.Delay((int)wait));
            var changed = false;
            foreach (var (task, i) in pending.Where(p => p.Key.IsCompleted).ToArray())
            {
                pending.Remove(task);
                var reply = await task;
                replies[i] = reply;
                failure ??= reply.Error;
                if (!valid() || !Current(reply)) continue;
                if (FeedOwner(reply.Id) is { } owner)
                {
                    var before = saved[i];
                    var next = reply.Items!;
                    var unchanged = before?.Owner == owner && SameMedia(before.Items, next);
                    writes.Add(CommitFeed(requests[reply.Id], () => new(owner, next), unchanged));
                    if (unchanged)
                    {
                        replies[i] = reply with { Items = before!.Items };
                        continue;
                    }
                    if (before is null && next.Length == 0) continue;
                }
                changed = true;
            }
            if (changed && pending.Count > 0) await Publish();
        }
        await Task.WhenAll(writes);
        if (!valid()) return (project([]), []);
        var result = Merge();
        var elapsed = Environment.TickCount64 - started;
        AppLog.Write($"operation=feed kind={kind} servers={records.Length} missed={result.Missed.Count} batches={batches} firstMs={(firstMs < 0 ? elapsed : firstMs)} elapsedMs={elapsed}");
        // An invalidated account must clear its previously presented cards even
        // when no other server answered. Throwing would leave the old wall up.
        if (!missedIds && !hadSnapshot && failure is not null && !replies.Any(r => r is not null && Current(r))) throw failure;
        return (result.Items, result.Missed);
    }
}
