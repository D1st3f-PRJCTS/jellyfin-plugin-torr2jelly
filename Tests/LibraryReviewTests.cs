using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// The scenarios of the stage 1 and stage 2 reviews, on small made-up libraries staged like the golden test: renamed
/// folders, an unmounted disk at the first start, interrupted updates replayed late or onto a missing disk, a damaged
/// manifest, a series release replaced, numbering that changed. Nothing may be deleted, moved or resurrected that the
/// user did not ask for.
/// </summary>
public static class LibraryReviewTests
{
    private const string HA = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string HB0 = "b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0";
    private const string HB1 = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";
    private const string HB2 = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string HM = "c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1";
    private const string HD0 = "d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0";
    private const string HD1 = "d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1";
    private const string Base = "http://ts.test:8090";

    private static readonly string Scratch = Path.Combine(Path.GetTempPath(), "t2j-review-" + Guid.NewGuid().ToString("N"));

    public static async Task RunAsync(Action<bool, string> check)
    {
        try
        {
            await Renames(check);
            await UnmountedAndJournals(check);
            await Everyday(check);
            await Stage2(check);
            await Renumbering(check);
            await Review3(check);
            await PlaybackHook(check);
            await FinalReview(check);
            await CarryWatched(check);
            await RelayoutIds(check);
        }
        finally
        {
            try { Directory.Delete(Scratch, true); } catch { }
        }
    }

