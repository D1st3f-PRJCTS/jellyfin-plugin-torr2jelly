using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// One series, one folder (stage 3): a new release of a series that is in the library goes into its folder (by id, or
/// by its exact title without ids), and folders that already hold the same series are merged only on request, after a
/// dry run, with the plan's token. Made-up titles.
/// </summary>
public static class SeriesMergeTests
{
    private const string Base = "http://ts.test:8090";
    private static readonly string Scratch = Path.Combine(Path.GetTempPath(), "t2j-merge-" + Guid.NewGuid().ToString("N"));

    private static string H(char c) => new(c, 40);

    private static string Library(IEnumerable<object> layout, IEnumerable<object> torrents)
    {
        Directory.CreateDirectory(Scratch);
        var path = Path.Combine(Scratch, "library-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            categories = new[] { new { name = "Movies", folder = "movies", type = "movie" }, new { name = "Shows", folder = "shows", type = "show" } },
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

    private static void Nfo(GoldenFixture f, string folder, string ids) =>
        File.WriteAllText(Path.Combine(f.Media, "shows", folder, "tvshow.nfo"), "<tvshow>" + ids + "</tvshow>");

    // The series as Jellyfin lists it: its name and years (the years a title-only match needs).
    private static void Jellyfin(GoldenFixture f, string folder, string name, int start, int? end = null) =>
        f.JellyfinItems.Add(new MediaBrowser.Controller.Entities.TV.Series
        {
            Name = name, Path = Path.Combine(f.Media, "shows", folder), ProductionYear = start,
            EndDate = end == null ? null : new DateTime(end.Value, 12, 31, 0, 0, 0, DateTimeKind.Utc)
        });

    public static async Task RunAsync(Action<bool, string> check)
    {
        try
        {
            await Routing(check);
            await Merging(check);
            await IntoPlaceholder(check);
        }
        finally
        {
            try { Directory.Delete(Scratch, true); } catch { }
        }
    }

    private static async Task Routing(Action<bool, string> check)
    {
        var layout = new object[]
        {
            new { p = "shows/Quiet Rivers (2026)/Season 01/Quiet Rivers - S01E01.strm", h = H('a'), i = 1 },
            new { p = "shows/Quiet Rivers (2026)/tvshow.nfo" },
            new { p = "shows/Iron Valley (2019)/Season 01/Iron Valley - S01E01.strm", h = H('b'), i = 1 },
            new { p = "shows/Iron Valley (2019)/tvshow.nfo" },
        };
        var torrents = new[] { T(H('a'), "Quiet.Rivers.S01E01.2026.WEB-DL", "Quiet.Rivers.S01E01.mkv"), T(H('b'), "Iron Valley S01 (2019)", "Iron.Valley.S01E01.mkv") };

        // By id: a release under another name, with the series' TMDb id, goes into its folder.
        using (var f = new GoldenFixture(Library(layout, torrents)))
        {
            Nfo(f, "Iron Valley (2019)", "<uniqueid type=\"tmdb\">4242</uniqueid>");
            await f.Engine.FullSyncAsync(f.Torrents);
            var r = await f.Engine.SyncTorrentAsync(New(H('c'), "Eisental S02 2021 WEB-DL 1080p", "Eisental.S02E01.mkv", "Eisental.S02E02.mkv"), "Shows", tmdbId: 4242, forceCategory: true, manualIntake: true);
            var entry = f.Engine.GetManifestEntry(H('c'))!;
            check(r.Success && entry.IsSeries && entry.Dir == Path.Combine(f.Media, "shows", "Iron Valley (2019)") &&
                  File.Exists(Path.Combine(f.Media, "shows", "Iron Valley (2019)", "Season 02", "Iron Valley - S02E01.strm")) && !Directory.Exists(Path.Combine(f.Media, "shows", "Eisental (2021)")),
                "merge: a release with the series' TMDb id goes into that series' folder, named after it");
        }

        // Without ids, by the exact title and a year within the series' years as Jellyfin knows them: the next single
        // episode joins the series folder instead of a folder of its own.
        using (var f = new GoldenFixture(Library(layout, torrents)))
        {
            Jellyfin(f, "Quiet Rivers (2026)", "Quiet Rivers", 2026);
            await f.Engine.FullSyncAsync(f.Torrents);
            var r = await f.Engine.SyncTorrentAsync(New(H('d'), "Quiet.Rivers.S01E02.2026.ATVP.WEB-DL.2160p", "Quiet.Rivers.S01E02.mkv"));
            check(r.Success && f.Engine.GetManifestEntry(H('d'))!.IsSeries && File.Exists(Path.Combine(f.Media, "shows", "Quiet Rivers (2026)", "Season 01", "Quiet Rivers - S01E02.strm")) &&
                  Directory.GetDirectories(Path.Combine(f.Media, "shows")).Length == 2,
                "merge: a single episode without ids joins the series of the same title");

            // A magnet whose file list is not known yet: recorded in the series folder, no stand-in folder of its own.
            var pending = await f.Engine.SyncTorrentAsync(new TorrTorrent { Hash = H('e'), Title = "Quiet Rivers S01E03 2026", Category = "Shows" }, manualIntake: true);
            check(pending.Success && f.Engine.GetManifestEntry(H('e'))!.IsSeries && Directory.GetDirectories(Path.Combine(f.Media, "shows")).Length == 2,
                "merge: a release of a known series without its file list yet is recorded there, without a stand-in folder");
            await f.Engine.SyncTorrentAsync(New(H('e'), "Quiet Rivers S01E03 2026", "Quiet.Rivers.S01E03.mkv"));
            check(File.Exists(Path.Combine(f.Media, "shows", "Quiet Rivers (2026)", "Season 01", "Quiet Rivers - S01E03.strm")), "merge: ...and its episodes follow with the file list");

            // A remake of the same name long before the series started is another series.
            var remake = await f.Engine.SyncTorrentAsync(New(H('f'), "Quiet Rivers (1978) S01 DVDRip", "Quiet.Rivers.1978.S01E01.mkv"));
            check(remake.Success && !f.Engine.GetManifestEntry(H('f'))!.IsSeries && Directory.Exists(Path.Combine(f.Media, "shows", "Quiet Rivers (1978)")),
                "merge: a series of the same title from long before is not put into the folder");
        }

        // Two different series of the same title (different ids) and a release without ids: nothing is guessed.
        using (var f = new GoldenFixture(Library(new object[]
        {
            new { p = "shows/Harbor (2010)/Season 01/Harbor - S01E01.strm", h = H('a'), i = 1 },
            new { p = "shows/Harbor (2010)/tvshow.nfo" },
            new { p = "shows/Harbor (2020)/Season 01/Harbor - S01E01.strm", h = H('b'), i = 1 },
            new { p = "shows/Harbor (2020)/tvshow.nfo" },
        }, new[] { T(H('a'), "Harbor (2010) S01", "Harbor.S01E01.mkv"), T(H('b'), "Harbor (2020) S01", "Harbor.S01E01.mkv") })))
        {
            Nfo(f, "Harbor (2010)", "<uniqueid type=\"tmdb\">1</uniqueid>");
            Nfo(f, "Harbor (2020)", "<uniqueid type=\"tmdb\">2</uniqueid>");
            Jellyfin(f, "Harbor (2010)", "Harbor", 2010);
            Jellyfin(f, "Harbor (2020)", "Harbor", 2020);
            await f.Engine.FullSyncAsync(f.Torrents);
            var r = await f.Engine.SyncTorrentAsync(New(H('c'), "Harbor S02 2021 WEB-DL", "Harbor.S02E01.mkv"));
            check(r.Success && !f.Engine.GetManifestEntry(H('c'))!.IsSeries, "merge: two series of the same title make a release without ids ambiguous: it gets a folder of its own");
        }
    }

    private static async Task Merging(Action<bool, string> check)
    {
        var layout = new object[]
        {
            new { p = "shows/Nocturna E01 ATVP (2026)/Season 01/Nocturna - S01E01.strm", h = H('1'), i = 1 },
            new { p = "shows/Nocturna E01 ATVP (2026)/tvshow.nfo" },
            new { p = "shows/Nocturna E01 ATVP (2026)/poster.jpg" },
            new { p = "shows/Nocturna E02 ATVP (2026)/Season 01/Nocturna - S01E02.strm", h = H('2'), i = 1 },
            new { p = "shows/Nocturna E02 ATVP (2026)/Season 01/Nocturna - S01E02.nfo" },
            new { p = "shows/Nocturna E02 ATVP (2026)/tvshow.nfo" },
            new { p = "shows/Nocturna (2026)/Season 01/Nocturna - S01E01.strm", h = H('3'), i = 1 },
            new { p = "shows/Nocturna (2026)/Season 01/Nocturna - S01E03.strm", h = H('3'), i = 2 },
            new { p = "shows/Nocturna (2026)/tvshow.nfo" },
            new { p = "shows/Nocturna E04 ATVP (2026)/Season 01/Nocturna - S01E04.strm", h = H('4'), i = 1 },
            new { p = "shows/Nocturna E04 ATVP (2026)/Season 01/extra.mkv" },
            new { p = "shows/Nocturna E04 ATVP (2026)/tvshow.nfo" },
        };
        var torrents = new[]
        {
            T(H('1'), "Nocturna.S01E01.2026.ATVP.WEB-DL", "Nocturna.S01E01.mkv"),
            T(H('2'), "Nocturna.S01E02.2026.ATVP.WEB-DL", "Nocturna.S01E02.mkv"),
            T(H('3'), "Nocturna S01 2026 WEB-DL", "Nocturna.S01E01.mkv", "Nocturna.S01E03.mkv"),
            T(H('4'), "Nocturna.S01E04.2026.ATVP.WEB-DL", "Nocturna.S01E04.mkv"),
        };

        using var f = new GoldenFixture(Library(layout, torrents));
        foreach (var folder in new[] { "Nocturna E01 ATVP (2026)", "Nocturna E02 ATVP (2026)", "Nocturna (2026)", "Nocturna E04 ATVP (2026)" })
        {
            Nfo(f, folder, "<uniqueid type=\"tmdb\">777</uniqueid>");
        }

        var before = f.Snapshot();
        await f.Engine.FullSyncAsync(f.Torrents);
        check(f.Diff(before).Count == 0, "merge: a sync never merges duplicate folders by itself");

        var groups = f.Engine.FindSeriesDuplicates();
        var group = groups.Single();
        check(group.Folders.Count == 4 && group.Folders[0].Dir.EndsWith("Nocturna (2026)", StringComparison.Ordinal) && group.Ids.Contains("tmdb:777"),
            "merge: the four folders of one series are found, the one with most episodes first");

        var target = group.Folders[0].Dir;
        var sources = group.Folders.Skip(1).Select(x => x.Dir).ToList();
        var plan = f.Engine.PlanSeriesMerge(target, sources);
        check(plan.Refused == null && plan.Moves.Count == 3 && plan.Moves.Count(m => m.SecondVersion) == 1 && plan.Left.Count == 1 && plan.Left[0].EndsWith("extra.mkv", StringComparison.Ordinal) && plan.Token.Length == 16,
            "merge: the dry run lists three moves (one a second version of an episode the target has) and the real video that stays");
        check(f.Diff(before).Count == 0, "merge: the dry run changes nothing");

        var wrong = await f.Engine.MergeSeriesAsync(target, sources, "0000000000000000");
        check(wrong.Refused != null && f.Diff(before).Count == 0, "merge: a wrong token merges nothing");

        var merged = await f.Engine.MergeSeriesAsync(target, sources, plan.Token);
        var s01 = Path.Combine(target, "Season 01");
        check(merged.Refused == null &&
              File.Exists(Path.Combine(s01, "Nocturna - S01E02.strm")) && File.Exists(Path.Combine(s01, "Nocturna - S01E02.nfo")) && File.Exists(Path.Combine(s01, "Nocturna - S01E04.strm")) &&
              File.Exists(Path.Combine(s01, "Nocturna - S01E01.strm")) && Directory.GetFiles(s01, "Nocturna - S01E01 [*].strm").Length == 1,
            "merge: the episodes are in the kept folder, a second copy of an episode next to it as a second version, sidecars moved along");
        check(!Directory.Exists(Path.Combine(f.Media, "shows", "Nocturna E01 ATVP (2026)")) && !Directory.Exists(Path.Combine(f.Media, "shows", "Nocturna E02 ATVP (2026)")) &&
              File.Exists(Path.Combine(f.Media, "shows", "Nocturna E04 ATVP (2026)", "Season 01", "extra.mkv")),
            "merge: emptied folders are removed, a folder with a file that is not the plugin's stays");
        check(new[] { H('1'), H('2'), H('4') }.All(h => f.Engine.GetManifestEntry(h) is { IsSeries: true } e && e.Dir == target), "merge: the moved torrents are series releases of the kept folder");
        var after = f.Snapshot();
        await f.Engine.FullSyncAsync(f.Torrents);
        check(f.Diff(after).Count == 0, "merge: the next sync keeps the merged folder as it is");
        var again = await f.Engine.MergeSeriesAsync(target, sources.Where(Directory.Exists).ToList(), plan.Token);
        check(again.Refused != null, "merge: the same token does not merge twice");

        // A merge before any sync read the library (a fresh install): the library is recorded first, so the moved
        // torrents keep their placement history and the kept folder's own torrent is known too.
        using var fresh = new GoldenFixture(Library(layout, torrents));
        foreach (var folder in new[] { "Nocturna E01 ATVP (2026)", "Nocturna E02 ATVP (2026)", "Nocturna (2026)", "Nocturna E04 ATVP (2026)" })
        {
            Nfo(fresh, folder, "<uniqueid type=\"tmdb\">777</uniqueid>");
        }

        var freshGroup = fresh.Engine.FindSeriesDuplicates().Single();
        var freshTarget = freshGroup.Folders[0].Dir;
        var freshSources = freshGroup.Folders.Skip(1).Select(x => x.Dir).ToList();
        var freshPlan = fresh.Engine.PlanSeriesMerge(freshTarget, freshSources);
        var freshMerged = await fresh.Engine.MergeSeriesAsync(freshTarget, freshSources, freshPlan.Token);
        check(freshMerged.Refused == null && fresh.Engine.GetManifestAdoptedUtc() != null && fresh.Engine.GetManifestEntry(H('3')) is { Dir: var kept } && kept == freshTarget &&
              new[] { H('1'), H('2'), H('4') }.All(h => fresh.Engine.GetManifestEntry(h) is { IsSeries: true, AddedBy: "adopted" } e && e.Dir == freshTarget && e.Files.Count == 1),
            "merge: a merge before the first sync records the library first, then merges");
    }
    // A series that is only a placeholder in the target folder: real episodes moving in take the placeholder's place
    // (its name included, with their own NFO), as in a sync; a season folder only the placeholder was in goes too.
    private static async Task IntoPlaceholder(Action<bool, string> check)
    {
        const string Placeholder = "http://127.0.0.1:8091/t2j-placeholder?imdb=tt0909191&tmdb=9191&kind=tv\n";
        foreach (var season in new[] { 1, 2 })
        {
            var layout = new List<object> { new { p = "shows/Show (2020)/tvshow.nfo" }, new { p = "shows/Show Dup/tvshow.nfo" } };
            for (var e = 1; e <= 8; e++)
            {
                layout.Add(new { p = $"shows/Show Dup/Season {season:D2}/Show S{season:D2}E{e:D2}.strm", h = H('a'), i = e });
            }

            layout.Add(new { p = $"shows/Show Dup/Season {season:D2}/Show S{season:D2}E01.nfo" });
            var files = Enumerable.Range(1, 8).Select(e => $"Show.S{season:D2}E{e:D2}.mkv").ToArray();
            using var f = new GoldenFixture(Library(layout, new[] { T(H('a'), $"Show (2020) S{season:D2}", files) }));
            foreach (var folder in new[] { "Show (2020)", "Show Dup" })
            {
                Nfo(f, folder, "<uniqueid type=\"tmdb\">9191</uniqueid>");
            }

            var target = Path.Combine(f.Media, "shows", "Show (2020)");
            var s01 = Path.Combine(target, "Season 01");
            Directory.CreateDirectory(s01);
            var placeholder = Path.Combine(s01, "Show - S01E01.strm");
            File.WriteAllText(placeholder, Placeholder);
            File.WriteAllText(Path.ChangeExtension(placeholder, ".nfo"), "<episodedetails><title>Episode 1</title></episodedetails>");
            if (season == 2)
            {
                // What Jellyfin's NFO saver writes next to the placeholder's season.
                File.WriteAllText(Path.Combine(s01, "season.nfo"), "<season><seasonnumber>1</seasonnumber></season>");
                File.WriteAllText(Path.Combine(s01, "poster.jpg"), "jpg");
            }
            var realNfo = Path.Combine(f.Media, "shows", "Show Dup", $"Season {season:D2}", $"Show S{season:D2}E01.nfo");
            File.WriteAllText(realNfo, "<episodedetails><title>The real one</title></episodedetails>");
            await f.Engine.FullSyncAsync(f.Torrents);

            var plan = f.Engine.PlanSeriesMerge(target, new[] { Path.Combine(f.Media, "shows", "Show Dup") });
            var first = plan.Moves.SingleOrDefault(m => m.Season == season && m.Episode == 1);
            if (season == 1)
            {
                check(plan.Refused == null && plan.Removed.Contains(placeholder) && first != null && first.To == placeholder && !first.SecondVersion && !first.SameFile && first.Sidecar &&
                      plan.Deleted.Contains(Path.ChangeExtension(placeholder, ".nfo")) && plan.Moves.All(m => !m.To.Contains('[', StringComparison.Ordinal)),
                    "merge into a placeholder: the dry run removes the target's placeholder and the real S01E01 takes its name, with its own NFO " + plan.Refused);
            }
            else
            {
                check(plan.Refused == null && plan.Removed.Contains(placeholder) && plan.DeletedFolders.Contains(s01) && first != null && first.To.StartsWith(Path.Combine(target, "Season 02"), StringComparison.Ordinal) &&
                      plan.Deleted.Contains(Path.Combine(s01, "season.nfo")) && plan.Deleted.Contains(Path.Combine(s01, "poster.jpg")),
                    "merge into a placeholder: the target's placeholder goes even when its season gets no episode, with the season folder and the metadata only it had " + plan.Refused);
            }

            var done = await f.Engine.MergeSeriesAsync(target, plan.Sources, plan.Token);
            var strms = Directory.GetFiles(target, "*.strm", SearchOption.AllDirectories);
            var e01 = Path.Combine(target, $"Season {season:D2}", $"Show - S{season:D2}E01.strm");
            check(done.Refused == null && strms.Length == 8 && strms.All(p => !File.ReadAllText(p).Contains("t2j-placeholder", StringComparison.Ordinal) && !p.Contains('[', StringComparison.Ordinal)) &&
                  File.ReadAllText(e01).Contains("link=" + H('a') + "&index=1&", StringComparison.Ordinal) &&
                  File.ReadAllText(Path.ChangeExtension(e01, ".nfo")).Contains("The real one", StringComparison.Ordinal) &&
                  !Directory.Exists(Path.Combine(f.Media, "shows", "Show Dup")) && (season == 1 || !Directory.Exists(s01)),
                $"merge into a placeholder: 8 real episodes in the target, no placeholder and no second version left (season {season}) " + done.Refused);
        }

        // Only the series' own placeholder in a season folder counts: a movie placeholder ("Extras/Trailer.strm") and a
        // foreign .strm stay, and the episodes go into the placeholder's season folder, not into "Extras".
        {
            var layout = new List<object> { new { p = "shows/Show (2020)/tvshow.nfo" }, new { p = "shows/Show Dup/tvshow.nfo" } };
            for (var e = 1; e <= 3; e++)
            {
                layout.Add(new { p = $"shows/Show Dup/Season 01/Show S01E{e:D2}.strm", h = H('b'), i = e });
            }

            using var f = new GoldenFixture(Library(layout, new[] { T(H('b'), "Show (2020) S01", "Show.S01E01.mkv", "Show.S01E02.mkv", "Show.S01E03.mkv") }));
            foreach (var folder in new[] { "Show (2020)", "Show Dup" })
            {
                Nfo(f, folder, "<uniqueid type=\"tmdb\">9191</uniqueid>");
            }

            var target = Path.Combine(f.Media, "shows", "Show (2020)");
            var s01 = Path.Combine(target, "Season 01");
            var extras = Path.Combine(target, "Extras");
            Directory.CreateDirectory(s01);
            Directory.CreateDirectory(extras);
            var placeholder = Path.Combine(s01, "Show - S01E01.strm");
            var own = Path.Combine(s01, "My own.strm");
            var trailer = Path.Combine(extras, "Trailer.strm");
            File.WriteAllText(placeholder, Placeholder);
            File.WriteAllText(own, "http://example.test/my-own-stream\n");
            File.WriteAllText(trailer, "http://127.0.0.1:8091/t2j-placeholder?imdb=tt0000001\n");
            await f.Engine.FullSyncAsync(f.Torrents);

            var plan = f.Engine.PlanSeriesMerge(target, new[] { Path.Combine(f.Media, "shows", "Show Dup") });
            check(plan.Refused == null && plan.Removed.SequenceEqual(new[] { placeholder }) && plan.Moves.Count == 3 && plan.Moves.All(m => Path.GetDirectoryName(m.To) == s01),
                "merge into a placeholder: only the series placeholder in a season folder goes; the episodes go into its season folder, not into Extras " + string.Join("|", plan.Moves.Select(m => m.To)));
            var done = await f.Engine.MergeSeriesAsync(target, plan.Sources, plan.Token);
            check(done.Refused == null && File.Exists(trailer) && File.Exists(own) && File.ReadAllText(own).Contains("my-own-stream", StringComparison.Ordinal) &&
                  Directory.GetFiles(extras, "*.strm").Length == 1 && Directory.GetFiles(s01, "*.strm").Length == 4,
                "merge into a placeholder: a movie placeholder and a foreign .strm in the target stay as they were " + done.Refused);
        }
    }
}
