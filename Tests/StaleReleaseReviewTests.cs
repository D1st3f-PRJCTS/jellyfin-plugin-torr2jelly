using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// What the review rounds changed in the stale-release feature: the page key, the masked tracker answers, the source
/// page, the recognition's title check, the healthy-torrent factor and the engine's placement guards. Synthetic data only.
/// </summary>
public static class StaleReleaseReviewTests
{
    private static string H(char c) => new(c, 40);

    private static TorrentSearchResult Listing(string indexer, string url, long size, string? hash = null, string title = "Example Show (S2E1) (2026) WEB-DL 1080p", int seeders = 5) =>
        new() { Indexer = indexer, DetailsUrl = url, Size = size, InfoHash = hash ?? string.Empty, Title = title, Seeders = seeders, Id = Guid.NewGuid().ToString("N"), IdIsGenerated = true };

    public static async Task RunAsync(Action<bool, string> check)
    {
        Keys(check);
        Masking(check);
        Source(check);
        RecognizeTitle(check);
        Healthy(check);
        await EnginePlacement(check);
        await ServiceRace(check);
        await ServicePlayback(check);
    }

    private static void Keys(Action<bool, string> check)
    {
        foreach (var name in new[] { "api_token", "access_token", "auth_token", "apitoken" })
        {
            var clean = ReleaseOrigins.CleanDetailsUrl($"https://tracker.example/details.php?id=77&{name}=SECRETVALUE&x=1");
            check(clean == "https://tracker.example/details.php?id=77&x=1", "link: '" + name + "' is stripped");
        }

        check(ReleaseOrigins.TopicKey("https://tracker.example/viewtopic.php?id=5&t=702288") == "tracker.example/702288", "key: t= wins over an id parameter");
        check(ReleaseOrigins.TopicKey("https://tracker.example/post/9/view?id=42115") == "tracker.example/42115", "key: an id parameter wins over a numeric path segment");
        check(ReleaseOrigins.TopicKey("https://www.unit3d.example/torrent/42115/some-name-2026") == "unit3d.example/42115", "key: the last numeric path segment, not the year in the name");
        check(ReleaseOrigins.TopicKey("https://tracker.example/film-123-name.html") == "tracker.example/123", "key: the last group of digits is the fallback");
        check(ReleaseOrigins.TopicKey("https://tracker.example/") == null && ReleaseOrigins.TopicKey("https://tracker.example/forum/index") == null, "key: no digits, no key");
        check(ReleaseOrigins.TopicKey("not a link") == null && ReleaseOrigins.TopicKey(null) == null, "key: not a link, no key");
        check(ReleaseOrigins.TopicKey("https://Toloka.EXAMPLE/t702288") == "toloka.example/702288" && ReleaseOrigins.TopicKey("https://toloka.example/t0702288?passkey=ABC") == "toloka.example/702288", "key: host lower-cased, zeros trimmed, secrets ignored");
    }

    private static void Masking(Action<bool, string> check)
    {
        TorrTrackerStatus S(string? error) => new() { Host = "tracker.example", Ok = false, Error = error, Fails = 2, At = 1_700_000_000 };
        var secret = "Torrent not registered: info_hash=" + H('c') + " passkey=AbCdEfGhIjKlMnOpQrStUvWx";
        var summary = StaleSignals.Summarize(new[] { S(secret) })!;
        check(summary.Message != null && summary.Message.Contains("not registered") && !summary.Message.Contains(H('c')) && !summary.Message.Contains("AbCdEfGh") && summary.Message.Contains("…"), "mask: a hash and a passkey in the answer are masked, the words stay");
        check(StaleSignals.Mask(new string('x', 19) + " " + new string('y', 20))!.Contains(new string('x', 19)) && !StaleSignals.Mask(new string('x', 19) + " " + new string('y', 20))!.Contains('y'), "mask: 19 characters stay, 20 are masked");
        check(StaleSignals.Mask("Torrent not registered " + string.Join(' ', Enumerable.Repeat("word", 80)))!.Length <= 200, "mask: at most 200 characters");
        check(StaleSignals.Mask(null) == null && StaleSignals.Mask("") == "", "mask: nothing stays nothing");
    }

