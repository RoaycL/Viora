using Viora.WinUI.EngineTrial;
using uniffi.viora_engine;

internal static class SeasonDownloadTest
{
    public static async Task Queue(EngineTrialSession trial, PlayerSource copy, DownloadEntry existing,
        string dir, Action<bool, string> check)
    {
        EpisodeDownload Row(string id, long? size)
        {
            var item = copy.Item with { Id = "batch-" + id, Kind = ItemKind.Episode, SeriesId = "show", SeasonNumber = 1, EpisodeNumber = 1 };
            var source = copy.Source with { Id = "batch-source", ItemId = item.Id, Size = size };
            return new(item, copy with { Owner = existing.Account, Source = source, Item = item }, null);
        }
        var preview = new SeasonDownload([Row("huge", null), Row("ok", 1), Row("unchecked", 1), Row("offline", null)], null);
        var queue = trial.Downloads(dir);
        await queue.SetPlaying(true);
        try
        {
            var ids = new[] { "batch-huge", "batch-ok", "batch-ok", "batch-offline" };
            var closed = await trial.EnqueueSeason(preview, ids, dir, () => false);
            check(closed is { Added: 0, Skipped: 3 } && queue.Entries().Length == 1, "closing a preview starts no batch downloads");
            var result = await trial.EnqueueSeason(preview, ids, dir, () => true);
            var added = queue.Entries().Where(e => e.Id != existing.Id).ToArray();
            check(result is { Added: 1, Failed: 2, TooLarge: 1 } &&
                added is [{ Item.Id: "batch-ok", State: DownloadState.Queued }],
                "fresh file size, duplicate checks, unchecked rows and a 503 only admit the one selected valid job");
            queue.Remove(added.Single().Id);
        }
        finally { await queue.SetPlaying(false); }
    }

    public static void Run(PlayerSource copy, DownloadEntry existing, Action<bool, string> check)
    {
        MediaItem Episode(int n) => copy.Item with
        {
            Id = $"episode-{n}", Name = $"Episode {n}", SeriesId = "season-test", Kind = ItemKind.Episode,
            SeasonNumber = 2, EpisodeNumber = n, UserData = new UserData(0, n == 1, false),
        };
        MediaSource FileOf(int n) => copy.Source with { Id = $"version-{n}", ItemId = Episode(n).Id, Size = 100 };
        var current = copy with { Item = Episode(3), Source = FileOf(3), Owner = existing.Account };
        var preview = SeasonDownload.Preview(current,
            [Episode(2), Episode(1), Episode(2), Episode(2) with { EpisodeNumber = 99 }, Episode(4), Episode(3), Episode(5), Episode(6),
                Episode(6) with { Id = "ambiguous" }, Episode(7) with { SeasonNumber = 3 }, Episode(8)],
            [FileOf(1), FileOf(2), FileOf(4), FileOf(6), FileOf(7), FileOf(8)],
            [existing with { Item = Episode(2) }, existing with { Item = Episode(4), State = DownloadState.Queued },
                existing with { Item = Episode(8), Account = "another" }], null, SourceOrder.Quality);
        check(preview.Rows.Length == 7 && preview.Rows[1].Existing == DownloadState.Done &&
            preview.Rows[3].Existing == DownloadState.Queued && !preview.Rows[4].Available && !preview.Rows[5].Available,
            "season preview folds duplicates, excludes other seasons and disables known, missing or ambiguous files");
        check(preview.Rows.Where(r => r.Preselected(null)).Select(r => r.Item.EpisodeNumber).SequenceEqual([3, 8]) &&
            preview.Rows.Where(r => r.Preselected(1)).Select(r => r.Item.EpisodeNumber).SequenceEqual([1, 3, 8]),
            "unwatched and from-here presets never resume or replace existing jobs");
        var selected = preview.Selected(["episode-2", "episode-3", "episode-3", "episode-4", "episode-5", "episode-7"]);
        check(selected.Length == 1 && selected[0].Source.Id == current.Source.Id, "only checked, eligible versions enter the batch once");
        check(!SeasonDownload.Budget([], 100).Allowed && !SeasonDownload.Budget(selected, 99).Allowed &&
            SeasonDownload.Budget(selected, 100).Allowed && SeasonDownload.Budget(selected, null).Message.Contains("无法读取"),
            "batch rejects empty or oversized selections and warns on unknown free space");
        var unknown = current with { Source = current.Source with { Size = null } };
        var huge = current with { Source = current.Source with { Size = long.MaxValue } };
        check(SeasonDownload.Budget([unknown], 100).Message.Contains("未知") &&
            !SeasonDownload.Budget([unknown, current], 99).Allowed && !SeasonDownload.Budget([current, huge], null).Allowed,
            "unknown sizes cannot mask insufficient space or wrap an overflowing sum");
    }
}
