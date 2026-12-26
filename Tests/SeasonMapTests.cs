using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// A season a tracker releases as a title of its own ("S01" in the files, season 2 of the series): the season map of
/// the torrent's manifest entry names its episodes by the series' numbering, on every write, after a restart, in a
/// replacement copy and after a merge. Made-up titles.
/// </summary>
public static class SeasonMapTests
{
    private const string Base = "http://ts.test:8090";
    private static readonly string Scratch = Path.Combine(Path.GetTempPath(), "t2j-seasonmap-" + Guid.NewGuid().ToString("N"));

    private static string H(char c) => new(c, 40);

    private static readonly Dictionary<int, int> OneToTwo = new() { [1] = 2 };

    public static async Task RunAsync(Action<bool, string> check)
    {
        try
        {
            Rules(check);
            await Writing(check);
            await Replacing(check);
            await Merging(check);
            await Refusals(check);
        }
        finally
        {
            try { Directory.Delete(Scratch, true); } catch { }
        }
    }

    private static string Library(IEnumerable<object> layout, IEnumerable<object> torrents)
    {
        Directory.CreateDirectory(Scratch);
        var path = Path.Combine(Scratch, "library-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            categories = new[] { new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout = layout.ToList(),
            alternateStreams = new Dictionary<string, object>(),
            torrents = torrents.ToList()
        }));
        return path;
    }

    private static object T(string hash, string title, params string[] files) => new
    {
        hash, title, category = "Shows", size = 1000L,
        files = files.Select((f, n) => new { id = n + 1, path = f, length = 1000L }).ToArray()
    };

    private static TorrTorrent New(string hash, string title, params string[] files) => new()
    {
        Hash = hash, Title = title, Category = "Shows", TorrentSize = 1000,
        FileStats = files.Select((f, n) => new TorrTorrentFile { Id = n + 1, Path = f, Length = 1000 }).ToList()
    };

    // A series folder with its own season 1 (torrent 'a'), and the ids the merge needs.
    private static GoldenFixture Series(params object[] extraLayout)
    {
        var layout = new List<object>
        {
            new { p = "shows/Synthetic Show (2015)/Season 01/Synthetic Show - S01E01.strm", h = H('a'), i = 1 },
            new { p = "shows/Synthetic Show (2015)/Season 01/Synthetic Show - S01E02.strm", h = H('a'), i = 2 },
            new { p = "shows/Synthetic Show (2015)/Season 01/Synthetic Show - S01E03.strm", h = H('a'), i = 3 },
            new { p = "shows/Synthetic Show (2015)/tvshow.nfo" },
        };
        layout.AddRange(extraLayout);
        var f = new GoldenFixture(Library(layout, new[] { T(H('a'), "Synthetic Show (2015) S01", "Synthetic.Show.S01E01.mkv", "Synthetic.Show.S01E02.mkv", "Synthetic.Show.S01E03.mkv") }));
        File.WriteAllText(Path.Combine(f.Media, "shows", "Synthetic Show (2015)", "tvshow.nfo"), "<tvshow><title>Synthetic Show</title><uniqueid type=\"tmdb\">7373</uniqueid></tvshow>");
        return f;
    }

    private static string Dir(GoldenFixture f, string folder = "Synthetic Show (2015)") => Path.Combine(f.Media, "shows", folder);

    private static List<string> StrmsOf(GoldenFixture f, string hash, string? folder = null) =>
        Directory.GetFiles(folder ?? f.Media, "*.strm", SearchOption.AllDirectories)
            .Where(p => File.ReadAllText(p).Contains("link=" + hash + "&", StringComparison.Ordinal))
            .Select(p => Path.GetRelativePath(f.Media, p)).OrderBy(p => p, StringComparer.Ordinal).ToList();

    private static void Rules(Action<bool, string> check)
    {
        check(LayoutPlanner.NormalizeSeasonMap(new Dictionary<int, int> { [0] = 1, [1] = 0, [2] = 2, [3] = 4 }) is { Count: 1 } m && m[3] == 4 &&
              LayoutPlanner.NormalizeSeasonMap(new Dictionary<int, int>()) == null && LayoutPlanner.NormalizeSeasonMap(null) == null,
            "season map: only seasons above 0 that change are kept; nothing left is no map");
        check(LayoutPlanner.MapSeason(null, 1) == 1 && LayoutPlanner.MapSeason(OneToTwo, 1) == 2 && LayoutPlanner.MapSeason(OneToTwo, 3) == 3 && LayoutPlanner.MapSeason(new Dictionary<int, int> { [0] = 5 }, 0) == 0,
            "season map: a mapped season is renumbered, any other season and specials are not");

        // Refused: two seasons onto one, or onto a season the torrent keeps. A chain is fine; without the file list only
        // the first can be told.
        check(!LayoutPlanner.TryNormalizeSeasonMap(new Dictionary<int, int> { [1] = 3, [2] = 3 }, null, out var none1, out var e1) && none1 == null && e1 != null &&
              !LayoutPlanner.TryNormalizeSeasonMap(OneToTwo, new[] { 1, 2 }, out var none2, out var e2) && none2 == null && e2!.Contains("season 2", StringComparison.Ordinal),
            "season map: two seasons onto one, or a season onto one the torrent keeps, are refused");
        check(LayoutPlanner.TryNormalizeSeasonMap(new Dictionary<int, int> { [1] = 2, [2] = 3 }, new[] { 1, 2 }, out var chain, out _) && chain![1] == 2 && chain[2] == 3 &&
              LayoutPlanner.TryNormalizeSeasonMap(OneToTwo, new[] { 0, 1 }, out var withSpecials, out _) && withSpecials![1] == 2 &&
              LayoutPlanner.TryNormalizeSeasonMap(OneToTwo, null, out var unknown, out _) && unknown![1] == 2 &&
              LayoutPlanner.TryNormalizeSeasonMap(null, new[] { 1 }, out var nothing, out var noError) && nothing == null && noError == null,
            "season map: a chain, specials next to the map, an unknown file list and no map at all are fine");

        // EpisodesOf numbers the files as the planner names them, map included.
        var paths = new[] { "Pack/Show.S01E02-E03.mkv", "Pack/Show.S01E01.mkv", "Pack/Show.S00E01.mkv" };
        var episodes = LayoutPlanner.EpisodesOf(paths, OneToTwo);
        check(episodes.Select(e => (e.Season, e.Episode, e.LastEpisode)).SequenceEqual(new[] { (0, 1, 1), (2, 1, 1), (2, 2, 3) }),
            "season map: EpisodesOf numbers the files in the planner's order, ranges and specials included, with the map " + string.Join("|", episodes));
        var config = new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration();
        var files = new[] { "Pack/Ep 10.mkv", "Pack/Ep 1.mkv", "Pack/Ep 2.mkv", "Pack/Show.S01E04.mkv" }.Select((f, i) => new TorrTorrentFile { Id = i + 1, Path = f, Length = 1 }).ToList();
        var planned = LayoutPlanner.PlanShowEpisodes(config, "/m/shows/X (2020)", new Dictionary<string, string> { ["Title"] = "X" }, files, H('1'), Base, _ => false, null, OneToTwo);
        var counted = LayoutPlanner.EpisodesOf(files.Select(f => f.Path), OneToTwo);
        check(planned.Select(p => (p.Season, p.Episode)).OrderBy(x => x).SequenceEqual(counted.Select(e => (e.Season, e.Episode)).OrderBy(x => x)),
            "season map: EpisodesOf agrees with the names the planner writes, files without numbers included");
    }

    private static async Task Writing(Action<bool, string> check)
    {
        using (var f = Series())
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var own = StrmsOf(f, H('a'));
            var ownBytes = own.ToDictionary(p => p, p => File.ReadAllBytes(Path.Combine(f.Media, p)));
            var season2 = New(H('b'), "Synthetic Show Possible Worlds S01 1080p", "Possible.Worlds.S01E01.mkv", "Possible.Worlds.S01E02.mkv", "Possible.Worlds.S01E03.mkv");
            var r = await f.Engine.AddTorrentToSeriesAsync(Dir(f), season2, seasonMap: OneToTwo);
            var written = StrmsOf(f, H('b'));
            check(r.Success && written.Count == 3 && written.All(p => p.Contains(Path.Combine("Season 02", "Synthetic Show - S02E0"), StringComparison.Ordinal)) &&
                  f.Engine.GetManifestEntry(H('b'))?.SeasonMap is { Count: 1 } map && map[1] == 2,
                "season map: a release numbered S01 with the map 1→2 is written as season 2 of the series, and the map is recorded " + string.Join("|", written));
            check(own.All(p => File.ReadAllBytes(Path.Combine(f.Media, p)).SequenceEqual(ownBytes[p])) && StrmsOf(f, H('a')).SequenceEqual(own),
                "season map: the series' own S01E01–03 stay as they are (no second versions)");

            var before = f.Snapshot();
            f.Torrents.Add(season2);
            await f.Engine.FullSyncAsync(f.Torrents);
            check(f.Diff(before).Count == 0, "season map: the next sync renames nothing back and adds nothing");
            await f.NewEngine().FullSyncAsync(f.Torrents);
            check(f.Diff(before).Count == 0, "season map: ...nor after a restart (the map is read back from the manifest)");
        }

        // Without a map: the files' own numbers, as before (here: second versions of the series' season 1).
        using (var f = Series())
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var plain = New(H('c'), "Synthetic Show S01 720p", "Synthetic.Show.S01E01.720p.mkv");
            var r = await f.Engine.AddTorrentToSeriesAsync(Dir(f), plain);
            check(r.Success && StrmsOf(f, H('c')).Single().Contains(Path.Combine("Season 01", "Synthetic Show - S01E01"), StringComparison.Ordinal) && f.Engine.GetManifestEntry(H('c'))?.SeasonMap == null,
                "season map: a release without a map keeps the numbers of its files");
        }

        // Specials stay specials.
        using (var f = Series())
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var withSpecial = New(H('d'), "Synthetic Show Possible Worlds S01 + special", "Possible.Worlds.S00E01.mkv", "Possible.Worlds.S01E01.mkv");
            var r = await f.Engine.AddTorrentToSeriesAsync(Dir(f), withSpecial, seasonMap: OneToTwo);
            var written = StrmsOf(f, H('d'));
            check(r.Success && written.Count == 2 && written.Any(p => p.Contains("S00E01", StringComparison.Ordinal)) && written.Any(p => p.Contains("S02E01", StringComparison.Ordinal)),
                "season map: specials (season 0) are never renumbered " + string.Join("|", written));
        }

        // A registration whose file list is not loaded yet keeps the map for the sync that writes its episodes.
        using (var f = Series())
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var pending = await f.Engine.AddTorrentToSeriesAsync(Dir(f), new TorrTorrent { Hash = H('e'), Title = "Synthetic Show Possible Worlds S01", Category = "Shows" }, seasonMap: OneToTwo);
            f.Torrents.Add(New(H('e'), "Synthetic Show Possible Worlds S01", "Possible.Worlds.S01E01.mkv", "Possible.Worlds.S01E02.mkv"));
            await f.Engine.FullSyncAsync(f.Torrents);
            var written = StrmsOf(f, H('e'));
            check(pending.Pending && written.Count == 2 && written.All(p => p.Contains("S02E0", StringComparison.Ordinal)),
                "season map: a release recorded before its file list was loaded is written by its map later " + string.Join("|", written));
        }
    }

    private static async Task Replacing(Action<bool, string> check)
    {
        using var f = Series();
        await f.Engine.FullSyncAsync(f.Torrents);
        await f.Engine.AddTorrentToSeriesAsync(Dir(f), New(H('b'), "Synthetic Show Possible Worlds S01", "Possible.Worlds.S01E01.mkv", "Possible.Worlds.S01E02.mkv"), seasonMap: OneToTwo);
        var old = StrmsOf(f, H('b'));
        var newer = New(H('f'), "Synthetic Show Possible Worlds S01 REPACK", "Possible.Worlds.S01E01.mkv", "Possible.Worlds.S01E02.mkv", "Possible.Worlds.S01E03.mkv");
        var r = await f.Engine.ReplaceSeriesTorrentsAsync(Dir(f), newer, new[] { H('b') });
        var written = StrmsOf(f, H('f'));
        check(r.Success && f.Engine.GetManifestEntry(H('f'))?.SeasonMap is { } map && map[1] == 2 && StrmsOf(f, H('b')).Count == 0 &&
              old.All(written.Contains) && written.Count == 3 && written.All(p => p.Contains("S02E0", StringComparison.Ordinal)),
            "season map: a new copy of the release takes the map of the copy it replaces, over the same files " + string.Join("|", written));
    }

    private static async Task Merging(Action<bool, string> check)
    {
        using var f = Series(new { p = "shows/Possible Worlds/tvshow.nfo" });
        File.WriteAllText(Path.Combine(f.Media, "shows", "Possible Worlds", "tvshow.nfo"), "<tvshow><title>Synthetic Show</title><uniqueid type=\"tmdb\">7373</uniqueid></tvshow>");
        await f.Engine.FullSyncAsync(f.Torrents);
        var r = await f.Engine.AddTorrentToSeriesAsync(Dir(f, "Possible Worlds"), New(H('b'), "Synthetic Show Possible Worlds S01", "Possible.Worlds.S01E01.mkv", "Possible.Worlds.S01E02.mkv"), seasonMap: OneToTwo);
        var plan = f.Engine.PlanSeriesMerge(Dir(f), new[] { Dir(f, "Possible Worlds") });
        var merged = await f.Engine.MergeSeriesAsync(Dir(f), plan.Sources, plan.Token);
        var written = StrmsOf(f, H('b'));
        check(r.Success && merged.Refused == null && f.Engine.GetManifestEntry(H('b')) is { SeasonMap: { } map } e && map[1] == 2 && e.Dir == Dir(f) &&
              written.Count == 2 && written.All(p => p.StartsWith(Path.Combine("shows", "Synthetic Show (2015)", "Season 02"), StringComparison.Ordinal) && p.Contains("S02E0", StringComparison.Ordinal)),
            "season map: a merge moves the release as season 2 and its map with it (not applied twice) " + string.Join("|", written) + " " + merged.Refused);
        var before = f.Snapshot();
        f.Torrents.Add(New(H('b'), "Synthetic Show Possible Worlds S01", "Possible.Worlds.S01E01.mkv", "Possible.Worlds.S01E02.mkv"));
        await f.Engine.FullSyncAsync(f.Torrents);
        check(f.Diff(before).Count == 0, "season map: the sync after the merge changes nothing");
    }
    private static async Task Refusals(Action<bool, string> check)
    {
        // A map that would give two episodes the same name is refused at the add: nothing written, nothing recorded.
        using (var f = Series())
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var before = f.Snapshot();
            var both = New(H('7'), "Synthetic Show S01-S02", "Synthetic.Show.S01E01.mkv", "Synthetic.Show.S02E01.mkv");
            var r = await f.Engine.AddTorrentToSeriesAsync(Dir(f), both, seasonMap: OneToTwo);
            check(!r.Success && r.Failure == Jellyfin.Plugin.Torr2Jelly.Api.Dtos.SeriesTorrentFailure.InvalidSeasonMap && r.Message != null && f.Diff(before).Count == 0 && f.Engine.GetManifestEntry(H('7')) == null,
                "season map: a map onto a season the torrent keeps is refused, nothing is written or recorded (" + r.Message + ")");
        }

        // Recorded before the file list was known, and the files turn out not to fit: the sync writes nothing and says why.
        using (var f = Series())
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var pending = await f.Engine.AddTorrentToSeriesAsync(Dir(f), new TorrTorrent { Hash = H('8'), Title = "Synthetic Show S01-S02", Category = "Shows" }, seasonMap: OneToTwo);
            var before = f.Snapshot();
            f.Torrents.Add(New(H('8'), "Synthetic Show S01-S02", "Synthetic.Show.S01E01.mkv", "Synthetic.Show.S02E01.mkv"));
            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(pending.Pending && f.Diff(before).Count == 0 && StrmsOf(f, H('8')).Count == 0 && f.Engine.GetManifestEntry(H('8'))?.SeasonMap != null,
                "season map: a recorded map that does not fit the files known later writes nothing (the map stays for the user to see)");
        }

        // A new copy numbered by the series already (S02, S03) does not take the map of a copy numbered S01, S02 (1→2, 2→3):
        // that would shift its seasons twice.
        using (var f = Series())
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var chain = new Dictionary<int, int> { [1] = 2, [2] = 3 };
            var first = await f.Engine.AddTorrentToSeriesAsync(Dir(f), New(H('9'), "Synthetic Show Worlds S01-S02", "Worlds.S01E01.mkv", "Worlds.S02E01.mkv"), seasonMap: chain);
            var old = StrmsOf(f, H('9'));
            var renumbered = New(H('0'), "Synthetic Show S02-S03 REPACK", "Synthetic.Show.S02E01.mkv", "Synthetic.Show.S03E01.mkv");
            var r = await f.Engine.ReplaceSeriesTorrentsAsync(Dir(f), renumbered, new[] { H('9') });
            var written = StrmsOf(f, H('0'));
            check(first.Success && old.Count == 2 && r.Success && f.Engine.GetManifestEntry(H('0'))?.SeasonMap == null && written.SequenceEqual(old),
                "season map: a new copy already numbered by the series keeps its numbers and takes the old episodes' files " + string.Join("|", written) + " " + r.Message);
        }
    }
}