    private static void Source(Action<bool, string> check)
    {
        var hash = H('a');
        const long Size = 5_000_000_000;
        ReleaseTopic Topic(string key, bool source) => new() { Indexer = "Example", Key = key, Size = Size, Source = source };
        ReleaseOrigin Origin(params ReleaseTopic[] topics) { var o = new ReleaseOrigin(); o.Topics.AddRange(topics); return o; }
        var source = "tracker.example/100";
        var mirror = "mirror.example/200";

        // the source page is replaced (another hash): decisive on its own
        var a = StaleSignals.Observe(Origin(Topic(source, true), Topic(mirror, false)), hash, new[] { Listing("Example", "https://tracker.example/t100", Size, H('b')) });
        check(a.Replaced == 1 && a.Missing == 1 && a.ReplacedExact, "observe: the source page re-uploaded is exact even when the mirror is missing");
        // only the mirror is replaced, the source says nothing
        var b = StaleSignals.Observe(Origin(Topic(source, true), Topic(mirror, false)), hash, new[] { Listing("Example", "https://mirror.example/t200", Size, H('b')) });
        check(b.Replaced == 1 && b.Missing == 1 && !b.ReplacedExact, "observe: a mirror re-uploaded while the source page is missing is not exact");
        // the mirror is replaced, the source's indexer said nothing
        var src = Topic(source, true); src.Indexer = "Other";
        var c = StaleSignals.Observe(Origin(src, Topic(mirror, false)), hash, new[] { Listing("Example", "https://mirror.example/t200", Size, H('b')) });
        check(c.Replaced == 1 && c.Inconclusive == 1 && !c.ReplacedExact, "observe: a mirror re-uploaded while the source's indexer is silent is not exact");
        // the mirror is the only page: exact (nothing else is missing or unanswered)
        var d = StaleSignals.Observe(Origin(Topic(mirror, false)), hash, new[] { Listing("Example", "https://mirror.example/t200", Size, H('b')) });
        check(d.ReplacedExact, "observe: a mirror alone re-uploaded is exact when no other page is in doubt");
        // the mirror and the source are both replaced
        var e = StaleSignals.Observe(Origin(Topic(source, true), Topic(mirror, false)), hash, new[] { Listing("Example", "https://mirror.example/t200", Size, H('b')), Listing("Example", "https://tracker.example/t100", Size, H('c')) });
        check(e.Replaced == 2 && e.ReplacedExact, "observe: both pages re-uploaded is exact");
        // a replaced size without a hash is never exact
        var f = StaleSignals.Observe(Origin(Topic(source, true)), hash, new[] { Listing("Example", "https://tracker.example/t100", Size * 2) });
        check(f.Replaced == 1 && !f.ReplacedExact, "observe: another size without a hash is not exact");

        using var dir = new TempDirs();
        var origins = new ReleaseOrigins(dir.Path, NullLogger.Instance);
        origins.Record(Listing("Example", "https://tracker.example/t100", Size), hash);
        origins.Record(Listing("Example", "https://mirror.example/t200", Size), hash);
        var got = origins.Get(hash)!;
        check(got.Topics.Single(t => t.Key == mirror).Source && !got.Topics.Single(t => t.Key == source).Source && got.Topics.Count(t => t.Source) == 1, "store: the newest recorded page is the source, the others are not");
        origins.Record(Listing("Example", "https://tracker.example/t100", Size), hash);
        check(origins.Get(hash)!.Topics.Single(t => t.Source).Key == source, "store: recording a page again makes it the source");
        check(new ReleaseTopic().Source == false, "topic: a topic is not a source by default");
    }

