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
        await TrackerIncident(check);
        await OwnHashAgain(check);
        await SeriesVersionRetire(check);
        await FreshEpisodes(check);
        await NameSearchAndSeeders(check);
        await MovieRefusals(check);
        await SeriesRace(check);
        await SeriesServicesRace(check);
        await SeenStreakRuns(check);
    }

    private static void Keys(Action<bool, string> check)
    {
        foreach (var name in new[] { "api_token", "access_token", "auth_token", "apitoken" })
        {
            var clean = ReleaseOrigins.CleanDetailsUrl($"https://tracker.example/details.php?id=77&{name}=SECRETVALUE&x=1");
            check(clean == "https://tracker.example/details.php?id=77&x=1", "link: '" + name + "' is stripped");
        }

        check(ReleaseOrigins.TopicKey("https://tracker.example/viewtopic.php?id=5&t=123456") == "tracker.example/123456", "key: t= wins over an id parameter");
        check(ReleaseOrigins.TopicKey("https://tracker.example/post/9/view?id=34567") == "tracker.example/34567", "key: an id parameter wins over a numeric path segment");
        check(ReleaseOrigins.TopicKey("https://www.unit3d.example/torrent/34567/some-name-2026") == "unit3d.example/34567", "key: the last numeric path segment, not the year in the name");
        foreach (var slug in new[] { "https://tracker.example/torrent/some-movie-2024-1080p", "https://tracker.example/torrent/12345-some-name-2024", "https://tracker.example/film-123-name.html" })
        {
            check(ReleaseOrigins.TopicKey(slug) == null, "key: a slug with digits in it is no page number (" + slug + ")");
            var listing = Listing("Example", slug, 5_000_000_000);
            check(ReleaseOrigins.TopicOf(listing) == null && ReleaseOrigins.TopicKeyOf(listing) == null, "key: and such a listing gives no topic");
            check(StaleSignals.Recognize(H('a'), listing.Title, 5_000_000_000, new[] { listing }, null, _ => true).Count == 0, "key: nor does it get recognised as the torrent's page");
        }

        check(ReleaseOrigins.TopicKey("https://tracker.example/torrent/12345") == "tracker.example/12345", "key: a segment of digits only is the number");
        check(ReleaseOrigins.TopicKey("https://tracker.example/") == null && ReleaseOrigins.TopicKey("https://tracker.example/forum/index") == null, "key: no digits, no key");
        check(ReleaseOrigins.TopicKey("not a link") == null && ReleaseOrigins.TopicKey(null) == null, "key: not a link, no key");
        check(ReleaseOrigins.TopicKey("https://Toloka.EXAMPLE/t123456") == "toloka.example/123456" && ReleaseOrigins.TopicKey("https://toloka.example/t0123456?passkey=ABC") == "toloka.example/123456", "key: host lower-cased, zeros trimmed, secrets ignored");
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

    private static void SeenOffer(StaleFixture f, string hash, string page, string title, long size) =>
        f.Offers.Add(new { title, size, seeders = 5, protocol = "torrent", indexer = "Example", infoHash = hash, downloadUrl = "http://indexer.test/download/" + hash, infoUrl = page, publishDate = (DateTime?)null, imdbId = (long?)1234567, tmdbId = (int?)StaleFixture.MovieTmdb, indexerFlags = new[] { "freeleech" } });

    private static object Resized(object offer, long size)
    {
        var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(System.Text.Json.JsonSerializer.Serialize(offer))!;
        map["size"] = size;
        return map;
    }

    private static TorrTrackerStatus Alive(StaleFixture f, DateTime at) => new() { Host = "tracker.example", Ok = true, Fails = 0, At = f.Unix(at), Seeders = 3 };

    // One run in which the torrents are seen on their pages (ok, known, seen now), then a run in which their tracker
    // answers the way the test says.
    private static async Task<(StaleFixture F, List<string> Dead, string? Control)> IncidentSetup(int dead, bool withControl)
    {
        var f = new StaleFixture();
        var names = new List<string>();
        var dies = new List<string>();
        for (var i = 0; i < dead; i++)
        {
            var (h, _) = await f.AddMovie($"Dead.Sample.{i}.2020.1080p.mkv", (3 + i) * Gb, $"Dead Sample {i} (2020) 1080p");
            f.Grab(h, StaleFixture.Page + (900 + i), $"Dead Sample {i} (2020) 1080p", (3 + i) * Gb);
            SeenOffer(f, h, StaleFixture.Page + (900 + i), $"Dead Sample {i} (2020) 1080p", (3 + i) * Gb);
            dies.Add(h);
        }

        string? control = null;
        if (withControl)
        {
            (control, _) = await f.AddMovie("Control.Sample.2020.1080p.mkv", 8 * Gb, "Control Sample (2020) 1080p");
            f.Grab(control, StaleFixture.Page + "990", "Control Sample (2020) 1080p", 8 * Gb);
            SeenOffer(f, control, StaleFixture.Page + "990", "Control Sample (2020) 1080p", 8 * Gb);
        }

        await f.Run();
        foreach (var h in dies.Concat(control != null ? new[] { control } : Array.Empty<string>()))
        {
            if (f.Entry(h).State != "ok" || f.Entry(h).Origin != "known") throw new Exception("fixture: " + h + " is " + f.Entry(h).State + "/" + f.Entry(h).Origin);
        }

        f.Now = f.Now.AddHours(8);
        foreach (var h in dies)
        {
            f.Server[h].Trackers = new() { f.Tracker(1, at: f.Now.AddHours(-7)) };
        }

        names.AddRange(dies);
        return (f, names, control);
    }

    private static async Task TrackerIncident(Action<bool, string> check)
    {
        // the control is dead too: nothing of this tracker is taken
        {
            var (f, dead, control) = await IncidentSetup(2, true);
            using (f)
            {
                f.ProbeFor = h => new TrackerProbeResult { Supported = true, Probed = true, Trackers = new() { f.Tracker(2) } };
                await f.Run();
                check(f.ProbedHashes.Contains(control!, StringComparer.OrdinalIgnoreCase), "incident: a healthy torrent of the same indexer is probed as the control");
                var e = f.Entry(dead[0]);
                check(dead.All(h => f.Entry(h).TrackerFails == 1 && f.Entry(h).TrackerAtUtc == f.Now && f.Entry(h).State != "stale"), "incident: the control is dead too, the answers are not applied, their time is");
                check(f.Entry(control!).TrackerFails == 0 && f.Entry(control!).State == "ok", "incident: the dead control's answer is not applied to the control either");
                var probes = f.ProbedHashes.Count;
                f.Now = f.Now.AddHours(7);
                await f.Run();
                check(dead.All(h => f.Entry(h).TrackerFails == 1), "incident: the engine's list does not bring the same answers back");
            }
        }

        // the control is fine: the answers are applied, and so is the control's
        {
            var (f, dead, control) = await IncidentSetup(2, true);
            using (f)
            {
                f.ProbeFor = h => new TrackerProbeResult { Supported = true, Probed = true, Trackers = new() { TorrentHash.Equal(h, control!) ? Alive(f, f.Now) : f.Tracker(2) } };
                await f.Run();
                check(dead.All(h => f.Entry(h).TrackerFails == 2 && f.Entry(h).TrackerVerdict == "unregistered" && f.Entry(h).TrackerAtUtc == f.Now), "incident: the control is fine, the dead answers are applied");
                check(f.Entry(control!).TrackerVerdict == null && f.Entry(control!).TrackerAtUtc == f.Now && f.Entry(control!).State == "ok", "incident: and the control's own answer is applied");
            }
        }

        // no control: two dead answers are taken, three are not
        {
            var (f, dead, control) = await IncidentSetup(2, false);
            using (f)
            {
                f.ProbeFor = h => new TrackerProbeResult { Supported = true, Probed = true, Trackers = new() { f.Tracker(2) } };
                await f.Run();
                check(control == null && dead.All(h => f.Entry(h).TrackerFails == 2 && f.Entry(h).TrackerVerdict == "unregistered"), "incident: no control and two dead answers are applied");
            }
        }

        {
            var (f, dead, _) = await IncidentSetup(3, false);
            using (f)
            {
                f.ProbeFor = h => new TrackerProbeResult { Supported = true, Probed = true, Trackers = new() { f.Tracker(2) } };
                await f.Run();
                check(dead.All(h => f.Entry(h).TrackerFails == 1 && f.Entry(h).TrackerAtUtc == f.Now && f.Entry(h).State != "stale"), "incident: no control and three dead answers are a tracker problem, not applied");
            }
        }
    }

    // The release's own page lists a new size, but its .torrent is the very torrent that is stale: not a re-upload.
    private static async Task OwnHashAgain(Action<bool, string> check)
    {
        const string File1 = "Sample.Movie.2020.1080p.WEB-DL.mkv";
        var page = StaleFixture.Page + "200";

        using (var f = new StaleFixture())
        {
            var (oldHash, strm) = await f.AddMovie(File1, 4 * Gb, OldMovie);
            f.Grab(oldHash, page, OldMovie, 4 * Gb);
            f.OfferFiller("https://tracker.example/t9001");
            var same = f.OfferMovie(File1, 4 * Gb, OldMovie + " v2", page, listedSize: 5 * Gb);
            check(same == oldHash, "fixture: the offer's .torrent is the old torrent");

            await f.Run();
            check(f.Entry(oldHash).State == "suspect" && f.Entry(oldHash).ReplacedCount == 1 && f.Downloads == 0, "own hash: a size that changed on the page is only a suspicion at first");
            f.Now = f.Now.AddHours(25);
            await f.Run();
            var entry = f.Entry(oldHash);
            var topic = f.Origins.Get(oldHash)!.Topics.Single();
            check(entry.State == "ok" && entry.ReplacedCount == 0 && !entry.ReplacedExact && entry.ReuploadTitle == null && f.Downloads == 1, "own hash/torrent: the .torrent was the same, the torrent is ok, nothing counts as re-uploaded");
            check(topic.Size == 5 * Gb && topic.Title == OldMovie + " v2", "own hash/torrent: the page is recorded as listed now (size and name)");
            check(f.Uploads == 0 && f.Removed.Count == 0 && f.Server.ContainsKey(oldHash) && StaleFixture.HashOf(strm) == oldHash && f.AllStrms().Count() == 1, "own hash/torrent: nothing added, nothing removed");

        }

        // the grab memory already knows this very release (same name and size) as the old torrent: no download at all
        using (var f = new StaleFixture())
        {
            var (oldHash, _) = await f.AddMovie(File1, 4 * Gb, OldMovie);
            f.Grab(oldHash, page, OldMovie, 4 * Gb);
            f.OfferFiller("https://tracker.example/t9001");
            f.OfferMovie(File1, 4 * Gb, OldMovie + " v2", page, listedSize: 5 * Gb);
            f.Grabs.Remember(new TorrentSearchResult { Indexer = "Example", Title = OldMovie + " v2", Size = 5 * Gb, Id = "x", IdIsGenerated = true, DetailsUrl = page }, TorrentMetadata.Read(f.Bytes[oldHash])!, null, 4 * Gb);
            await f.Run();
            f.Now = f.Now.AddHours(25);
            await f.Run();
            var topic = f.Origins.Get(oldHash)!.Topics.Single();
            check(f.Entry(oldHash).State == "ok" && f.Entry(oldHash).ReplacedCount == 0 && topic.Size == 5 * Gb && topic.Title == OldMovie + " v2", "own hash/memory: a known release resolving to the same hash is ok, the page is updated");
            check(f.Downloads == 0 && f.Uploads == 0 && f.Removed.Count == 0, "own hash/memory: no download for a release the grab memory knows, nothing added or removed");
        }

        // still stale because of the tracker: the other candidates are looked at
        using (var f = new StaleFixture())
        {
            var (oldHash, strm) = await f.AddMovie(File1, 4 * Gb, OldMovie);
            f.Grab(oldHash, page, OldMovie, 4 * Gb);
            f.Server[oldHash].Trackers = new() { f.Tracker(1, at: f.Now.AddHours(-7)) };
            f.ProbeAnswer = () => new TrackerProbeResult { Supported = true, Probed = true, Trackers = new() { f.Tracker(2) } };
            f.OfferMovie(File1, 4 * Gb, OldMovie + " v2", page, listedSize: 5 * Gb);
            var other = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 50_000_000, OldMovie, StaleFixture.Page + "201", withHash: true, published: f.Now.AddHours(-5));

            var report = await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "replaced" && entry.NewHash == other && report.Replaced == 1 && StaleFixture.HashOf(strm) == other, "own hash/tracker: the tracker dropped it, so after the same-hash page the other candidate takes its place");
            check(f.Origins.Get(other) != null, "own hash/tracker: and it is the other release's page that the new torrent keeps");
        }
    }

    // A series version added next to a dead torrent: the old one goes only when the new covers every episode it plays.
    private static async Task SeriesVersionRetire(Action<bool, string> check)
    {
        static void Inject(StaleFixture f, string oldHash, string newHash)
        {
            var entry = new StaleEntryDto
            {
                Hash = oldHash, Name = "Example Show", State = "version_added", NewHash = newHash, NewTitle = "Example Show (S1E1-3) (2026) WEB-DL 720p", ReleaseTitle = "Example Show (S1E1-3) (2026) WEB-DL 1080p",
                Origin = "known", TrackerVerdict = "unregistered", TrackerFails = 2, TrackerFirstFailUtc = f.Now.AddHours(-7), TrackerAtUtc = f.Now, NextCheckUtc = f.Now.AddDays(1), ReplacedUtc = f.Now.AddHours(-1)
            };
            File.WriteAllText(Path.Combine(f.Root, "data", "torr2jelly-stale.json"), System.Text.Json.JsonSerializer.Serialize(new { Items = new[] { entry } }));
        }

        // full coverage: the old version is removed
        using (var f = new StaleFixture())
        {
            var oldHash = await f.HaveSeries("O", "Example Show (S1E1-3) (2026) WEB-DL 1080p", 1, 1, 3);
            var newHash = await f.HaveSeries("N", "Example Show (S1E1-3) (2026) WEB-DL 720p", 1, 1, 3);
            Inject(f, oldHash, newHash);
            var before = f.Strm();
            await f.Run();
            check(f.Entry(oldHash).State == "replaced" && !f.Server.ContainsKey(oldHash) && f.Strm().Values.All(h => h == newHash) && f.Strm().Count == 3, "series retire: the new version covers every episode, the old one is removed");
        }

        // one episode missing in the new version: the old one stays, and says why
        using (var f = new StaleFixture())
        {
            var oldHash = await f.HaveSeries("O", "Example Show (S1E1-3) (2026) WEB-DL 1080p", 1, 1, 3);
            var newHash = await f.HaveSeries("N", "Example Show (S1E1-2) (2026) WEB-DL 720p", 1, 1, 2);
            Inject(f, oldHash, newHash);
            var before = f.Strm();
            await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "version_added" && f.Server.ContainsKey(oldHash) && f.Removed.Count == 0 && f.Strm().Count == before.Count && before.All(kv => f.Strm().TryGetValue(kv.Key, out var h) && h == kv.Value), "series retire: a version without an episode of the old one leaves the old files and torrent in place");
            check((entry.Message ?? string.Empty).Contains("S01E03") && (entry.Message ?? string.Empty).Contains("стара лишається"), "series retire: and the message names the missing episode");
        }

        // the old torrent also plays a file in another folder: it stays
        using (var f = new StaleFixture())
        {
            var oldHash = await f.HaveSeries("O", "Example Show (S1E1-3) (2026) WEB-DL 1080p", 1, 1, 3);
            var newHash = await f.HaveSeries("N", "Example Show (S1E1-3) (2026) WEB-DL 720p", 1, 1, 3);
            var other = Path.Combine(f.Config.MediaRootPath, "shows", "Another Show (2024)");
            Directory.CreateDirectory(other);
            var added = new { Success = true };
            var oldStrm = f.Strm().First(kv => kv.Value == oldHash).Key;
            File.Copy(Path.Combine(f.SeriesDir, oldStrm), Path.Combine(other, "Another Show - S01E01.strm"));
            await f.Engine.FullSyncAsync(f.Server.Keys.Select(f.Torrent).ToList()); // the library index is rebuilt by a full sync
            Inject(f, oldHash, newHash);
            var elsewhere = Directory.GetFiles(other, "*.strm", SearchOption.AllDirectories);
            await f.Run();
            var entry = f.Entry(oldHash);
            check(added.Success && elsewhere.Length > 0 && entry.State == "version_added" && f.Server.ContainsKey(oldHash) && f.Removed.Count == 0 && elsewhere.All(File.Exists), "series retire: an old torrent that plays elsewhere too stays, with every file");
            check((entry.Message ?? string.Empty).Contains("поза цією текою"), "series retire: and the message says it plays outside the folder");
        }
    }

    private static List<string> FreshOf(WatchedStateGuard guard) =>
        ((System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(WatchedStateGuard).GetField("_fresh", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(guard)!)
        .Keys.Select(p => Path.GetFileName(p)!).OrderBy(x => x).ToList();

    // The guard's library answers nothing; the paths it is asked about (the files whose watched state a move carries) are recorded.
    private static WatchedStateGuard NewGuard(List<string>? asked = null)
    {
        var library = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>();
        ((Proxy)(object)library).Handler = (m, args) =>
        {
            if (m.Name == "FindByPath" && args?.Length > 0 && args[0] is string path) lock (asked ?? new List<string>()) asked?.Add(path);
            return null;
        };
        return NewGuardOf(library);
    }

    private static WatchedStateGuard NewGuardOf(MediaBrowser.Controller.Library.ILibraryManager library) => new(
        library,
        System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.IUserDataManager, Proxy>(),
        System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.IUserManager, Proxy>(),
        NullLogger<WatchedStateGuard>.Instance);

    // The episodes a replacement brings are marked as new, but only those of the old torrent's seasons, and only the ones
    // the series did not have in any of its folders.
    private static async Task FreshEpisodes(Action<bool, string> check)
    {
        const string Page = "https://forum.example/serial-example-show-s2e1-3-2026-t=234567.html";
        using (var f = new StaleFixture())
        {
            f.Guard = NewGuard();
            f.Service = f.NewService();
            await f.HaveSeries("A", "Example Show (S2E1) (2026) WEB-DL 1080p", 2, 1, 1);
            var newHash = f.OfferSeriesParts("N", "Example Show (S2E1-3) (2026) WEB-DL 1080p", Page, 5 * Gb, f.Now.AddDays(-1), (2, 1, 3), (3, 1, 2));
            await f.Run();
            f.Now = f.Now.AddHours(25);
            await f.Run();
            var fresh = FreshOf(f.Guard);
            check(f.Strm().Values.Contains(newHash) && f.Strm().Keys.Any(k => k.Contains("S03E01")), "fresh: the replacement brought the old season's episodes and another season's");
            check(fresh.Count == 2 && fresh.All(n => n.Contains("S02E02") || n.Contains("S02E03")), "fresh: only the new episodes of the old torrent's season are marked, not the other season's");
        }

        using (var f = new StaleFixture())
        {
            f.Guard = NewGuard();
            f.Service = f.NewService();
            await f.HaveSeries("A", "Example Show (S2E1) (2026) WEB-DL 1080p", 2, 1, 1);
            // another folder of the same series already has episode 3 of season 2 (another torrent, same ids)
            var other = Path.Combine(f.Config.MediaRootPath, "shows", "Example Show (2026) extra");
            Directory.CreateDirectory(other);
            var xBytes = f.SeriesBytes("X", (2, 3, 3));
            var xMeta = TorrentMetadata.Read(xBytes)!;
            f.Bytes[xMeta.Hash] = xBytes;
            f.Server[xMeta.Hash] = new StaleFixture.Held { Title = "Example Show (S2E3) (2026) WEB-DL 720p", Category = "Shows", Files = xMeta.Files, Size = Gb, Added = f.Now.AddDays(-3) };
            var placed = await f.Engine.AddTorrentToSeriesAsync(other, f.Torrent(xMeta.Hash));
            f.OfferSeriesParts("N", "Example Show (S2E1-3) (2026) WEB-DL 1080p", Page, 3 * Gb, f.Now.AddDays(-1), (2, 1, 3));
            await f.Run();
            f.Now = f.Now.AddHours(25);
            await f.Run();
            var fresh = FreshOf(f.Guard);
            check(placed.Success && fresh.Count == 1 && fresh[0].Contains("S02E02"), "fresh: an episode the series has in another folder is not marked as new");
        }
    }

    private static async Task NameSearchAndSeeders(Action<bool, string> check)
    {
        // pages the title's search does not list are looked for by their own name, at most twice a group
        using (var f = new StaleFixture())
        {
            var hashes = new List<string>();
            var perSeason = new Dictionary<int, object>();
            for (var season = 1; season <= 3; season++)
            {
                var title = $"Example Show (S{season}E1) (2026) WEB-DL 1080p";
                var h = await f.HaveSeries("S" + season, title, season, 1, 1, (3 + season) * Gb);
                f.Grab(h, StaleFixture.Page + (800 + season), title, (3 + season) * Gb);
                f.OfferSeries("P" + season, title, season, 1, 1, StaleFixture.Page + (800 + season), (3 + season) * Gb);
                perSeason[season] = f.Offers[^1];
                hashes.Add(h);
            }

            f.Offers.Clear();
            f.OfferFiller("https://tracker.example/t9001");
            var filler = f.Offers.ToList();
            f.Answer = query =>
            {
                for (var season = 1; season <= 3; season++)
                {
                    if (query.Contains($"S{season}E1 2026 WEB DL", StringComparison.Ordinal)) return new List<object> { perSeason[season] };
                }

                return filler;
            };

            await f.Run();
            var named = f.Searches.Count(q => q.Contains("2026 WEB DL", StringComparison.Ordinal));
            check(named == 2, "name search: at most two searches by a release's name per group (" + named + ")");
            var found = hashes.Count(h => f.Entry(h).MissingCount == 0 && f.Entry(h).State == "ok" && f.Entry(h).LastSeenUtc == f.Now);
            var missing = hashes.Count(h => f.Entry(h).MissingCount == 1);
            check(found == 2 && missing == 1, "name search: the two pages found by their name are seen, not missing; the one beyond the limit is missing (" + found + "/" + missing + ")");
        }

        // without the name search the pages are simply missing, and a page found by it is not
        using (var f = new StaleFixture())
        {
            var (h, _) = await f.AddMovie("Named.Sample.2020.1080p.mkv", 4 * Gb, "Named Sample (2020) 1080p");
            f.Grab(h, StaleFixture.Page + "850", "Named Sample (2020) 1080p", 4 * Gb);
            SeenOffer(f, h, StaleFixture.Page + "850", "Named Sample (2020) 1080p", 4 * Gb);
            var page = f.Offers.ToList();
            f.Offers.Clear();
            f.OfferFiller("https://tracker.example/t9001");
            var filler = f.Offers.ToList();
            f.Answer = query => query.Contains("Named", StringComparison.Ordinal) && query.Contains("2020", StringComparison.Ordinal) && query.Contains("1080p", StringComparison.Ordinal) ? page : filler;
            await f.Run();
            check(f.Searches.Count >= 2 && f.Entry(h).MissingCount == 0 && f.Entry(h).LastSeenUtc == f.Now, "name search: the page the title search missed but the name search found is seen");
        }

        // seeders: only the trackers' answers count, never a search's number
        using (var f = new StaleFixture())
        {
            var (a, _) = await f.AddMovie("Zero.Sample.2020.1080p.mkv", 4 * Gb, "Zero Sample (2020) 1080p");
            var (b, _) = await f.AddMovie("Other.Sample.2020.1080p.mkv", 3 * Gb, "Other Sample (2020) 1080p");
            f.Grab(a, StaleFixture.Page + "860", "Zero Sample (2020) 1080p", 4 * Gb);
            f.Grab(b, StaleFixture.Page + "861", "Other Sample (2020) 1080p", 3 * Gb);
            f.Offers.Add(new { title = "Zero Sample (2020) 1080p", size = 4 * Gb, seeders = 0, protocol = "torrent", indexer = "Example", infoHash = a, downloadUrl = "http://indexer.test/download/a", infoUrl = StaleFixture.Page + "860", publishDate = (DateTime?)null, imdbId = (long?)1234567, tmdbId = (int?)StaleFixture.MovieTmdb, indexerFlags = new[] { "freeleech" } });
            f.Offers.Add(new { title = "Other Sample (2020) 1080p", size = 3 * Gb, seeders = 0, protocol = "torrent", indexer = "Example", infoHash = b, downloadUrl = "http://indexer.test/download/b", infoUrl = StaleFixture.Page + "861", publishDate = (DateTime?)null, imdbId = (long?)1234567, tmdbId = (int?)StaleFixture.MovieTmdb, indexerFlags = new[] { "freeleech" } });
            f.Server[b].Trackers = new() { new TorrTrackerStatus { Host = "tracker.example", Ok = true, Fails = 0, At = f.Unix(f.Now), Seeders = 0 } };
            await f.Run();
            check(f.Entry(a).LastSeenSeeders == 0 && f.Entry(a).ZeroSeedersSinceUtc == null && !f.Entry(a).Signals.Contains("no_seeders"), "seeders: a search that shows no seeders is not a 'no seeders' signal");
            check(f.Entry(b).ZeroSeedersSinceUtc == f.Entry(b).ZeroSeedersSinceUtc != null, "seeders: a tracker that answered the announce with no seeders starts the clock");
            f.Server[b].Trackers = new() { new TorrTrackerStatus { Host = "tracker.example", Ok = true, Fails = 0, At = f.Unix(f.Now.AddHours(1)), Seeders = 4 } };
            f.Now = f.Now.AddHours(2);
            await f.Run(force: true);
            check(f.Entry(b).ZeroSeedersSinceUtc == null, "seeders: a seeder reported by the tracker stops the clock");
        }
    }

    private const string PackTitle = "Sample Movie (2020)";

    private static async Task MovieRefusals(Action<bool, string> check)
    {
        var page = StaleFixture.Page + "200";

        // a collection: the new version is added in the movie's folder, the old files there go, only the movie's own file hands on its state
        using (var f = new StaleFixture())
        {
            var asked = new List<string>();
            f.Guard = NewGuard(asked);
            f.Service = f.NewService();
            var oldHash = await f.AddMoviePack(PackTitle, ("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb), ("Bonus.Film.2021.mkv", Gb));
            var oldStrms = f.Engine.GetManifestEntry(oldHash)!.AllFiles().ToList();
            f.Grab(oldHash, page, PackTitle, 5 * Gb);
            var newHash = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 50_000_000, PackTitle, page, listedSize: 4 * Gb + 50_000_000, withHash: true, published: f.Now.AddHours(-5));
            var report = await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "replaced" && entry.NewHash == newHash && report.Replaced == 1, "collection: a movie in a pack is replaced by adding the new version");
            check(f.Engine.GetManifestEntry(newHash) is { } added && added.AllFiles().All(File.Exists) && f.Engine.GetManifestEntry(oldHash) == null && oldStrms.All(p => !File.Exists(p)), "collection: the new version is in the folder and the old pack's files are gone");
            check(f.Removed.Contains(oldHash, StringComparer.OrdinalIgnoreCase) && f.Server.ContainsKey(newHash), "collection: the old torrent leaves the engine");
            check(asked.Count > 0 && asked.All(p => Path.GetFileName(p) == "Sample Movie (2020).strm"), "collection: only the movie's own file hands its watched state on, not the bonus one");
        }

        // any other refusal: no replacement, the reason is kept, nothing added or deleted, the next candidate is not tried
        using (var f = new StaleFixture())
        {
            var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb, OldMovie);
            f.Grab(oldHash, page, OldMovie, 4 * Gb);
            // the old stream file plays something else now: the engine refuses to put another torrent in its place
            File.WriteAllText(strm, File.ReadAllText(strm).Replace(oldHash, StaleFixture.Hash("elsewhere"), StringComparison.OrdinalIgnoreCase));
            var text = File.ReadAllText(strm);
            var first = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 50_000_000, OldMovie, page, withHash: true, published: f.Now.AddHours(-5));
            var second = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v3.mkv", 4 * Gb + 90_000_000, OldMovie, StaleFixture.Page + "201", withHash: true, published: f.Now.AddHours(-4));
            var strms = f.AllStrms().Count();
            await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "no_replacement" && (entry.Message ?? string.Empty).Contains("поставити її на місце старої не вдалося"), "refusal: the engine's refusal ends in no_replacement with the reason");
            check(f.Downloads == 1 && !f.Server.ContainsKey(first) && !f.Server.ContainsKey(second), "refusal: the next candidate is not even downloaded, and the new torrent is taken back out");
            check(f.Server.ContainsKey(oldHash) && File.ReadAllText(strm) == text && f.AllStrms().Count() == strms && f.Engine.GetManifestEntry(oldHash) != null && f.Engine.GetManifestEntry(first) == null && f.Engine.GetManifestEntry(second) == null, "refusal: nothing added, nothing deleted");
            check(entry.NextCheckUtc == f.Now.AddHours(24), "refusal: the next look is in a day, not in an hour");
        }

        // a write error is temporary: back in an hour
        using (var f = new StaleFixture())
        {
            var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb, OldMovie);
            f.Grab(oldHash, page, OldMovie, 4 * Gb);
            f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 50_000_000, OldMovie, page, withHash: true, published: f.Now.AddHours(-5));
            var dir = Path.GetDirectoryName(strm)!;
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                await f.Run();
            }
            finally
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var entry = f.Entry(oldHash);
            check(entry.State == "no_replacement" && entry.NextCheckUtc == f.Now.AddHours(1), "refusal/temporary: a write error is tried again in an hour");
            check(f.Server.ContainsKey(oldHash) && StaleFixture.HashOf(strm) == oldHash, "refusal/temporary: the old one is untouched");
        }
    }

    private static async Task SeriesRace(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var oldHash = await f.HaveSeries("A", "Example Show (S2E1) (2026) WEB-DL 1080p", 2, 1, 1);
        var newHash = f.OfferSeries("N", "Example Show (S2E1-3) (2026) WEB-DL 1080p", 2, 1, 3, "https://forum.example/serial-example-show-s2e1-3-2026-t=234567.html", 3 * Gb, published: f.Now.AddDays(-1));
        await f.Run();
        f.Now = f.Now.AddHours(25);
        var dirsBefore = Directory.GetDirectories(Path.Combine(f.Config.MediaRootPath, "shows")).Length;
        FullSyncReport? during = null;
        f.OnUpload = async _ => during = await f.Engine.FullSyncAsync(f.Server.Keys.Select(f.Torrent).ToList());
        await f.Run();
        check(during is { SkippedNotReady: 1, Failed: 0 }, "race/stale series: a full sync between the upload and the placement skips the new torrent");
        check(f.Entry(oldHash).State == "replaced" && f.Strm().Count == 3 && f.Strm().Values.All(h => h == newHash), "race/stale series: the season is replaced in its own folder");
        check(Directory.GetDirectories(Path.Combine(f.Config.MediaRootPath, "shows")).Length == dirsBefore && !f.Engine.IsPlacementReserved(newHash), "race/stale series: no second series folder appeared, the reservation is released");
    }

    private sealed class HookHandler : DelegatingHandler
    {
        public Func<Task>? Hook;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri?.AbsolutePath == "/torrent/upload" && Hook != null) await Hook();
            return response;
        }
    }

    private sealed class HookFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _f;
        private readonly Func<Task> _hook;
        public HookFactory(HttpMessageHandler f, Func<Task> hook) { _f = f; _hook = hook; }
        public HttpClient CreateClient(string name) => new(new HookHandler { InnerHandler = _f, Hook = _hook }, false);
    }

    // The engine's client, with a hook that runs after the engine took an uploaded torrent (the moment a full sync may come in).
    private static TorrClientService HookedClient<T>(T f, MediaBrowser.Common.Configuration.IApplicationPaths paths, Func<Task> hook) where T : HttpMessageHandler, IHttpClientFactory => new(
        NullLogger<TorrClientService>.Instance, new HookFactory(f, hook),
        new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, f, paths), paths);

    private static async Task SeriesServicesRace(Action<bool, string> check)
    {
        // the new-episodes service replacing a season in place
        using (var f = new SeriesFixture())
        {
            var plain = f.Client;
            FullSyncReport? during = null;
            f.Client = HookedClient(f, f.AppPaths, async () => during = await f.Engine.FullSyncAsync((await plain.ListTorrentsAsync(default))!));
            var service = f.NewService();
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            var newHash = f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3);
            var dirs = Directory.GetDirectories(Path.GetDirectoryName(f.SeriesDir)!).Length;
            await service.RunAsync(false, null, default);
            check(during is { SkippedNotReady: 1, Failed: 0 }, "race/new episodes: a full sync between the upload and the placement skips the new torrent");
            check(f.Strm().Count == 3 && f.Strm().Values.All(h => h == newHash) && Directory.GetDirectories(Path.GetDirectoryName(f.SeriesDir)!).Length == dirs && !f.Engine.IsPlacementReserved(newHash), "race/new episodes: the season is replaced in its folder, no series of its own, the reservation is released");
        }

        // the switch to Ukrainian audio adding a season version
        using (var f = new SeriesFixture())
        {
            var plain = f.Client;
            FullSyncReport? during = null;
            f.Client = HookedClient(f, f.AppPaths, async () => during = await f.Engine.FullSyncAsync((await plain.ListTorrentsAsync(default))!));
            var svc = f.NewUpgrade();
            var oldHash = await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            var oldFiles = f.Strm().Keys.OrderBy(k => k).ToList();
            f.Air(2, 2);
            var ukrHash = f.Offer("U", "Show S02E01-02 1080p UKR", 2, 1, 2);
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), true, "Show", "Show", 2024, f.SeriesDir, null, 4242, 77) };
            svc.NoteAddedWithoutPreferredAudio(oldFiles.Select(k => Path.Combine(f.SeriesDir, k)), "Show S02E01-02 1080p");
            var dirs = Directory.GetDirectories(Path.GetDirectoryName(f.SeriesDir)!).Length;
            await svc.RunAsync(true, default);
            check(during is { SkippedNotReady: 1, Failed: 0 }, "race/ukr season: a full sync between the upload and the placement skips the new torrent");
            check(f.Strm().Values.Contains(ukrHash) && oldFiles.All(k => f.Strm().TryGetValue(k, out var h) && h == oldHash) && Directory.GetDirectories(Path.GetDirectoryName(f.SeriesDir)!).Length == dirs && !f.Engine.IsPlacementReserved(ukrHash), "race/ukr season: the version joins the season's folder, no series of its own, the reservation is released");
        }

        // the switch to Ukrainian audio adding a movie version
        {
            const string Plain = "The Quiver 1999 2160p Remux";
            const string Ukr = "The Quiver 1999 1080p WEB-DL UKR";
            using var f = new Fixture();
            f.ReleaseTitle = Plain;
            var first = await f.Service.AddAsync(603, default);
            var old = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).Single();
            var plain = f.Client;
            FullSyncReport? during = null;
            f.Client = HookedClient(f, f.Paths, async () => during = await f.Engine.FullSyncAsync((await plain.ListTorrentsAsync(default))!));
            var svc = f.NewUpgrade();
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, old, "tt0700603", 603, null) };
            svc.NoteAddedWithoutPreferredAudio(new[] { old }, Plain);
            f.UseTorrent(Fixture.Variant());
            f.ReleaseTitle = Ukr;
            var folder = Path.GetDirectoryName(old)!;
            var dirs = Directory.GetDirectories(f.Root, "*", SearchOption.AllDirectories).Length;
            var report = await svc.RunAsync(true, default);
            var strms = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories);
            check(first.Status == "stream" && report.Added == 1 && during is { SkippedNotReady: 1, Failed: 0 }, "race/ukr movie: a full sync between the upload and the placement skips the new torrent");
            check(strms.Length == 2 && Directory.GetFiles(folder, "*.strm").Length == 2 && Directory.GetDirectories(f.Root, "*", SearchOption.AllDirectories).Length == dirs, "race/ukr movie: the version is a second .strm of the same movie, no folder of its own");
        }
    }

    // A healthy torrent is looked at less and less often while its page keeps being seen; a miss starts over.
    private static async Task SeenStreakRuns(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (hash, _) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb, OldMovie);
        f.Grab(hash, StaleFixture.Page + "200", OldMovie, 4 * Gb);
        SeenOffer(f, hash, StaleFixture.Page + "200", OldMovie, 4 * Gb);
        var seen = f.Offers.ToList();

        async Task<(int Streak, double Hours)> Look()
        {
            await f.Run();
            var e = f.Entry(hash);
            return (e.SeenStreak, (e.NextCheckUtc!.Value - f.Now).TotalHours);
        }

        var one = await Look();
        check(one.Streak == 1 && one.Hours == 24, "seen streak: seen once, the next look is in the usual interval");
        f.Now = f.Now.AddHours(24);
        var two = await Look();
        check(two.Streak == 2 && two.Hours == 48, "seen streak: seen twice in a row, the next look is in twice the interval");
        f.Now = f.Now.AddHours(48);
        var three = await Look();
        check(three.Streak == 3 && three.Hours == 96, "seen streak: seen three times, four times the interval");
        f.Now = f.Now.AddHours(96);
        var four = await Look();
        check(four.Streak == 4 && four.Hours == 96, "seen streak: and it stays at four times");

        f.Offers.Clear();
        f.OfferFiller("https://tracker.example/t9001");
        f.Now = f.Now.AddHours(96);
        await f.Run();
        var missed = f.Entry(hash);
        check(missed.SeenStreak == 0 && missed.MissingCount == 1 && missed.State == "suspect", "seen streak: a missing page resets the streak");
        f.Offers.Clear();
        f.Offers.AddRange(seen);
        f.Now = missed.NextCheckUtc!.Value;
        var back = await Look();
        check(back.Streak == 1 && back.Hours == 24, "seen streak: and the intervals start over from the usual one");
    }
}