    private static string Library(Action<List<object>>? tweak = null)
    {
        var layout = new List<object>
        {
            new { p = "shows/Alpha Show (2020)/Season 01/Alpha Show - S01E01.strm", h = HA, i = 1 },
            new { p = "shows/Alpha Show (2020)/Season 01/Alpha Show - S01E02.strm", h = HA, i = 2 },
            new { p = "shows/Alpha Show (2020)/tvshow.nfo" },
            new { p = "shows/Beta Show (2019)/Season 01/Beta Show - S01E01.strm", h = HB0, i = 1 },
            new { p = "shows/Beta Show (2019)/Season 01/Beta Show - S01E02.strm", h = HB0, i = 2 },
            new { p = "shows/Beta Show (2019)/Season 2/Beta S02E01.strm", h = HB1, i = 1 },
            new { p = "shows/Beta Show (2019)/Season 2/Beta S02E02.strm", h = HB1, i = 2 },
            new { p = "shows/Beta Show (2019)/tvshow.nfo" },
            new { p = "movies/Gamma Movie (2010)/Gamma Movie (2010).strm", h = HM, i = 1 },
            new { p = "movies/Gamma Movie (2010)/movie.nfo" },
            new { p = "movies/Gamma Movie (2010)/Gamma Movie (2010).nfo" },
            new { p = "movies/Delta Movie (2015)/Delta Movie (2015).strm", h = HD0, i = 1 },
            new { p = "movies/Delta Movie (2015)/movie.nfo" },
            new { p = "movies/Delta Movie (2015)/Delta Movie (2015) - 2160p (20 GB).strm", h = HD1, i = 1 },
        };
        tweak?.Invoke(layout);
        return Write(new
        {
            categories = new[] { new { name = "Movies", folder = "movies", type = "movie" }, new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout,
            alternateStreams = new Dictionary<string, object>
            {
                [HB1] = new { targetDir = "shows/Beta Show (2019)", strmPath = "", kind = "series" },
                [HD1] = new { targetDir = "movies/Delta Movie (2015)", strmPath = "movies/Delta Movie (2015)/Delta Movie (2015) - 2160p (20 GB).strm", kind = "alternate" },
            },
            torrents = new object[]
            {
                T(HA, "Alpha Show (2020) S01 1080p", "Shows", "Alpha.Show.S01E01.1080p.mkv", "Alpha.Show.S01E02.1080p.mkv"),
                T(HB0, "Beta Show S01 (2019) 1080p", "Shows", "Beta.Show.S01E01.mkv", "Beta.Show.S01E02.mkv"),
                T(HB1, "Beta Show S02 (2019) 1080p", "Shows", "Beta.Show.S02E01.mkv", "Beta.Show.S02E02.mkv"),
                T(HM, "Gamma Movie (2010) 1080p", "Movies", "Gamma.Movie.2010.1080p.mkv"),
                T(HD0, "Delta Movie (2015) 1080p", "Movies", "Delta.Movie.2015.1080p.mkv"),
                T(HD1, "Delta Movie (2015) 2160p", "Movies", "Delta.Movie.2015.2160p.mkv"),
            }
        });
    }

    private static string Write(object corpus)
    {
        Directory.CreateDirectory(Scratch);
        var path = Path.Combine(Scratch, "library-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(corpus));
        return path;
    }

    private static object T(string hash, string title, string category, params string[] files) => new
    {
        hash, title, category, size = 1000L,
        files = files.Select((f, n) => new { id = n + 1, path = f, length = 1000L }).ToArray()
    };

    private static string Describe(List<string> diff) => diff.Count == 0 ? string.Empty : " — " + string.Join(" | ", diff.Take(6));

    // ---- review 1, items 1, 2, 8: a renamed folder takes its placement along, whatever its kind and the list order
    private static async Task Renames(Action<bool, string> check)
    {
        foreach (var (name, from, to, first) in new (string, string, string, string?)[]
        {
            ("a standalone show folder", "shows/Alpha Show (2020)", "shows/Alpha Show", null),
            ("a standalone movie folder", "movies/Gamma Movie (2010)", "movies/Gamma (2010)", null),
            ("a series folder with a merged release", "shows/Beta Show (2019)", "shows/Beta (2019)", null),
            ("a series folder with a merged release, release listed first", "shows/Beta Show (2019)", "shows/Beta (2019)", HB1),
            ("a movie folder with a version", "movies/Delta Movie (2015)", "movies/Delta (2015)", null),
            ("a movie folder with a version, version listed first", "movies/Delta Movie (2015)", "movies/Delta (2015)", HD1),
        })
        {
            using var f = new GoldenFixture(Library());
            await f.Engine.FullSyncAsync(f.Torrents);
            Directory.Move(Path.Combine(f.Media, from), Path.Combine(f.Media, to));
            var before = f.Snapshot();
            var ordered = first == null ? f.Torrents : f.Torrents.OrderBy(t => t.Hash == first ? 0 : 1).ToList();
            var report = await f.Engine.FullSyncAsync(ordered);
            var diff = f.Diff(before);
            check(report.Failed == 0 && diff.Count == 0, $"review: renaming {name} changes nothing" + Describe(diff));
        }

        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            Directory.Move(Path.Combine(f.Media, "shows", "Beta Show (2019)"), Path.Combine(f.Media, "shows", "Beta (2019)"));
            Directory.Move(Path.Combine(f.Media, "movies", "Delta Movie (2015)"), Path.Combine(f.Media, "movies", "Delta (2015)"));
            await f.Engine.FullSyncAsync(f.Torrents.OrderByDescending(t => t.Hash).ToList());
            var release = f.Engine.GetManifestEntry(HB1)!;
            var version = f.Engine.GetManifestEntry(HD1)!;
            check(release.IsSeries && release.Dir == Path.Combine(f.Media, "shows", "Beta (2019)"), "review: a merged release keeps its kind and follows the renamed series folder");
            check(version.IsAlternate && version.Dir == Path.Combine(f.Media, "movies", "Delta (2015)") && version.StrmPath!.StartsWith(version.Dir, StringComparison.Ordinal),
                "review: a version keeps its kind and follows the renamed movie folder");
        }
    }

    // ---- review 1, items 3, 4, 5: unmounted disks, interrupted updates, the manifest backup
    private static async Task UnmountedAndJournals(Action<bool, string> check)
    {
        // First start after the update while the shows disk is not mounted (an empty mount point).
        using (var f = new GoldenFixture(Library()))
        {
            var before = f.Snapshot();
            var shows = Path.Combine(f.Media, "shows");
            var real = Path.Combine(f.Root, "shows-real");
            Directory.Move(shows, real);
            Directory.CreateDirectory(shows);
            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(report.Failed > 0 && !Directory.EnumerateFileSystemEntries(shows).Any(), "review: the first start with an unmounted shows disk writes nothing into the mount point");
            Directory.Delete(shows);
            Directory.Move(real, shows);
            report = await f.Engine.FullSyncAsync(f.Torrents);
            var diff = f.Diff(before);
            check(report.Failed == 0 && diff.Count == 0, "review: ...and once it is mounted the library is as it was" + Describe(diff));
        }

        // A journal older than the replay window is set aside, not replayed.
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var target = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E01.strm");
            var gone = Path.Combine(f.Media, "movies", "Gamma Movie (2010)", "Gamma Movie (2010).strm");
            var oldBytes = Convert.ToBase64String(File.ReadAllBytes(gone));
            File.Delete(gone);
            var journalDir = Path.Combine(f.Root, "data", "torr2jelly", "journal");
            Directory.CreateDirectory(journalDir);
            var journal = Path.Combine(journalDir, "20260101000000000-x.jsonl");
            File.WriteAllLines(journal, new[]
            {
                "{\"op\":\"begin\",\"path\":\"sync old\"}",
                "{\"op\":\"create\",\"path\":" + JsonSerializer.Serialize(target) + ",\"new\":\"" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))) + "\"}",
                "{\"op\":\"delete\",\"path\":" + JsonSerializer.Serialize(gone) + ",\"old\":\"" + oldBytes + "\"}",
            });
            File.SetLastWriteTimeUtc(journal, DateTime.UtcNow.AddDays(-2));
            var before = f.Snapshot();
            var engine = f.NewEngine();
            await engine.FullSyncAsync(f.Torrents.Where(t => t.Hash != HM).ToList());
            var diff = f.Diff(before);
            check(diff.Count == 0 && File.Exists(journal[..^".jsonl".Length] + ".stale") && engine.GetLibraryNotices().Any(n => n.Contains(".stale", StringComparison.Ordinal)),
                "review: a stale journal is set aside and shown, never replayed" + Describe(diff));
        }

        // A recent journal whose file was written again later (same bytes, later time) is not taken back.
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var target = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E01.strm");
            var journalDir = Path.Combine(f.Root, "data", "torr2jelly", "journal");
            Directory.CreateDirectory(journalDir);
            var t = DateTime.UtcNow.AddMinutes(-5).Ticks;
            File.WriteAllLines(Path.Combine(journalDir, "20260101000000000-y.jsonl"), new[]
            {
                "{\"op\":\"create\",\"path\":" + JsonSerializer.Serialize(target) + ",\"t\":" + t + ",\"new\":\"" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))) + "\"}",
            });
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
            _ = await f.NewEngine().FullSyncAsync(f.Torrents);
            check(File.Exists(target), "review: a file written again after the journaled change is not taken back");
        }

        // A journal replayed while the root it names is not mounted: nothing is created there, the journal waits.
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var ghost = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E09.strm");
            var journalDir = Path.Combine(f.Root, "data", "torr2jelly", "journal");
            Directory.CreateDirectory(journalDir);
            var journal = Path.Combine(journalDir, "20260101000000000-z.jsonl");
            File.WriteAllLines(journal, new[]
            {
                "{\"op\":\"delete\",\"path\":" + JsonSerializer.Serialize(ghost) + ",\"old\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes("x")) + "\"}",
                "{\"op\":\"rmdir\",\"path\":" + JsonSerializer.Serialize(Path.Combine(f.Media, "shows", "Zeta (2001)")) + "}",
            });
            var shows = Path.Combine(f.Media, "shows");
            Directory.Move(shows, Path.Combine(f.Root, "shows-away"));
            await f.NewEngine().FullSyncAsync(f.Torrents.Where(t => t.Category == "Movies").ToList());
            check(!Directory.Exists(shows) && File.Exists(journal), "review: a journal naming an unmounted disk creates nothing there and waits");
        }

        // A damaged manifest is read from its backup; the next save does not overwrite the backup with the damaged file.
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var manifest = Path.Combine(f.Root, "data", "torr2jelly", "library-manifest.json");
            File.WriteAllText(manifest, "{ broken");
            var engine = f.NewEngine();
            await engine.FullSyncAsync(f.Torrents);
            var bak = File.ReadAllText(manifest + ".bak");
            var readable = true;
            try { JsonDocument.Parse(bak).Dispose(); } catch (JsonException) { readable = false; }
            check(readable && engine.GetManifestEntries().Count == 6, "review: after a restore from the backup the backup stays readable");
            File.Delete(manifest);
            check(f.NewEngine().GetManifestEntries().Count == 6, "review: a missing manifest with a backup is read from the backup");
        }

        // UpdateNfoAsync never creates a folder and never writes outside the plugin's items.
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var missing = Path.Combine(f.Media, "movies", "Omega (1999)", "movie.nfo");
            check(!await f.Engine.UpdateNfoAsync(missing, _ => "<movie/>") && !Directory.Exists(Path.GetDirectoryName(missing)), "review: UpdateNfoAsync does not create a missing folder");
            var foreign = Path.Combine(f.Media, "movies", "Someone Else (2000)");
            Directory.CreateDirectory(foreign);
            check(!await f.Engine.UpdateNfoAsync(Path.Combine(foreign, "movie.nfo"), _ => "<movie/>") && !File.Exists(Path.Combine(foreign, "movie.nfo")), "review: UpdateNfoAsync does not write into a folder that holds no item of the plugin");
            var own = Path.Combine(f.Media, "movies", "Gamma Movie (2010)", "movie.nfo");
            check(await f.Engine.UpdateNfoAsync(own, _ => "<movie><runtime>90</runtime></movie>") && File.ReadAllText(own).Contains("<runtime>90</runtime>"), "review: UpdateNfoAsync writes the .nfo of the plugin's own item");
        }

        // A season folder that cannot be read at the first start: nothing new is placed next to it.
        if (!OperatingSystem.IsWindows())
        {
            using var f = new GoldenFixture(Library());
            var alpha = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 01");
            f.Torrents.First(t => t.Hash == HA).Title = "Alpha.Show.S01.1080p.WEB";
            var before = f.Snapshot();
            File.SetUnixFileMode(alpha, UnixFileMode.None);
            try
            {
                var report = await f.Engine.FullSyncAsync(f.Torrents);
                File.SetUnixFileMode(alpha, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var diff = f.Diff(before);
                check(report.Failed >= 1 && !Directory.Exists(Path.Combine(f.Media, "shows", "Alpha Show")), "review: an unreadable season folder does not lead to a second copy of the show" + Describe(diff));
                report = await f.Engine.FullSyncAsync(f.Torrents);
                diff = f.Diff(before);
                check(report.Failed == 0 && diff.Count == 0, "review: ...and once readable the library is as it was" + Describe(diff));
            }
            finally
            {
                File.SetUnixFileMode(alpha, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    // ---- everyday changes by hand and the replacement of a series release (review 1, item 6)
    private static async Task Everyday(Action<bool, string> check)
    {
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var before = f.Snapshot();
            await f.Engine.FullSyncAsync(f.Torrents.Where(t => t.Hash == HM).ToList());
            await f.Engine.FullSyncAsync(f.Torrents);
            check(f.Diff(before).Count == 0, "review: a partial TorrServer list, then the full one, changes nothing");
            foreach (var t in f.Torrents) t.Category = t.Category == "Shows" ? "Movies" : "Shows";
            await f.Engine.FullSyncAsync(f.Torrents);
            check(f.Diff(before).Count == 0, "review: categories changed in TorrServer move nothing");
        }

        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var e2 = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E02.strm");
            var content = File.ReadAllText(e2);
            File.Delete(e2);
            await f.Engine.FullSyncAsync(f.Torrents);
            check(File.Exists(e2) && File.ReadAllText(e2) == content, "review: an episode deleted by hand is put back where it was");
            var moved = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 1", "Alpha S01E02.strm");
            Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
            File.Move(e2, moved);
            var before = f.Snapshot();
            await f.Engine.FullSyncAsync(f.Torrents);
            check(f.Diff(before).Count == 0, "review: an episode moved by hand stays where it was moved");
        }

        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var before = f.Snapshot();
            var newer = new TorrTorrent
            {
                Hash = HB2, Title = "Beta Show S02 (2019) 1080p REPACK", Category = "Shows", TorrentSize = 1000,
                FileStats = new List<TorrTorrentFile>
                {
                    new() { Id = 1, Path = "Beta.Show.S02E01.mkv", Length = 1000 },
                    new() { Id = 2, Path = "Beta.Show.S02E02.mkv", Length = 1000 },
                    new() { Id = 3, Path = "Beta.Show.S02E03.mkv", Length = 1000 },
                }
            };
            var r = await f.Engine.ReplaceSeriesTorrentsAsync(Path.Combine(f.Media, "shows", "Beta Show (2019)"), newer, new[] { HB1 });
            var diff = f.Diff(before);
            check(r.Success && diff.Count == 3 &&
                  diff.Contains("rewritten shows/Beta Show (2019)/Season 2/Beta S02E01.strm") && diff.Contains("rewritten shows/Beta Show (2019)/Season 2/Beta S02E02.strm") &&
                  diff.Any(d => d.StartsWith("created shows/Beta Show (2019)/Season 2/", StringComparison.Ordinal)),
                "review: a replaced release takes over the old episodes' files and puts a new episode into the existing season folder" + Describe(diff));
        }

        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var before = f.Snapshot();
            var t = f.Torrents.First(x => x.Hash == HM);
            var r = await f.Engine.SyncTorrentAsync(t, "Movies", customTitle: "Gamma Movie (2010)", forceCategory: true, manualIntake: true, relayout: true);
            check(r.Success && f.Diff(before).Count == 0, "review: a relayout that lands on the same place changes nothing");
        }
    }

    // ---- review 2: the empty mount point after 7970afd, planned paths over another file of the same torrent
    private static async Task Stage2(Action<bool, string> check)
    {
        static string H(char c) => new(c, 40);
        static string Small(IEnumerable<object> layout, IEnumerable<object> torrents) => Write(new
        {
            categories = new[] { new { name = "Movies", folder = "movies", type = "movie" }, new { name = "Shows", folder = "shows", type = "show" }, new { name = "Cartoons", folder = "cartoons", type = "movie" } },
            streamBase = Base,
            layout = layout.ToList(),
            alternateStreams = new Dictionary<string, object>(),
            torrents = torrents.ToList()
        });

        // One known item folder, disk not mounted.
        using (var f = new GoldenFixture(Small(
            new object[] { new { p = "cartoons/Kappa (2001)/Kappa (2001).strm", h = H('a'), i = 1 }, new { p = "movies/Gamma (2010)/Gamma (2010).strm", h = H('c'), i = 1 } },
            new[] { T(H('a'), "Kappa (2001) 1080p", "Cartoons", "Kappa.2001.mkv"), T(H('c'), "Gamma (2010) 1080p", "Movies", "Gamma.2010.mkv") })))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var cartoons = Path.Combine(f.Media, "cartoons");
            Directory.Move(cartoons, Path.Combine(f.Root, "cartoons-real"));
            Directory.CreateDirectory(cartoons);
            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(report.Failed == 1 && !Directory.EnumerateFileSystemEntries(cartoons).Any(), "review 2: one known item folder and an empty mount point: nothing is written");
        }

        // Two known folders, one torrent gone from TorrServer, disk not mounted.
        using (var f = new GoldenFixture(Small(
            new object[] { new { p = "cartoons/Kappa (2001)/Kappa (2001).strm", h = H('a'), i = 1 }, new { p = "cartoons/Lambda (2002)/Lambda (2002).strm", h = H('b'), i = 1 } },
            new[] { T(H('a'), "Kappa (2001) 1080p", "Cartoons", "Kappa.2001.mkv"), T(H('b'), "Lambda (2002) 1080p", "Cartoons", "Lambda.2002.mkv") })))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var onlyA = f.Torrents.Where(t => t.Hash == H('a')).ToList();
            await f.Engine.FullSyncAsync(onlyA);
            var cartoons = Path.Combine(f.Media, "cartoons");
            Directory.Move(cartoons, Path.Combine(f.Root, "cartoons-real"));
            Directory.CreateDirectory(cartoons);
            var report = await f.Engine.FullSyncAsync(onlyA);
            check(report.Failed == 1 && !Directory.EnumerateFileSystemEntries(cartoons).Any(), "review 2: entries of torrents gone from TorrServer still say the folder should not be empty");
        }

        // The only item folder of a category deleted by hand: not put back, and the category stays usable.
        using (var f = new GoldenFixture(Small(
            new object[] { new { p = "cartoons/Kappa (2001)/Kappa (2001).strm", h = H('a'), i = 1 } },
            new[] { T(H('a'), "Kappa (2001) 1080p", "Cartoons", "Kappa.2001.mkv") })))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            Directory.Delete(Path.Combine(f.Media, "cartoons", "Kappa (2001)"), true);
            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(report.Gone == 1 && !Directory.Exists(Path.Combine(f.Media, "cartoons", "Kappa (2001)")), "review 2: the only item folder deleted by hand is not put back");
            var lambda = new TorrTorrent { Hash = H('e'), Title = "Lambda (2002) 1080p", Category = "Cartoons", FileStats = new() { new() { Id = 1, Path = "Lambda.2002.mkv", Length = 1 } } };
            var added = await f.Engine.SyncTorrentAsync(lambda, "Cartoons", forceCategory: true, manualIntake: true);
            check(added.Success && File.Exists(Path.Combine(f.Media, "cartoons", "Lambda (2002)", "Lambda (2002).strm")), "review 2: ...and a new item can still be added to that category (its folder is marked real)");
        }

        // A planned path that holds another file of the same torrent is never written over.
        using (var f = new GoldenFixture(Small(
            new object[] { new { p = "shows/Mu (2015)/Season 01/Mu - S01E01.strm", h = H('d'), i = 2 }, new { p = "shows/Mu (2015)/tvshow.nfo" } },
            new[] { T(H('d'), "Mu (2015) S01", "Shows", "Mu.S01E01.mkv", "Mu.S01E02.mkv") })))
        {
            var strm = Path.Combine(f.Media, "shows", "Mu (2015)", "Season 01", "Mu - S01E01.strm");
            var before = File.ReadAllBytes(strm);
            await f.Engine.FullSyncAsync(f.Torrents);
            var snapshot = f.Snapshot();
            await f.Engine.FullSyncAsync(f.Torrents);
            check(File.ReadAllBytes(strm).SequenceEqual(before) && f.Diff(snapshot).Count == 0, "review 2: a new file of a torrent never takes over a .strm another file of it plays, and the next sync changes nothing");
        }

        using (var f = new GoldenFixture(Small(
            new object[] { new { p = "shows/Nu (2016)/Season 01/Nu - S01E01.strm", h = H('e'), i = 1 }, new { p = "shows/Nu (2016)/Season 01/Nu - S01E02.strm", h = H('e'), i = 2 }, new { p = "shows/Nu (2016)/tvshow.nfo" } },
            new[] { T(H('e'), "Nu (2016) S01", "Shows", "Pack/Nu 1.mkv", "Pack/Nu 10.mkv", "Pack/Nu 2.mkv") })))
        {
            var e2 = Path.Combine(f.Media, "shows", "Nu (2016)", "Season 01", "Nu - S01E02.strm");
            var before = File.ReadAllBytes(e2);
            await f.Engine.FullSyncAsync(f.Torrents);
            var snapshot = f.Snapshot();
            await f.Engine.FullSyncAsync(f.Torrents);
            check(File.ReadAllBytes(e2).SequenceEqual(before) && f.Diff(snapshot).Count == 0, "review 2: the new numbering order never moves an existing episode to another file");
        }
    }

    // ---- TorrServer numbers the files of a torrent differently: the .strm files stay and follow their files
    private static async Task Renumbering(Action<bool, string> check)
    {
        using var f = new GoldenFixture(Library());
        await f.Engine.FullSyncAsync(f.Torrents);
        var alpha = f.Torrents.First(t => t.Hash == HA);
        foreach (var file in alpha.FileStats!)
        {
            file.Id = file.Id == 1 ? 2 : 1; // E01 is file 2 now, E02 file 1
        }

        var e1 = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E01.strm");
        var e2 = Path.Combine(f.Media, "shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E02.strm");
        var before = f.Snapshot();
        await f.Engine.FullSyncAsync(f.Torrents);
        var diff = f.Diff(before);
        check(File.ReadAllText(e1).Contains("index=2&", StringComparison.Ordinal) && File.ReadAllText(e2).Contains("index=1&", StringComparison.Ordinal) &&
              diff.Count == 2 && diff.All(d => d.StartsWith("rewritten ", StringComparison.Ordinal)),
            "review: renumbered files: each .strm stays where it is and plays its own episode again" + Describe(diff));
        check(f.Engine.GetLibraryNotices().Any(n => n.Contains("renumbered", StringComparison.Ordinal)), "review: the renumbering is shown on the status page");
        before = f.Snapshot();
        await f.Engine.FullSyncAsync(f.Torrents);
        check(f.Diff(before).Count == 0, "review: ...and the next sync changes nothing");
    }

    // ---- review 3: a folder deleted by hand stays gone after a partial list; unreadable folders block only their own item
    private static async Task Review3(Action<bool, string> check)
    {
        static string H(char c) => new(c, 40);
        static string Small(IEnumerable<object> layout, IEnumerable<object> torrents) => Write(new
        {
            categories = new[] { new { name = "Movies", folder = "movies", type = "movie" }, new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout = layout.ToList(),
            alternateStreams = new Dictionary<string, object>(),
            torrents = torrents.ToList()
        });

        // P1. A folder deleted by hand: not put back by the full list, nor after one partial list without the torrent.
        using (var f = new GoldenFixture(Small(
            new object[] { new { p = "movies/Rho (2003)/Rho (2003).strm", h = H('f'), i = 1 }, new { p = "movies/Sigma (2004)/Sigma (2004).strm", h = H('9'), i = 1 } },
            new[] { T(H('f'), "Rho (2003) 1080p", "Movies", "Rho.2003.mkv"), T(H('9'), "Sigma (2004) 1080p", "Movies", "Sigma.2004.mkv") })))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            Directory.Delete(Path.Combine(f.Media, "movies", "Rho (2003)"), true);
            var before = f.Snapshot();
            var full = await f.Engine.FullSyncAsync(f.Torrents);
            check(full.Gone == 1 && f.Diff(before).Count == 0, "review 3: a folder deleted by hand is not put back by the full list" + Describe(f.Diff(before)));
            await f.Engine.FullSyncAsync(f.Torrents.Where(t => t.Hash != H('f')).ToList());
            var after = await f.Engine.FullSyncAsync(f.Torrents);
            var diff = f.Diff(before);
            check(after.Gone == 1 && diff.Count == 0 && f.Engine.GetManifestEntry(H('f'))?.FolderGoneUtc != null,
                "review 3: ...nor after one partial TorrServer list without it (the folder stays recorded as gone)" + Describe(diff));
            var restarted = f.NewEngine();
            await restarted.FullSyncAsync(f.Torrents);
            check(f.Diff(before).Count == 0, "review 3: ...nor after a restart");
        }

        // P1. The plugin's own purge, then the torrent comes back: its folder is put back where it was.
        using (var f = new LibFixture())
        {
            var hRho = LibFixture.Hash("review3-rho");
            var hSigma = LibFixture.Hash("review3-sigma");
            var rho = LibFixture.Torrent(hRho, "Rho.2003.1080p", "Movies", (1, "Rho.2003.1080p.mkv"));
            var sigma = LibFixture.Torrent(hSigma, "Sigma.2004.1080p", "Movies", (1, "Sigma.2004.1080p.mkv"));
            await f.Engine.SyncTorrentAsync(rho, "Movies", forceCategory: true);
            await f.Engine.SyncTorrentAsync(sigma, "Movies", forceCategory: true);
            var rhoStrm = Path.Combine(f.Media, "movies", "Rho (2003)", "Rho (2003).strm");
            var content = File.ReadAllBytes(rhoStrm);
            foreach (var file in Directory.GetFiles(f.Media, "*.strm", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
            f.ServerList.Add(sigma);
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client);
            var (_, deleted) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, plan.Files.Select(o => o.Path).ToList(), true);
            check(deleted == 1 && !File.Exists(rhoStrm) && f.Engine.GetManifestEntry(hRho)?.PurgedUtc != null, "review 3: a confirmed purge removes the orphan and marks its entry as purged");
            f.ServerList.Add(rho);
            var back = await f.Engine.FullSyncAsync(f.ServerList);
            check(back.Failed == 0 && back.Gone == 0 && File.Exists(rhoStrm) && File.ReadAllBytes(rhoStrm).SequenceEqual(content) && f.Engine.GetManifestEntry(hRho)?.PurgedUtc == null,
                "review 3: a purged torrent that comes back is put back where it was, and the mark goes");
        }

        // P3. Unreadable folders in a category: a system folder (lost+found) is ignored, an unrelated folder does not
        // block new items, a folder with the new item's own title does.
        using (var f = new GoldenFixture(Small(
            new object[] { new { p = "shows/Tau (2005)/Season 01/Tau - S01E01.strm", h = H('7'), i = 1 } },
            new[] { T(H('7'), "Tau (2005) S01", "Shows", "Tau.S01E01.mkv") })))
        {
            var shows = Path.Combine(f.Media, "shows");
            var locked = new[] { Path.Combine(shows, "lost+found"), Path.Combine(shows, "Private Stuff"), Path.Combine(shows, "Phi (2021)") };
            foreach (var dir in locked)
            {
                Directory.CreateDirectory(dir);
                File.SetUnixFileMode(dir, UnixFileMode.None);
            }

            try
            {
                var unreadable = true;
                try { Directory.EnumerateFileSystemEntries(locked[0]).Any(); unreadable = false; } catch (UnauthorizedAccessException) { }

                if (!unreadable)
                {
                    Console.WriteLine("SKIP review 3 unreadable folders: running with permissions that read anything");
                }
                else
                {
                    var report = await f.Engine.FullSyncAsync(f.Torrents);
                    check(report.Failed == 0 && f.Engine.GetManifestAdoptedUtc() != null, "review 3: unreadable folders in a category do not keep the adoption of the library from completing");
                    var upsilon = new TorrTorrent { Hash = H('6'), Title = "Upsilon (2020) S01", Category = "Shows", TorrentSize = 1, FileStats = new() { new() { Id = 1, Path = "Upsilon.S01E01.mkv", Length = 1 } } };
                    var placed = await f.Engine.SyncTorrentAsync(upsilon, "Shows", forceCategory: true, manualIntake: true);
                    check(placed.Success && Directory.Exists(Path.Combine(shows, "Upsilon (2020)")), "review 3: a new show is placed next to an unreadable lost+found and an unrelated unreadable folder " + placed.ErrorMessage);
                    var readable = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
                    var before = Directory.GetFileSystemEntries(f.Media, "*", readable).OrderBy(p => p, StringComparer.Ordinal).ToList();
                    var phi = new TorrTorrent { Hash = H('5'), Title = "Phi (2021) S01", Category = "Shows", TorrentSize = 1, FileStats = new() { new() { Id = 1, Path = "Phi.S01E01.mkv", Length = 1 } } };
                    var refused = await f.Engine.SyncTorrentAsync(phi, "Shows", forceCategory: true, manualIntake: true);
                    var after = Directory.GetFileSystemEntries(f.Media, "*", readable).OrderBy(p => p, StringComparer.Ordinal).ToList();
                    check(!refused.Success && before.SequenceEqual(after) && (f.Engine.GetManifestEntry(H('5'))?.AllFiles().Count() ?? 0) == 0,
                        "review 3: a new show whose own folder is unreadable is not written " + refused.ErrorMessage);
                }
            }
            finally
            {
                foreach (var dir in locked) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }
    // ---- p1-playback's StrmFilesWritten, raised once per committed update; the episode list follows changes by hand
    private static async Task PlaybackHook(Action<bool, string> check)
    {
        static string H(char c) => new(c, 40);
        var e1 = Path.Combine("shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E01.strm");
        var e2 = Path.Combine("shows", "Alpha Show (2020)", "Season 01", "Alpha Show - S01E02.strm");

        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var raised = new List<string>();
            f.Engine.StrmFilesWritten += paths => raised.AddRange(paths);
            await f.Engine.FullSyncAsync(f.Torrents);
            check(raised.Count == 0, "playback hook: a sync that writes nothing raises nothing");

            foreach (var file in f.Torrents.First(t => t.Hash == HA).FileStats!) file.Id = file.Id == 1 ? 2 : 1;
            await f.Engine.FullSyncAsync(f.Torrents);
            var expected = new[] { Path.Combine(f.Media, e1), Path.Combine(f.Media, e2) };
            check(raised.OrderBy(p => p, StringComparer.Ordinal).SequenceEqual(expected), "playback hook: .strm files rewritten for new file numbers are raised, once each " + string.Join("|", raised));

            raised.Clear();
            var rewritten = await f.Engine.RewriteStreamBaseAsync(new[] { Base }, "http://other.test:8090");
            check(rewritten > 0 && raised.Count == 0 && File.ReadAllText(expected[0]).StartsWith("http://other.test:8090/", StringComparison.Ordinal),
                "playback hook: a rewritten stream address raises nothing (the same torrent files)");
        }

        // An update that is taken back raises nothing: the first rewrite succeeds, the second cannot be written.
        using (var f = new GoldenFixture(Write(new
        {
            categories = new[] { new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout = new object[]
            {
                new { p = "shows/Psi (2018)/Season 01/Psi - S01E01.strm", h = H('3'), i = 1 },
                new { p = "shows/Psi (2018)/Season 02/Psi - S02E01.strm", h = H('3'), i = 2 },
            },
            alternateStreams = new Dictionary<string, object>(),
            torrents = new[] { T(H('3'), "Psi (2018) S01-S02", "Shows", "Psi.S01E01.mkv", "Psi.S02E01.mkv") }
        })))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var raised = new List<string>();
            f.Engine.StrmFilesWritten += paths => raised.AddRange(paths);
            var before = f.Snapshot();
            // Swapped numbers: file 1 (written first) is the S02 episode now, file 2 the S01 one, whose folder is locked.
            foreach (var file in f.Torrents[0].FileStats!) file.Id = file.Id == 1 ? 2 : 1;
            var locked = Path.Combine(f.Media, "shows", "Psi (2018)", "Season 01");
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                var report = await f.Engine.FullSyncAsync(f.Torrents);
                var diff = f.Diff(before);
                check(report.Failed == 1 && raised.Count == 0 && diff.Count == 0, "playback hook: an update that is taken back raises nothing" + Describe(diff));
            }
            finally
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // A stand-in written before the file list is known raises nothing; the real file does once the list is known.
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var raised = new List<string>();
            f.Engine.StrmFilesWritten += paths => raised.AddRange(paths);
            var omega = new TorrTorrent { Hash = H('4'), Title = "Omega Movie (2021) 1080p", Category = "Movies", TorrentSize = 1, FileStats = new() };
            var stub = await f.Engine.SyncTorrentAsync(omega, "Movies", forceCategory: true, manualIntake: true);
            check(stub.Success && stub.CreatedStrmFiles.Count == 1 && raised.Count == 0, "playback hook: a stand-in written before the file list is known raises nothing");
            omega.FileStats = new() { new() { Id = 3, Path = "Omega.Movie.2021.1080p.mkv", Length = 1 } };
            var real = await f.Engine.SyncTorrentAsync(omega, "Movies", forceCategory: true, manualIntake: true);
            check(real.Success && raised.Count == 1 && File.ReadAllText(raised[0]).Contains("index=3&", StringComparison.Ordinal),
                "playback hook: ...and the real file is raised once the list is known " + string.Join("|", raised));
        }

        // The episode list of a series folder: answered from the index, but files deleted or added by hand count.
        using (var f = new GoldenFixture(Library()))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var dir = Path.Combine(f.Media, "shows", "Alpha Show (2020)");
            File.Delete(Path.Combine(f.Media, e2));
            var list = f.Engine.ListSeriesEpisodes(dir);
            check(list.Count == 1 && list[0].Path == Path.Combine(f.Media, e1) && list[0].Hash == HA, "series episodes: a .strm deleted by hand is not listed");
            File.WriteAllText(Path.Combine(dir, "Season 01", "Alpha Show - S01E03.strm"), $"{Base}/stream?link={HA}&index=3&play\n");
            list = f.Engine.ListSeriesEpisodes(dir);
            check(list.Count == 2 && list.Any(x => x.Season == 1 && x.Episode == 3 && x.Hash == HA), "series episodes: a .strm added by hand is listed");
        }
    }
    // ---- final review of the branch: what the index sees, routing without ids, the merge
    private static async Task FinalReview(Action<bool, string> check)
    {
        static string H(char c) => new(c, 40);
        static string Small(IEnumerable<object> layout, IEnumerable<object> torrents) => Write(new
        {
            categories = new[] { new { name = "Movies", folder = "movies", type = "movie" }, new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout = layout.ToList(),
            alternateStreams = new Dictionary<string, object>(),
            torrents = torrents.ToList()
        });

        // H1. A title that starts with '#', '@' or '$' is an item folder like any other; only system folders by name are skipped.
        check(!LibraryIndex.IsSystemFolder("#Alive (2020)") && !LibraryIndex.IsSystemFolder("@Home (2001)") && !LibraryIndex.IsSystemFolder("$5 a Day (2008)") &&
              new[] { "lost+found", "System Volume Information", "$RECYCLE.BIN", "@eaDir", "@Recycle", "@Recently-Snapshot", "#recycle", "#snapshot", ".Trash-1000", ".snapshot", ".snapshots", ".hidden" }.All(LibraryIndex.IsSystemFolder),
            "final review: system folders are known by name, titles starting with '#', '@' or '$' are not system folders");
        using (var f = new GoldenFixture(Small(
            new object[]
            {
                new { p = "movies/#Phi (2020)/#Phi (2020).strm", h = H('1'), i = 1 },
                new { p = "movies/Chi (2011)/Chi (2011).strm", h = H('1'), i = 1 },
                new { p = "movies/#recycle/Old (1999)/Old (1999).strm", h = H('2'), i = 1 },
                new { p = "movies/@eaDir/Thumb (2000)/Thumb (2000).strm", h = H('3'), i = 1 },
            },
            new[] { T(H('1'), "#Phi (2020) 1080p", "Movies", "Phi.2020.mkv") })))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var index = f.Engine.BuildStrmIndex();
            check(index.TryGetValue(H('1'), out var phi) && phi.Any(p => p.Contains("#Phi (2020)", StringComparison.Ordinal)) && !index.ContainsKey(H('2')) && !index.ContainsKey(H('3')),
                "final review: the index sees an item folder named '#Phi (2020)' and skips #recycle and @eaDir");
            File.Delete(Path.Combine(f.Media, "movies", "Chi (2011)", "Chi (2011).strm"));
            check(f.Engine.IsTorrentReferenced(H('1')), "final review: a torrent played only from '#Phi (2020)' is still referenced (TorrServer keeps it)");
        }

        // R1. Routing a release into a series folder by its title alone: only with a year within the years Jellyfin knows
        // for that series, never without a year, and only inside the category the release goes to.
        foreach (var withJellyfin in new[] { true, false })
        {
            using var f = new GoldenFixture(Small(
                new object[] { new { p = "shows/Omega Office (2005)/Season 01/Omega Office - S01E01.strm", h = H('2'), i = 1 }, new { p = "shows/Omega Office (2005)/tvshow.nfo" } },
                new[] { T(H('2'), "Omega Office (2005) S01", "Shows", "Omega.Office.S01E01.mkv") }));
            if (withJellyfin)
            {
                f.JellyfinItems.Add(new MediaBrowser.Controller.Entities.TV.Series
                {
                    Name = "Omega Office", Path = Path.Combine(f.Media, "shows", "Omega Office (2005)"), ProductionYear = 2005,
                    EndDate = new DateTime(2013, 5, 16, 0, 0, 0, DateTimeKind.Utc)
                });
            }

            await f.Engine.FullSyncAsync(f.Torrents);
            var series = Path.Combine(f.Media, "shows", "Omega Office (2005)");
            string? Routed(char h, string title)
            {
                var t = new TorrTorrent { Hash = H(h), Title = title, Category = "Shows", TorrentSize = 1, FileStats = new() { new() { Id = 1, Path = "Omega.Office.S03E01.mkv", Length = 1 } } };
                var r = f.Engine.SyncTorrentAsync(t, "Shows", forceCategory: true, manualIntake: true).GetAwaiter().GetResult();
                return r.Success && f.Engine.GetManifestEntry(H(h)) is { IsSeries: true } e ? e.Dir : null;
            }

            check(Routed('3', "Omega Office S03 1080p WEB") == null, $"final review: a release without ids and without a year gets a folder of its own (Jellyfin data: {withJellyfin})");
            check(Routed('4', "Omega Office (2001) S03 1080p") == null, $"final review: a year before the series started is another series (Jellyfin data: {withJellyfin})");
            check(Routed('5', "Omega Office (2014) S03 1080p") == null, $"final review: a year after the series ended is another series (Jellyfin data: {withJellyfin})");
            check(withJellyfin ? Routed('6', "Omega Office (2007) S03 1080p") == series : Routed('6', "Omega Office (2007) S03 1080p") == null,
                withJellyfin ? "final review: a year within the series' years joins its folder" : "final review: without Jellyfin's years a title is never enough");
        }

        // R1. The same series (by id) in another category's folder: a release added to this category stays here.
        using (var f = new GoldenFixture(Write(new
        {
            categories = new[] { new { name = "Shows", folder = "shows", type = "show" }, new { name = "Anime", folder = "anime", type = "show" } },
            streamBase = Base,
            layout = new object[] { new { p = "anime/Iota (2015)/Season 01/Iota - S01E01.strm", h = H('7'), i = 1 }, new { p = "anime/Iota (2015)/tvshow.nfo" } },
            alternateStreams = new Dictionary<string, object>(),
            torrents = new[] { T(H('7'), "Iota (2015) S01", "Anime", "Iota.S01E01.mkv") }
        })))
        {
            File.WriteAllText(Path.Combine(f.Media, "anime", "Iota (2015)", "tvshow.nfo"), "<tvshow><title>Iota</title><uniqueid type=\"tmdb\">5151</uniqueid></tvshow>");
            await f.Engine.FullSyncAsync(f.Torrents);
            var t = new TorrTorrent { Hash = H('9'), Title = "Iota (2015) S02", Category = "Shows", TorrentSize = 1, FileStats = new() { new() { Id = 1, Path = "Iota.S02E01.mkv", Length = 1 } } };
            var r = await f.Engine.SyncTorrentAsync(t, "Shows", tmdbId: 5151, forceCategory: true, manualIntake: true);
            check(r.Success && f.Engine.GetManifestEntry(H('9')) is { IsSeries: false } e && e.Dir.StartsWith(Path.Combine(f.Media, "shows"), StringComparison.Ordinal),
                "final review: a release is routed only into series folders of the category it goes to");
        }

        // M-B. A merge never writes over another file of the same torrent; the same file already in the target is only
        // a copy to drop. The dry run says which.
        using (var f = new GoldenFixture(Small(
            new object[]
            {
                new { p = "shows/Psi (2010)/Season 01/Psi - S01E01.strm", h = H('6'), i = 1 },
                new { p = "shows/Psi (2010)/Season 01/Psi - S01E03.strm", h = H('6'), i = 7 },
                new { p = "shows/Psi (2010)/tvshow.nfo" },
                new { p = "shows/Psi Dup/tvshow.nfo" },
                new { p = "shows/Psi Dup/Season 01/Psi S01E01.strm", h = H('6'), i = 5 },
                new { p = "shows/Psi Dup/Season 01/Psi S01E02.strm", h = H('8'), i = 2 },
                new { p = "shows/Psi Dup/Season 01/Psi S01E03.strm", h = H('6'), i = 7 },
            },
            new[]
            {
                T(H('6'), "Psi (2010) S01 1080p+720p", "Shows", "1080p/Psi.S01E01.mkv", "x2", "x3", "x4", "720p/Psi.S01E01.mkv", "x6", "Psi.S01E03.mkv"),
                T(H('8'), "Psi (2010) S01E02", "Shows", "x1", "Psi.S01E02.mkv"),
            })))
        {
            foreach (var dir in new[] { "Psi (2010)", "Psi Dup" })
            {
                File.WriteAllText(Path.Combine(f.Media, "shows", dir, "tvshow.nfo"), "<tvshow><title>Psi</title><uniqueid type=\"tmdb\">4242</uniqueid></tvshow>");
            }

            await f.Engine.FullSyncAsync(f.Torrents);
            var target = Path.Combine(f.Media, "shows", "Psi (2010)");
            var s01 = Path.Combine(target, "Season 01");
            var e1 = File.ReadAllBytes(Path.Combine(s01, "Psi - S01E01.strm"));
            var e3 = File.ReadAllBytes(Path.Combine(s01, "Psi - S01E03.strm"));
            var plan = f.Engine.PlanSeriesMerge(target, new[] { Path.Combine(f.Media, "shows", "Psi Dup") });
            var other = plan.Moves.SingleOrDefault(m => m.From.EndsWith("Psi S01E01.strm", StringComparison.Ordinal));
            var same = plan.Moves.SingleOrDefault(m => m.From.EndsWith("Psi S01E03.strm", StringComparison.Ordinal));
            check(plan.Refused == null && other != null && other.SecondVersion && !other.SameFile && other.To == Path.Combine(s01, "Psi - S01E01 [66666666].strm") &&
                  same != null && same.SameFile && !same.SecondVersion && same.To == Path.Combine(s01, "Psi - S01E03.strm"),
                "final review: the dry run puts another file of the same torrent next to the episode, and marks the same file as a copy to drop " + plan.Refused);
            var done = await f.Engine.MergeSeriesAsync(target, plan.Sources, plan.Token);
            check(done.Refused == null && File.ReadAllBytes(Path.Combine(s01, "Psi - S01E01.strm")).SequenceEqual(e1) && File.ReadAllBytes(Path.Combine(s01, "Psi - S01E03.strm")).SequenceEqual(e3) &&
                  File.ReadAllText(Path.Combine(s01, "Psi - S01E01 [66666666].strm")).Contains("index=5&", StringComparison.Ordinal) && !Directory.Exists(Path.Combine(f.Media, "shows", "Psi Dup")),
                "final review: the merge keeps the target's own files of that torrent as they were " + done.Refused);
        }
        // M-C. The dry run lists the metadata and the folders the merge deletes, and the merge deletes exactly those; a
        // file added after the dry run changes the token.
        using (var f = new GoldenFixture(Small(
            new object[]
            {
                new { p = "shows/Rho (2010)/Season 01/Rho - S01E01.strm", h = H('a'), i = 1 },
                new { p = "shows/Rho (2010)/tvshow.nfo" },
                new { p = "shows/Rho Dup/tvshow.nfo" },
                new { p = "shows/Rho Dup/poster.jpg" },
                new { p = "shows/Rho Dup/Season 01/season.nfo" },
                new { p = "shows/Rho Dup/Season 01/Rho S01E02.strm", h = H('b'), i = 1 },
                new { p = "shows/Rho Dup/Season 01/Rho S01E02.nfo" },
            },
            new[] { T(H('a'), "Rho (2010) S01E01", "Shows", "Rho.S01E01.mkv"), T(H('b'), "Rho (2010) S01E02", "Shows", "Rho.S01E02.mkv") })))
        {
            foreach (var dir in new[] { "Rho (2010)", "Rho Dup" })
            {
                File.WriteAllText(Path.Combine(f.Media, "shows", dir, "tvshow.nfo"), "<tvshow><title>Rho</title><uniqueid type=\"tmdb\">6161</uniqueid></tvshow>");
            }

            await f.Engine.FullSyncAsync(f.Torrents);
            var target = Path.Combine(f.Media, "shows", "Rho (2010)");
            var dup = Path.Combine(f.Media, "shows", "Rho Dup");
            var plan = f.Engine.PlanSeriesMerge(target, new[] { dup });
            var expectedDeleted = new[] { Path.Combine(dup, "Season 01", "season.nfo"), Path.Combine(dup, "poster.jpg"), Path.Combine(dup, "tvshow.nfo") };
            check(plan.Refused == null && plan.Deleted.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(expectedDeleted.OrderBy(x => x, StringComparer.Ordinal)) &&
                  plan.DeletedFolders.SequenceEqual(new[] { Path.Combine(dup, "Season 01"), dup }) && plan.Moves.Single().Sidecar,
                "final review: the dry run lists the metadata and the folders the merge deletes " + string.Join("|", plan.Deleted.Concat(plan.DeletedFolders)));

            File.WriteAllText(Path.Combine(dup, "fanart.jpg"), "x");
            var stale = await f.Engine.MergeSeriesAsync(target, plan.Sources, plan.Token);
            check(stale.Refused != null && File.Exists(Path.Combine(dup, "fanart.jpg")), "final review: a file added after the dry run is not deleted with the old token");
            File.Delete(Path.Combine(dup, "fanart.jpg"));

            var before = f.Snapshot();
            var done = await f.Engine.MergeSeriesAsync(target, plan.Sources, plan.Token);
            var diff = f.Diff(before);
            var deleted = diff.Where(d => d.StartsWith("deleted ", StringComparison.Ordinal)).Select(d => Path.Combine(f.Media, d["deleted ".Length..])).OrderBy(x => x, StringComparer.Ordinal);
            var expectedGone = expectedDeleted.Concat(new[] { plan.Moves[0].From, Path.ChangeExtension(plan.Moves[0].From, ".nfo") }).OrderBy(x => x, StringComparer.Ordinal);
            check(done.Refused == null && deleted.SequenceEqual(expectedGone) && !Directory.Exists(dup) &&
                  File.Exists(Path.Combine(target, "Season 01", "Rho - S01E02.strm")) && File.Exists(Path.Combine(target, "Season 01", "Rho - S01E02.nfo")),
                "final review: the merge deletes exactly what the dry run listed " + Describe(diff));
        }

        // A merge that fails halfway (a target season folder that cannot be written) is taken back entirely.
        using (var f = new GoldenFixture(Small(
            new object[]
            {
                new { p = "shows/Kappa2 (2010)/Season 01/Kappa2 - S01E01.strm", h = H('a'), i = 1 },
                new { p = "shows/Kappa2 (2010)/Season 02/Kappa2 - S02E01.strm", h = H('a'), i = 3 },
                new { p = "shows/Kappa2 Dup/Season 01/K S01E02.strm", h = H('b'), i = 2 },
                new { p = "shows/Kappa2 Dup/Season 02/K S02E02.strm", h = H('b'), i = 4 },
            },
            new[] { T(H('a'), "Kappa2 (2010) S01-S02", "Shows", "x1", "x2", "S02E01.mkv"), T(H('b'), "Kappa2 (2010) extra", "Shows", "x1", "S01E02.mkv", "x3", "S02E02.mkv") })))
        {
            foreach (var dir in new[] { "Kappa2 (2010)", "Kappa2 Dup" })
            {
                File.WriteAllText(Path.Combine(f.Media, "shows", dir, "tvshow.nfo"), "<tvshow><title>Kappa2</title><uniqueid type=\"tmdb\">6262</uniqueid></tvshow>");
            }

            await f.Engine.FullSyncAsync(f.Torrents);
            var target = Path.Combine(f.Media, "shows", "Kappa2 (2010)");
            var plan = f.Engine.PlanSeriesMerge(target, new[] { Path.Combine(f.Media, "shows", "Kappa2 Dup") });
            var before = f.Snapshot();
            var s2 = Path.Combine(target, "Season 02");
            File.SetUnixFileMode(s2, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                var done = await f.Engine.MergeSeriesAsync(target, plan.Sources, plan.Token);
                var journal = Path.Combine(f.Root, "data", "torr2jelly", "journal");
                check(plan.Refused == null && done.Refused != null && f.Diff(before).Count == 0 && (!Directory.Exists(journal) || !Directory.EnumerateFiles(journal).Any()),
                    "final review: a merge that fails halfway is taken back entirely " + Describe(f.Diff(before)));
            }
            finally
            {
                File.SetUnixFileMode(s2, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // A merge only of folders that share an id, directly or through another folder of the merge.
        using (var f = new GoldenFixture(Small(
            new object[]
            {
                new { p = "shows/Sigma (2011)/Season 01/Sigma - S01E01.strm", h = H('c'), i = 1 },
                new { p = "shows/Sigma B/Season 01/Sigma - S01E02.strm", h = H('d'), i = 1 },
                new { p = "shows/Sigma C/Season 01/Sigma - S01E03.strm", h = H('e'), i = 1 },
                new { p = "shows/Sigma D/Season 01/Sigma - S01E04.strm", h = H('f'), i = 1 },
                new { p = "shows/Sigma E/Season 01/Sigma - S01E05.strm", h = H('0'), i = 1 },
            },
            new[]
            {
                T(H('c'), "Sigma (2011) S01E01", "Shows", "Sigma.S01E01.mkv"), T(H('d'), "Sigma (2011) S01E02", "Shows", "Sigma.S01E02.mkv"),
                T(H('e'), "Sigma (2011) S01E03", "Shows", "Sigma.S01E03.mkv"), T(H('f'), "Sigma (2011) S01E04", "Shows", "Sigma.S01E04.mkv"),
                T(H('0'), "Sigma (2011) S01E05", "Shows", "Sigma.S01E05.mkv"),
            })))
        {
            void Ids(string dir, string ids) => File.WriteAllText(Path.Combine(f.Media, "shows", dir, "tvshow.nfo"), "<tvshow><title>Sigma</title>" + ids + "</tvshow>");
            Ids("Sigma (2011)", "<uniqueid type=\"tmdb\">71</uniqueid>");
            Ids("Sigma B", "<uniqueid type=\"tmdb\">71</uniqueid><uniqueid type=\"imdb\">tt7100001</uniqueid>");
            Ids("Sigma C", "<uniqueid type=\"imdb\">tt7100001</uniqueid>");
            Ids("Sigma D", "<uniqueid type=\"tmdb\">72</uniqueid>");
            await f.Engine.FullSyncAsync(f.Torrents);
            string S(string dir) => Path.Combine(f.Media, "shows", dir);
            check(f.Engine.PlanSeriesMerge(S("Sigma (2011)"), new[] { S("Sigma B"), S("Sigma C") }).Refused == null,
                "final review: folders that share ids through another folder of the merge can be merged");
            var other = f.Engine.PlanSeriesMerge(S("Sigma (2011)"), new[] { S("Sigma B"), S("Sigma D") });
            var none = f.Engine.PlanSeriesMerge(S("Sigma (2011)"), new[] { S("Sigma E") });
            check(other.Refused != null && other.Refused.Contains("Sigma D", StringComparison.Ordinal) && none.Refused != null && none.Refused.Contains("Sigma E", StringComparison.Ordinal),
                "final review: a folder with other ids, or with none, is refused by the dry run");
        }
    }
    // ---- M-A: the watched state of the episodes a merge moves goes to their new items (Jellyfin alone keeps it only
    // when the series' TVDB or IMDb id is there and the same, and not on 10.11)
    private static async Task CarryWatched(Action<bool, string> check)
    {
        static string H(char c) => new(c, 40);
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var alice = new Jellyfin.Data.Entities.User("alice", "default", "default");
        var bob = new Jellyfin.Data.Entities.User("bob", "default", "default");
        var carol = new Jellyfin.Data.Entities.User("carol", "default", "default");
        var data = new Dictionary<(string User, Guid Item), UserItemData>();
        var saved = new List<string>();
        var items = new Dictionary<string, BaseItem>(StringComparer.Ordinal);
        UserItemData Data(string user, Guid item) => data.TryGetValue((user, item), out var d) ? d : data[(user, item)] = new UserItemData { Key = item.ToString("N") };
        var userData = DispatchProxy.Create<IUserDataManager, Proxy>();
        ((Proxy)(object)userData).Handler = (m, a) => m.Name switch
        {
            "GetUserData" when a![0] is Jellyfin.Data.Entities.User u && a[1] is BaseItem i => Data(u.Username, i.Id),
            "SaveUserData" when a![0] is Jellyfin.Data.Entities.User u && a[2] is UserItemData => Saved(saved, u.Username),
            _ => null
        };
        var users = DispatchProxy.Create<IUserManager, Proxy>();
        ((Proxy)(object)users).Handler = (m, _) => m.Name == "get_Users" ? new List<Jellyfin.Data.Entities.User> { alice, bob, carol } : null;
        var library = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)library).Handler = (m, a) => m.Name switch
        {
            "FindByPath" when a![0] is string p => items.TryGetValue(p, out var i) ? i : null,
            "GetItemById" when !m.IsGenericMethod && a![0] is Guid g => items.Values.FirstOrDefault(i => i.Id == g),
            _ => null
        };

        var dir = Path.Combine(Scratch, "carry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var state = Path.Combine(dir, "watched-guard.json");
        var oldEp = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Dup", "Season 01", "S01E03.strm") };
        var newEp = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Show (2020)", "Season 01", "Show - S01E03.strm") };
        items[oldEp.Path] = oldEp;
        Data("alice", oldEp.Id).Played = true;
        Data("alice", oldEp.Id).PlayCount = 2;
        Data("alice", oldEp.Id).LastPlayedDate = now.AddDays(-3);
        Data("bob", oldEp.Id).PlaybackPositionTicks = 6_000_000_000;
        Data("carol", oldEp.Id).Played = true;
        Data("carol", newEp.Id).IsFavorite = true; // carol already has something of her own on the new item

        var guard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = state, Clock = () => now };
        check(guard.CarryOver(new[] { (oldEp.Path, newEp.Path) }) == 1 && File.Exists(Path.Combine(dir, "watched-carry.json")) && !File.Exists(state),
            "carry: the watched state of a file that moves is remembered, in a file of its own (never in the list of files the plugin added)");

        // Jellyfin restarts in between; then it creates the item at the new path.
        items.Remove(oldEp.Path);
        items[newEp.Path] = newEp;
        var restarted = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = state, Clock = () => now };
        restarted.Load();
        restarted.Enqueue(newEp);
        restarted.Process();
        check(saved.Count == 0, "carry: nothing is given before Jellyfin has attached its own user data to the new item");
        now = now.AddSeconds(61);
        restarted.Process();
        var a = Data("alice", newEp.Id);
        var c = Data("carol", newEp.Id);
        check(saved.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "alice", "bob" }) && a.Played && a.PlayCount == 2 && a.LastPlayedDate == now.AddSeconds(-61).AddDays(-3) &&
              Data("bob", newEp.Id).PlaybackPositionTicks == 6_000_000_000 && !c.Played && c.IsFavorite,
            "carry: the new item gets what each user had on the old one; a user with something of her own on it keeps hers");
        now = now.AddMinutes(10);
        restarted.Process();
        check(saved.Count == 2 && !File.Exists(Path.Combine(dir, "watched-carry.json")), "carry: after the second look it is done, nothing given twice");

        // The new path is already an item (the same file was in the target): it gets the old item's state the same way.
        var oldMovie = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Dup", "Season 01", "S01E04.strm") };
        var there = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Show (2020)", "Season 01", "Show - S01E04.strm") };
        items[oldMovie.Path] = oldMovie;
        items[there.Path] = there;
        Data("alice", oldMovie.Id).Played = true;
        check(restarted.CarryOver(new[] { (oldMovie.Path, there.Path) }) == 1, "carry: a file moving onto an item that is already there is remembered too");
        now = now.AddSeconds(61);
        restarted.Process();
        check(Data("alice", there.Id).Played, "carry: ...and that item gets the state at the first look");

        // The engine: a merge hands its moves to the guard; the dry run says what Jellyfin alone would lose.
        using var f = new GoldenFixture(Write(new
        {
            categories = new[] { new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout = new object[]
            {
                new { p = "shows/Tau (2015)/Season 01/Tau - S01E01.strm", h = H('1'), i = 1 },
                new { p = "shows/Tau Dup/Season 01/Tau S01E02.strm", h = H('2'), i = 1 },
                new { p = "shows/Ups (2016)/Season 01/Ups - S01E01.strm", h = H('3'), i = 1 },
                new { p = "shows/Ups Dup/Season 01/Ups S01E02.strm", h = H('4'), i = 1 },
            },
            alternateStreams = new Dictionary<string, object>(),
            torrents = new[] { T(H('1'), "Tau (2015) S01E01", "Shows", "Tau.S01E01.mkv"), T(H('2'), "Tau (2015) S01E02", "Shows", "Tau.S01E02.mkv"), T(H('3'), "Ups (2016) S01E01", "Shows", "Ups.S01E01.mkv"), T(H('4'), "Ups (2016) S01E02", "Shows", "Ups.S01E02.mkv") }
        }));
        void Nfo(string folder, string ids) => File.WriteAllText(Path.Combine(f.Media, "shows", folder, "tvshow.nfo"), "<tvshow><title>x</title>" + ids + "</tvshow>");
        Nfo("Tau (2015)", "<uniqueid type=\"tmdb\">8181</uniqueid>");
        Nfo("Tau Dup", "<uniqueid type=\"tmdb\">8181</uniqueid>");
        Nfo("Ups (2016)", "<uniqueid type=\"tmdb\">8282</uniqueid><uniqueid type=\"tvdb\">11</uniqueid>");
        Nfo("Ups Dup", "<uniqueid type=\"tmdb\">8282</uniqueid><uniqueid type=\"tvdb\">12</uniqueid>");
        var guarded = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = Path.Combine(dir, "engine", "watched-guard.json"), Clock = () => now };
        var engine = f.NewEngine(guarded);
        await engine.FullSyncAsync(f.Torrents);
        string S(string folder) => Path.Combine(f.Media, "shows", folder);
        var tau = engine.PlanSeriesMerge(S("Tau (2015)"), new[] { S("Tau Dup") });
        var ups = engine.PlanSeriesMerge(S("Ups (2016)"), new[] { S("Ups Dup") });
        check(tau.Warnings.Contains(SeriesMergePlan.WarningNoLastingId) && !tau.Warnings.Contains(SeriesMergePlan.WarningIdsDiffer) &&
              ups.Warnings.Contains(SeriesMergePlan.WarningIdsDiffer) && !ups.Warnings.Contains(SeriesMergePlan.WarningNoLastingId),
            "carry: the dry run warns when a folder has no TVDB or IMDb id, and when the folders' ids differ");

        var moved = new Episode { Id = Guid.NewGuid(), Path = tau.Moves.Single().From };
        items[moved.Path] = moved;
        Data("alice", moved.Id).Played = true;
        var merged = await engine.MergeSeriesAsync(S("Tau (2015)"), tau.Sources, tau.Token);
        var arrived = new Episode { Id = Guid.NewGuid(), Path = tau.Moves.Single().To };
        items.Remove(moved.Path);
        items[arrived.Path] = arrived;
        guarded.Enqueue(arrived);
        now = now.AddSeconds(61);
        guarded.Process();
        check(merged.Refused == null && Data("alice", arrived.Id).Played, "carry: a merge gives the moved episode's new item the watched state it had");

        // A file the plugin adds of its own at a path that waits for carried data is another file: it gets nothing
        // (the reviewer's probe: two hours after a merge, the auto-episode check puts another torrent's S01E03 there).
        var probeOld = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Probe Dup", "Season 01", "S01E03.strm") };
        var probeTo = Path.Combine(dir, "Probe (2020)", "Season 01", "Probe - S01E03.strm");
        items[probeOld.Path] = probeOld;
        Data("alice", probeOld.Id).Played = true;
        guarded.CarryOver(new[] { (probeOld.Path, probeTo) });
        now = now.AddHours(2);
        var otherTorrent = new Episode { Id = Guid.NewGuid(), Path = probeTo };
        items[probeTo] = otherTorrent;
        guarded.MarkFresh(new[] { probeTo });
        guarded.Enqueue(otherTorrent);
        now = now.AddSeconds(61);
        guarded.Process();
        now = now.AddMinutes(10);
        guarded.Process();
        check(!Data("alice", otherTorrent.Id).Played, "carry: a file the plugin adds of its own at a remembered path gets nothing carried");

        // ...also when that file was registered before the move was remembered.
        var earlyOld = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Early Dup", "S01E05.strm") };
        var earlyTo = Path.Combine(dir, "Early (2020)", "Early - S01E05.strm");
        items[earlyOld.Path] = earlyOld;
        Data("alice", earlyOld.Id).Played = true;
        var batch = guarded.ReadForMove(new[] { (earlyOld.Path, earlyTo) });
        guarded.MarkFresh(new[] { earlyTo });
        guarded.Remember(batch);
        var early = new Episode { Id = Guid.NewGuid(), Path = earlyTo };
        items[earlyTo] = early;
        guarded.Enqueue(early);
        now = now.AddSeconds(61);
        guarded.Process();
        check(batch.Count == 1 && !Data("alice", early.Id).Played, "carry: a path the plugin has just added a file to of its own is not remembered");

        // Jellyfin creates the item while the plugin is not running: after the restart the first check finds it.
        var downOld = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Down Dup", "S01E06.strm") };
        var downTo = Path.Combine(dir, "Down (2020)", "Down - S01E06.strm");
        items[downOld.Path] = downOld;
        Data("bob", downOld.Id).PlaybackPositionTicks = 4_000_000_000;
        var before = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = Path.Combine(dir, "down", "watched-guard.json"), Clock = () => now };
        before.CarryOver(new[] { (downOld.Path, downTo) });
        items.Remove(downOld.Path);
        var down = new Episode { Id = Guid.NewGuid(), Path = downTo };
        items[downTo] = down; // created while the plugin was not running: no ItemAdded for it
        var after = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = Path.Combine(dir, "down", "watched-guard.json"), Clock = () => now };
        after.Load();
        after.Process();
        now = now.AddSeconds(61);
        after.Process();
        check(Data("bob", down.Id).PlaybackPositionTicks == 4_000_000_000, "carry: an item Jellyfin created while the plugin was not running is found after the restart");

        // A merge that is taken back remembers nothing.
        using var failing = new GoldenFixture(Write(new
        {
            categories = new[] { new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout = new object[]
            {
                new { p = "shows/Phi (2017)/Season 01/Phi - S01E01.strm", h = H('5'), i = 1 },
                new { p = "shows/Phi Dup/Season 01/Phi S01E02.strm", h = H('6'), i = 1 },
            },
            alternateStreams = new Dictionary<string, object>(),
            torrents = new[] { T(H('5'), "Phi (2017) S01E01", "Shows", "Phi.S01E01.mkv"), T(H('6'), "Phi (2017) S01E02", "Shows", "Phi.S01E02.mkv") }
        }));
        foreach (var folder in new[] { "Phi (2017)", "Phi Dup" })
        {
            File.WriteAllText(Path.Combine(failing.Media, "shows", folder, "tvshow.nfo"), "<tvshow><title>Phi</title><uniqueid type=\"tmdb\">8383</uniqueid></tvshow>");
        }

        var failState = Path.Combine(dir, "failing", "watched-guard.json");
        var failGuard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = failState, Clock = () => now };
        var failEngine = failing.NewEngine(failGuard);
        await failEngine.FullSyncAsync(failing.Torrents);
        var phiTarget = Path.Combine(failing.Media, "shows", "Phi (2017)");
        var phiPlan = failEngine.PlanSeriesMerge(phiTarget, new[] { Path.Combine(failing.Media, "shows", "Phi Dup") });
        var phiOld = new Episode { Id = Guid.NewGuid(), Path = phiPlan.Moves.Single().From };
        items[phiOld.Path] = phiOld;
        Data("alice", phiOld.Id).Played = true;
        var s01 = Path.Combine(phiTarget, "Season 01");
        File.SetUnixFileMode(s01, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        SeriesMergePlan phiDone;
        try
        {
            phiDone = await failEngine.MergeSeriesAsync(phiTarget, phiPlan.Sources, phiPlan.Token);
        }
        finally
        {
            File.SetUnixFileMode(s01, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var later = new Episode { Id = Guid.NewGuid(), Path = phiPlan.Moves.Single().To };
        items[later.Path] = later;
        failGuard.Enqueue(later);
        now = now.AddSeconds(61);
        failGuard.Process();
        check(phiDone.Refused != null && !File.Exists(Path.Combine(dir, "failing", "watched-carry.json")) && !Data("alice", later.Id).Played,
            "carry: a merge that is taken back remembers nothing");

        // "Change category" (relayout) moves a torrent's files too: their new items get what the old ones had.
        using var moving = new GoldenFixture(Write(new
        {
            categories = new[] { new { name = "Movies", folder = "movies", type = "movie" }, new { name = "Kids", folder = "kids", type = "movie" } },
            streamBase = Base,
            layout = new object[] { new { p = "movies/Gamma (2010)/Gamma (2010).strm", h = H('7'), i = 1 } },
            alternateStreams = new Dictionary<string, object>(),
            torrents = new[] { T(H('7'), "Gamma (2010) 1080p", "Movies", "Gamma.2010.1080p.mkv") }
        }));
        var moveState = Path.Combine(dir, "relayout", "watched-guard.json");
        var moveGuard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = moveState, Clock = () => now };
        var moveEngine = moving.NewEngine(moveGuard);
        await moveEngine.FullSyncAsync(moving.Torrents);
        var oldFilm = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = Path.Combine(moving.Media, "movies", "Gamma (2010)", "Gamma (2010).strm") };
        items[oldFilm.Path] = oldFilm;
        Data("alice", oldFilm.Id).Played = true;
        Data("bob", oldFilm.Id).IsFavorite = true;

        var same = await moveEngine.SyncTorrentAsync(moving.Torrents[0], "Movies", customTitle: "Gamma (2010)", forceCategory: true, manualIntake: true, relayout: true);
        check(same.Success && !File.Exists(Path.Combine(dir, "relayout", "watched-carry.json")), "carry: a relayout that lands where the files were remembers nothing");

        var relaid = await moveEngine.SyncTorrentAsync(moving.Torrents[0], "Kids", forceCategory: true, manualIntake: true, relayout: true);
        var newFilmPath = moveEngine.GetManifestEntry(H('7'))!.AllFiles().Single();
        var newFilm = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = newFilmPath };
        items.Remove(oldFilm.Path);
        items[newFilmPath] = newFilm;
        moveGuard.Enqueue(newFilm);
        now = now.AddSeconds(61);
        moveGuard.Process();
        check(relaid.Success && newFilmPath.StartsWith(Path.Combine(moving.Media, "kids"), StringComparison.Ordinal) && Data("alice", newFilm.Id).Played && Data("bob", newFilm.Id).IsFavorite,
            "carry: a torrent moved to another category gives its new items the watched state they had");

        // An episode that moves onto a placeholder's name keeps the placeholder's item: the placeholder's state (a series
        // marked watched as a whole) is not the user's viewing, the moved episode's state replaces it, empty included, once.
        var phPath = Path.Combine(dir, "Ph (2020)", "Season 01", "Ph - S01E01.strm");
        var phItem = new Episode { Id = Guid.NewGuid(), Path = phPath };
        var realOld = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(dir, "Ph Dup", "Season 01", "Ph S01E01.strm") };
        items[phPath] = phItem;
        items[realOld.Path] = realOld;
        Data("alice", phItem.Id).Played = true;          // inherited from the placeholder series marked watched
        Data("bob", phItem.Id).Played = true;
        Data("bob", realOld.Id).PlaybackPositionTicks = 3_000_000_000;
        var phGuard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = Path.Combine(dir, "ph", "watched-guard.json"), Clock = () => now };
        var phBatch = phGuard.ReadForMove(new[] { (realOld.Path, phPath) }, new[] { phPath });
        phGuard.Remember(phBatch);
        items.Remove(realOld.Path);
        now = now.AddSeconds(61);
        phGuard.Process();
        check(phBatch.Count == 1 && !Data("alice", phItem.Id).Played && !Data("bob", phItem.Id).Played && Data("bob", phItem.Id).PlaybackPositionTicks == 3_000_000_000,
            "carry: an episode taking a placeholder's name replaces the placeholder's state with its own (cleared where it had none)");
        Data("alice", phItem.Id).Played = true;          // alice watches the real episode after the merge
        now = now.AddMinutes(10);
        phGuard.Process();
        check(Data("alice", phItem.Id).Played, "carry: ...once: a playback after the merge is kept");

        // The merge hands the moves onto placeholder names over as such.
        using var phLib = new GoldenFixture(Write(new
        {
            categories = new[] { new { name = "Shows", folder = "shows", type = "show" } },
            streamBase = Base,
            layout = new object[] { new { p = "shows/Chi (2019)/tvshow.nfo" }, new { p = "shows/Chi Dup/tvshow.nfo" }, new { p = "shows/Chi Dup/Season 01/Chi S01E01.strm", h = H('2'), i = 1 } },
            alternateStreams = new Dictionary<string, object>(),
            torrents = new[] { T(H('2'), "Chi (2019) S01E01", "Shows", "Chi.S01E01.mkv") }
        }));
        foreach (var folder in new[] { "Chi (2019)", "Chi Dup" })
        {
            File.WriteAllText(Path.Combine(phLib.Media, "shows", folder, "tvshow.nfo"), "<tvshow><title>Chi</title><uniqueid type=\"tmdb\">8484</uniqueid></tvshow>");
        }

        var chiPlaceholder = Path.Combine(phLib.Media, "shows", "Chi (2019)", "Season 01", "Chi - S01E01.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(chiPlaceholder)!);
        File.WriteAllText(chiPlaceholder, "http://127.0.0.1:8091/t2j-placeholder?imdb=tt0848484&tmdb=8484&kind=tv\n");
        var chiGuard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = Path.Combine(dir, "chi", "watched-guard.json"), Clock = () => now };
        var chiEngine = phLib.NewEngine(chiGuard);
        await chiEngine.FullSyncAsync(phLib.Torrents);
        var chiPlan = chiEngine.PlanSeriesMerge(Path.Combine(phLib.Media, "shows", "Chi (2019)"), new[] { Path.Combine(phLib.Media, "shows", "Chi Dup") });
        var chiItem = new Episode { Id = Guid.NewGuid(), Path = chiPlaceholder };
        var chiOld = new Episode { Id = Guid.NewGuid(), Path = chiPlan.Moves.Single().From };
        items[chiPlaceholder] = chiItem;
        items[chiOld.Path] = chiOld;
        Data("alice", chiItem.Id).Played = true;
        var chiDone = await chiEngine.MergeSeriesAsync(chiPlan.Target, chiPlan.Sources, chiPlan.Token);
        now = now.AddSeconds(61);
        chiGuard.Process();
        check(chiDone.Refused == null && chiPlan.Moves.Single().To == chiPlaceholder && !Data("alice", chiItem.Id).Played,
            "carry: a merge onto a placeholder's name clears the placeholder's state on its item (the moved episode was not watched)");
    }

    private static object? Saved(List<string> saved, string user)
    {
        saved.Add(user);
        return null;
    }
    // ---- "change category" keeps the ids of a movie or series that only its old folder's NFO knew (an adopted library)
    private static async Task RelayoutIds(Action<bool, string> check)
    {
        static string H(char c) => new(c, 40);
        using var f = new GoldenFixture(Write(new
        {
            categories = new[]
            {
                new { name = "Movies", folder = "movies", type = "movie" }, new { name = "Kids", folder = "kids", type = "movie" },
                new { name = "Shows", folder = "shows", type = "show" }, new { name = "Anime", folder = "anime", type = "show" },
            },
            streamBase = Base,
            layout = new object[]
            {
                new { p = "movies/Gamma (2010)/Gamma (2010).strm", h = H('7'), i = 1 },
                new { p = "movies/Gamma (2010)/movie.nfo" },
                new { p = "shows/Omicron (2014)/Season 01/Omicron - S01E01.strm", h = H('8'), i = 1 },
                new { p = "shows/Omicron (2014)/tvshow.nfo" },
            },
            alternateStreams = new Dictionary<string, object>(),
            torrents = new[] { T(H('7'), "Gamma (2010) 1080p", "Movies", "Gamma.2010.1080p.mkv"), T(H('8'), "Omicron (2014) S01", "Shows", "Omicron.S01E01.mkv") }
        }));
        File.WriteAllText(Path.Combine(f.Media, "movies", "Gamma (2010)", "movie.nfo"),
            "<movie><title>Gamma</title><year>2010</year><uniqueid type=\"tmdb\" default=\"true\">990010</uniqueid><uniqueid type=\"imdb\">tt0990010</uniqueid></movie>");
        File.WriteAllText(Path.Combine(f.Media, "shows", "Omicron (2014)", "tvshow.nfo"),
            "<tvshow><title>Omicron</title><uniqueid type=\"tmdb\" default=\"true\">990020</uniqueid><uniqueid type=\"tvdb\">990021</uniqueid><uniqueid type=\"imdb\">tt0990020</uniqueid></tvshow>");
        await f.Engine.FullSyncAsync(f.Torrents);
        check(f.Engine.GetManifestEntry(H('7'))?.TmdbId == null, "relayout ids: an adopted movie's ids are only in its NFO (the setup)");

        var movie = await f.Engine.SyncTorrentAsync(f.Torrents[0], "Kids", forceCategory: true, manualIntake: true, relayout: true);
        var film = f.Engine.GetManifestEntry(H('7'))!;
        var filmNfo = Path.Combine(film.Dir, "movie.nfo");
        check(movie.Success && film.Dir.StartsWith(Path.Combine(f.Media, "kids"), StringComparison.Ordinal) && film.TmdbId == 990010 && film.ImdbId == "tt0990010" &&
              File.Exists(filmNfo) && File.ReadAllText(filmNfo).Contains("990010", StringComparison.Ordinal) && File.ReadAllText(filmNfo).Contains("tt0990010", StringComparison.Ordinal),
            "relayout ids: a movie moved to another category keeps its TMDb and IMDb ids in its new NFO and in the manifest");

        var show = await f.Engine.SyncTorrentAsync(f.Torrents[1], "Anime", forceCategory: true, manualIntake: true, relayout: true);
        var series = f.Engine.GetManifestEntry(H('8'))!;
        var showNfo = Path.Combine(series.Dir, "tvshow.nfo");
        check(show.Success && series.Dir.StartsWith(Path.Combine(f.Media, "anime"), StringComparison.Ordinal) && series.TmdbId == 990020 && series.TvdbId == 990021 && series.ImdbId == "tt0990020" &&
              File.Exists(showNfo) && new[] { "990020", "990021", "tt0990020" }.All(id => File.ReadAllText(showNfo).Contains(id, StringComparison.Ordinal)),
            "relayout ids: a series moved to another category keeps its TMDb, TVDB and IMDb ids");
    }
}