    private sealed class TempDirs : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t2j-stale-r-" + Guid.NewGuid().ToString("N"));
        public TempDirs() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    private static void RecognizeTitle(Action<bool, string> check)
    {
        var hash = H('a');
        const long Size = 5_000_000_000;
        const string Title = "Example Show (S2E1) (2026) WEB-DL 1080p";
        var bySize = new[] { Listing("Example", "https://tracker.example/t1", Size + 1000, null, Title) };
        check(StaleSignals.Recognize(hash, Title, Size, bySize, null, _ => true).Count == 1, "recognize: by size and name with a matching title");
        check(StaleSignals.Recognize(hash, Title, Size, bySize, null, _ => false).Count == 0, "recognize: a size match of another title is not taken");
        check(StaleSignals.Recognize(hash, Title, Size, new[] { Listing("Example", "https://tracker.example/t1", Size, hash, Title) }, null, _ => false).Count == 1, "recognize: an info-hash match needs no title");
        var later = new[] { new TorrentSearchResult { Indexer = "Example", DetailsUrl = "https://tracker.example/t2", Size = Size * 2, Title = "Example Show (S2E1-3) (2026) WEB-DL 1080p", PublishDate = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc), Id = "x", IdIsGenerated = true } };
        var added = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        check(StaleSignals.Recognize(hash, Title, Size, later, added, _ => true).Count == 1 && StaleSignals.Recognize(hash, Title, Size, later, added, _ => false).Count == 0, "recognize: the later-name page needs the title check too");
        check(StaleSignals.Recognize(hash, Title, Size, later, null, _ => true).Count == 0, "recognize: the later-name page needs the time the torrent was added");
    }

    private static void Healthy(Action<bool, string> check)
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        StaleEntryDto E(string state = "ok", int streak = 0) => new() { State = state, SeenStreak = streak };
        check(StaleReleaseService.HealthyFactor(E(), now) == 1 && StaleReleaseService.HealthyFactor(E(streak: 1), now) == 1, "healthy factor: 1 for a torrent seen once");
        check(StaleReleaseService.HealthyFactor(E(streak: 2), now) == 2, "healthy factor: 2 after two looks in a row");
        check(StaleReleaseService.HealthyFactor(E(streak: 3), now) == 4 && StaleReleaseService.HealthyFactor(E(streak: 9), now) == 4, "healthy factor: 4 after three");
        check(StaleReleaseService.HealthyFactor(E("suspect", 5), now) == 1 && StaleReleaseService.HealthyFactor(E("stale", 5), now) == 1, "healthy factor: only an ok torrent waits longer");
        var alive = E(); alive.TrackerAtUtc = now.AddHours(-47);
        check(StaleReleaseService.HealthyFactor(alive, now) == 4, "healthy factor: 4 when the tracker answered fine in the last 48 hours");
        alive.TrackerAtUtc = now.AddHours(-49);
        check(StaleReleaseService.HealthyFactor(alive, now) == 1, "healthy factor: not when the tracker's answer is older");
        var bad = E(); bad.TrackerAtUtc = now.AddHours(-1); bad.TrackerMessage = "Torrent not registered";
        check(StaleReleaseService.HealthyFactor(bad, now) == 1, "healthy factor: not when the tracker's answer is a complaint");

        check(StaleReleaseService.NameQuery("Example.Show (S2E1) [2026] — WEB-DL, 1080p!") == "Example Show S2E1 2026 WEB DL 1080p", "name query: letters and digits only, one space between");
        var longName = string.Join(' ', Enumerable.Repeat("word1", 40));
        var q = StaleReleaseService.NameQuery(longName);
        check(q.Length <= 100 && !q.EndsWith(' ') && q.StartsWith("word1 word1"), "name query: at most 100 characters, no trailing space");
        check(StaleReleaseService.NameQuery("Приклад Серіал (2026)") == "Приклад Серіал 2026", "name query: other alphabets stay");
    }

    private static async Task EnginePlacement(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.1080p.mkv", 4_000_000_000, "Sample Movie (2020) 1080p");
        var bytes = StaleFixture.MovieBytes("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 5_000_000_000);
        var meta = TorrentMetadata.Read(bytes)!;
        f.Bytes[meta.Hash] = bytes;
        f.Server[meta.Hash] = new StaleFixture.Held { Title = "Sample Movie (2020) 1080p v2", Category = "Movies", Files = meta.Files, Size = 5_000_000_000, Added = f.Now };
        var fresh = f.Torrent(meta.Hash);

        // a reserved torrent is left to its service
        var strmsBefore = f.AllStrms().OrderBy(x => x).ToList();
        var dirsBefore = Directory.GetDirectories(f.Config.MediaRootPath, "*", SearchOption.AllDirectories).Length;
        IDisposable first = f.Engine.ReservePlacement(meta.Hash);
        var second = f.Engine.ReservePlacement(meta.Hash.ToUpperInvariant());
        check(f.Engine.IsPlacementReserved(meta.Hash) && !f.Engine.IsPlacementReserved(oldHash), "reserve: the hash is reserved, another is not");
        var blocked = await f.Engine.SyncTorrentAsync(fresh, "Movies", forceCategory: true);
        check(!blocked.Success && blocked.ErrorMessage == StrmEngine.PlacementReservedMessage, "reserve: a sync of a reserved torrent is refused with the reserved message");
        var report = await f.Engine.FullSyncAsync(new[] { f.Torrent(oldHash), fresh });
        check(report.SkippedNotReady == 1 && report.Failed == 0 && f.Engine.GetManifestEntry(meta.Hash) == null && f.AllStrms().OrderBy(x => x).SequenceEqual(strmsBefore), "reserve: a full sync counts it as skipped, fails nothing and places nothing");
        first.Dispose(); first.Dispose();
        check(f.Engine.IsPlacementReserved(meta.Hash), "reserve: a second holder keeps the reserve after the first is disposed (twice)");
        second.Dispose();
        check(!f.Engine.IsPlacementReserved(meta.Hash), "reserve: free after the last holder lets go");

        // replacing in place, then the automatic sync
        using (f.Engine.ReservePlacement(meta.Hash))
        {
            var done = await f.Engine.ReplaceMovieStreamAsync(oldHash, fresh, meta.Files[0].Id, "Sample Movie (2020) 1080p v2", default, "test-by");
            check(done.Success && done.StrmFilePath == strm, "replace: done while the torrent is reserved");
        }

        var sync = await f.Engine.SyncTorrentAsync(fresh, "Movies", forceCategory: true);
        var full = await f.Engine.FullSyncAsync(new[] { fresh });
        check(sync.Success && full.Failed == 0 && f.AllStrms().OrderBy(x => x).SequenceEqual(strmsBefore) && Directory.GetDirectories(f.Config.MediaRootPath, "*", SearchOption.AllDirectories).Length == dirsBefore,
            "replace: the sync that follows adds no folder and no .strm");
        check(f.Engine.GetManifestEntry(meta.Hash)?.Kind == ManifestEntry.KindMovie && f.Engine.GetManifestEntry(meta.Hash)!.AllFiles().Single() == strm, "replace: the entry stays one movie on the same file");

        // already placed: seen from the library's .strm files alone
        var third = StaleFixture.MovieBytes("Sample.Movie.2020.1080p.WEB-DL.v3.mkv", 6_000_000_000);
        var thirdMeta = TorrentMetadata.Read(third)!;
        f.Bytes[thirdMeta.Hash] = third;
        f.Server[thirdMeta.Hash] = new StaleFixture.Held { Title = "Sample Movie (2020) 1080p v3", Category = "Movies", Files = thirdMeta.Files, Size = 6_000_000_000, Added = f.Now };
        var stray = Path.Combine(Path.GetDirectoryName(strm)!, "Stray Copy.strm");
        File.WriteAllText(stray, File.ReadAllText(strm).Replace(meta.Hash, thirdMeta.Hash, StringComparison.OrdinalIgnoreCase));
        await f.Engine.FullSyncAsync(new[] { f.Torrent(meta.Hash) }); // the library index is rebuilt by a full sync
        var text = File.ReadAllText(strm);
        var json = System.Text.Json.JsonSerializer.Serialize(f.Engine.GetManifestEntry(meta.Hash));
        var refused = await f.Engine.ReplaceMovieStreamAsync(meta.Hash, f.Torrent(thirdMeta.Hash), thirdMeta.Files[0].Id, "x");
        check(!refused.Success && refused.ErrorMessage!.Contains("already placed") && File.ReadAllText(strm) == text && System.Text.Json.JsonSerializer.Serialize(f.Engine.GetManifestEntry(meta.Hash)) == json,
            "replace: refused when a .strm of the library already plays the new torrent (not in the manifest), nothing changed");
    }

    private const long Gb = 1_000_000_000;
    private const string OldMovie = "Sample Movie (2020) 1080p WEB-DL";

    // A full sync between the upload and the placement must not lay the new torrent out as an item of its own.
    private static async Task ServiceRace(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb, OldMovie);
        f.Grab(oldHash, StaleFixture.Page + "200", OldMovie, 4 * Gb);
        var newHash = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 50_000_000, OldMovie, StaleFixture.Page + "200", withHash: true, published: f.Now.AddHours(-5));
        var strmsBefore = f.AllStrms().Count();
        var dirsBefore = Directory.GetDirectories(f.Config.MediaRootPath, "*", SearchOption.AllDirectories).Length;
        FullSyncReport? during = null;
        f.OnUpload = async hash =>
        {
            during = await f.Engine.FullSyncAsync(f.Server.Keys.Select(f.Torrent).ToList());
        };

        var report = await f.Run();
        check(during is { SkippedNotReady: 1, Failed: 0 }, "race/stale: a full sync between the upload and the placement skips the new torrent");
        check(f.Entry(oldHash).State == "replaced" && report.Replaced == 1 && StaleFixture.HashOf(strm) == newHash, "race/stale: the replacement still happens in place");
        check(f.AllStrms().Count() == strmsBefore && Directory.GetDirectories(f.Config.MediaRootPath, "*", SearchOption.AllDirectories).Length == dirsBefore, "race/stale: no extra item, folder or .strm was created");
        check(!f.Engine.IsPlacementReserved(newHash), "race/stale: the reservation is released afterwards");
    }

    // Playback is checked again right before the replacement is placed.
    private static async Task ServicePlayback(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb, OldMovie);
        f.Grab(oldHash, StaleFixture.Page + "200", OldMovie, 4 * Gb);
        var newHash = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 50_000_000, OldMovie, StaleFixture.Page + "200", withHash: true, published: f.Now.AddHours(-5));
        f.OnUpload = _ => { f.Playing.Add(oldHash); return Task.CompletedTask; };

        var report = await f.Run();
        var entry = f.Entry(oldHash);
        check(entry.State != "replaced" && report.Replaced == 0 && StaleFixture.HashOf(strm) == oldHash && f.Server.ContainsKey(oldHash), "playback/stale: playback that starts after the upload stops the replacement, the old torrent is untouched");
        check(!f.Server.ContainsKey(newHash) && f.Engine.GetManifestEntry(newHash) == null && !f.Engine.IsPlacementReserved(newHash), "playback/stale: the new torrent is removed again and nothing is reserved");
        check((entry.Message ?? string.Empty).Contains("відтворю"), "playback/stale: the entry says the old one is playing");

        f.OnUpload = null;
        f.Playing.Clear();
        f.Now = f.Now.AddHours(2);
        var later = await f.Run(force: true);
        check(f.Entry(oldHash).State == "replaced" && later.Replaced == 1 && StaleFixture.HashOf(strm) == newHash, "playback/stale: once nothing plays, the next run replaces it");
    }
}
