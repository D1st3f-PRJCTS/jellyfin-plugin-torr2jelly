using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Stale releases (ReleaseOrigins, StaleSignals, the grab memory's origin, the engine probe client, search links and the
/// new settings). Everything here is synthetic: example hosts, made-up titles and hashes.
/// </summary>
public static class StaleReleaseTests
{
    private static string H(char c) => new(c, 40);

    private static TorrentSearchResult Listing(string indexer, string url, long size, string? hash = null, string title = "Example Show (S2E1) (2026) WEB-DL 1080p", DateTime? published = null, int seeders = 5) =>
        new() { Indexer = indexer, DetailsUrl = url, Size = size, InfoHash = hash ?? string.Empty, Title = title, PublishDate = published, Seeders = seeders, Id = Guid.NewGuid().ToString("N"), IdIsGenerated = true };

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t2j-stale-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    private static IApplicationPaths PathsOf(string data)
    {
        var paths = System.Reflection.DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)paths).Handler = (m, _) => m.Name == "get_DataPath" ? data : m.Name.StartsWith("get_", StringComparison.Ordinal) ? data : null;
        return paths;
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        Links(check);
        Store(check);
        GrabMemory(check);
        Classification(check);
        Observing(check);
        Recognizing(check);
        Verdicts(check);
        Worse(check);
        Settings(check);
        await StaleReleaseFlowTests.RunAsync(check);
    }

    // ---------------------------------------------------------------- 1. links
    private static void Links(Action<bool, string> check)
    {
        var token = new string('a', 32);
        check(ReleaseOrigins.CleanDetailsUrl($"https://unit3d.example/torrents/download/34567.{token}") == "https://unit3d.example/torrents/download/34567", "origins: a token glued to a path segment is cut off");
        var cleaned = ReleaseOrigins.CleanDetailsUrl("https://tracker.example/details?id=5&apikey=SECRET1&passkey=SECRET2&rsskey=SECRET3&token=SECRET4&ApiKey=SECRET5#frag");
        check(cleaned == "https://tracker.example/details?id=5", "origins: apikey, passkey, rsskey and token (any case) are dropped from the query, the fragment too");
        check(ReleaseOrigins.CleanDetailsUrl("https://tracker.example/t123456#post-9") == "https://tracker.example/t123456", "origins: a fragment alone is dropped");
        check(ReleaseOrigins.CleanDetailsUrl(null) == null && ReleaseOrigins.CleanDetailsUrl(" ") == null && ReleaseOrigins.CleanDetailsUrl("magnet:?xt=urn:btih:abc") == null && ReleaseOrigins.CleanDetailsUrl("ftp://tracker.example/t1") == null && ReleaseOrigins.CleanDetailsUrl("not a link") == null,
            "origins: anything that is not an http(s) link gives null");

        check(ReleaseOrigins.TopicKey("https://tracker.example/t123456") == "tracker.example/123456", "topic key: /t123456");
        var seoShort = ReleaseOrigins.TopicKey("https://forum.example/serial-example-show-s2e1-t=234567.html");
        var seoLong = ReleaseOrigins.TopicKey("https://forum.example/serial-example-show-s2e1-3-2026-web-dl-1080p-t=234567.html");
        check(seoShort == "forum.example/234567" && seoLong == seoShort, "topic key: the SEO links of one topic (title changed) give one key");
        check(ReleaseOrigins.TopicKey("https://forum.example/viewtopic.php?t=123") == "forum.example/123", "topic key: viewtopic.php?t=123");
        check(ReleaseOrigins.TopicKey("https://forum.example/viewtopic.php?t=123&apikey=SECRET") == "forum.example/123", "topic key: a key in the link never reaches the topic key");
        check(ReleaseOrigins.TopicKey("https://unit3d.example/torrents/34567") == "unit3d.example/34567", "topic key: a numbered torrent page");
        check(ReleaseOrigins.TopicKey("https://www.tracker.example/t5") == "tracker.example/5", "topic key: www. is dropped");
        check(ReleaseOrigins.TopicKey("https://TRACKER.example/t0005") == "tracker.example/5", "topic key: the host is lower-cased and leading zeros go");
        check(ReleaseOrigins.TopicKey("https://tracker.example/") == null && ReleaseOrigins.TopicKey("https://tracker.example") == null, "topic key: a root without a number is no page of its own");
        check(ReleaseOrigins.TopicKey(null) == null && ReleaseOrigins.TopicKey("garbage") == null, "topic key: null and garbage give null");
        check(ReleaseOrigins.TopicKey("https://tracker.example/details.php?id=77") == "tracker.example/77", "topic key: an id parameter tells a page apart");

        var withLink = new TorrentSearchResult { DetailsUrl = "https://tracker.example/t9", Id = "https://elsewhere.example/t1" };
        check(ReleaseOrigins.TopicKeyOf(withLink) == "tracker.example/9", "topic key of a result: the details link first");
        var guidOnly = new TorrentSearchResult { Id = "https://tracker.example/viewtopic.php?t=44", IdIsGenerated = false };
        check(ReleaseOrigins.TopicKeyOf(guidOnly) == "tracker.example/44", "topic key of a result: else its id when that is a lasting link");
        var generated = new TorrentSearchResult { Id = "https://tracker.example/viewtopic.php?t=44", IdIsGenerated = true };
        check(ReleaseOrigins.TopicKeyOf(generated) == null, "topic key of a result: a made-up id is no page");
        var topic = ReleaseOrigins.TopicOf(new TorrentSearchResult { Indexer = "Example", DetailsUrl = "https://tracker.example/t9", Title = "A", Size = 5, InfoHash = H('A'), PublishDate = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) })!;
        check(topic.Key == "tracker.example/9" && topic.Indexer == "Example" && topic.Size == 5 && topic.InfoHash == H('a') && topic.PublishedUtc != null, "topic of a result: indexer, key, size, normalised hash, date");
        check(ReleaseOrigins.TopicOf(new TorrentSearchResult { Title = "No page" }) == null, "topic of a result: none without a page");
    }

    // ---------------------------------------------------------------- 1b. the store
    private static void Store(Action<bool, string> check)
    {
        using var dir = new TempDir();
        var t0 = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var origins = new ReleaseOrigins(dir.Path, NullLogger.Instance) { Clock = () => t0 };
        var hash = H('1');
        origins.Record(Listing("Example", "https://tracker.example/t100?passkey=SECRET", 5_000_000_000), hash);
        origins.Record(Listing("Example", "https://tracker.example/t100", 5_000_000_000), hash.ToUpperInvariant());
        var got = origins.Get(hash)!;
        check(got.Topics.Count == 1 && got.Topics[0].Key == "tracker.example/100" && got.Source == ReleaseOrigin.SourceGrab && got.RecordedUtc == t0, "store: the page of a downloaded torrent is recorded once, as a grab");
        origins.Record(Listing("Other", "https://forum.example/viewtopic.php?t=7", 5_000_000_000), hash);
        check(origins.Get(hash)!.Topics.Count == 2, "store: another page of the same torrent is added");
        origins.Record(Listing("Example", "https://tracker.example/t101", 1), "not a hash");
        origins.Record(new TorrentSearchResult { Title = "No page" }, H('2'));
        check(origins.Count == 1, "store: a bad hash or a result without a page records nothing");

        var again = new ReleaseOrigins(dir.Path, NullLogger.Instance) { Clock = () => t0 };
        var reread = again.Get(hash)!;
        check(reread.Topics.Select(t => t.Key).OrderBy(k => k).SequenceEqual(new[] { "forum.example/7", "tracker.example/100" }) && reread.Topics.All(t => t.Size == 5_000_000_000), "store: the pages survive a new instance (restart)");
        var file = File.ReadAllText(Path.Combine(dir.Path, "torr2jelly", "release-origins.json"));
        check(!file.Contains("SECRET", StringComparison.Ordinal) && !file.Contains("passkey", StringComparison.OrdinalIgnoreCase), "store: nothing secret reaches the file");

        var bootstrap = new ReleaseOrigin { Source = ReleaseOrigin.SourceBootstrap, RecordedUtc = t0, Topics = { new ReleaseTopic { Indexer = "Example", Key = "tracker.example/5" } } };
        origins.Set(H('3'), bootstrap);
        origins.Record(Listing("Example", "https://tracker.example/t5", 9), H('3'));
        check(origins.Get(H('3'))!.Source == ReleaseOrigin.SourceGrab, "store: what a download says replaces what a search recognised");

        // Prune: only what the engine does not hold and is a week old.
        origins.Clock = () => t0.AddDays(6);
        check(origins.Prune(_ => false) == 0 && origins.Count == 2, "prune: nothing younger than a week goes");
        origins.Clock = () => t0.AddDays(8);
        check(origins.Prune(h => h == hash) == 1 && origins.Get(hash) != null && origins.Get(H('3')) == null, "prune: a week-old record goes only when the engine does not hold the torrent");
        check(origins.Prune(_ => true) == 0 && origins.Count == 1, "prune: a held torrent is kept however old");
        check(new ReleaseOrigins(dir.Path, NullLogger.Instance).Count == 1, "prune: the pruned file is what a new instance reads");

        origins.Remove(hash);
        check(origins.Get(hash) == null && origins.Get("nonsense") == null, "store: Remove forgets, an unknown hash gives null");
    }

    private static void GrabMemory(Action<bool, string> check)
    {
        using var dir = new TempDir();
        var origins = new ReleaseOrigins(dir.Path, NullLogger.Instance);
        var memory = new TorrentGrabMemory(PathsOf(dir.Path), NullLogger<TorrentGrabMemory>.Instance, origins);
        var metadata = TorrentMetadata.Read(Fixture.Single("Sample.Movie.2020.mkv"))!;
        var release = Listing("Example", "https://tracker.example/t300", 900000000, title: "Sample Movie (2020) 1080p");
        memory.Remember(release, metadata, rejection: null, mainBytes: 900000000);
        check(origins.Get(metadata.Hash)?.Topics.Single().Key == "tracker.example/300", "grab memory: a torrent its files did not refuse records its page");

        var refused = TorrentMetadata.Read(Fixture.Single("Sample.Other.2021.mkv"))!;
        memory.Remember(Listing("Example", "https://tracker.example/t301", 900000000), refused, rejection: "unsafe_files");
        check(origins.Get(refused.Hash) == null, "grab memory: a refused torrent records no page");

        var plain = new TorrentGrabMemory(PathsOf(dir.Path), NullLogger<TorrentGrabMemory>.Instance);
        plain.Remember(release, metadata, null);
        check(plain.Recall(release) != null, "grab memory: works without a store of pages");
    }

    // ---------------------------------------------------------------- 2. tracker answers
    private static void Classification(Action<bool, string> check)
    {
        check(StaleSignals.Classify("Torrent not registered, info_hash = " + H('a')) == StaleSignals.Unregistered, "classify: 'not registered, info_hash = ...'");
        check(StaleSignals.Classify("Torrent not registered with this tracker.") == StaleSignals.Unregistered, "classify: 'not registered with this tracker'");
        check(StaleSignals.Classify("Torrent frozen and cannot be downloaded") == StaleSignals.Frozen, "classify: frozen");
        check(StaleSignals.Classify("You do not have permission to access a PENDING In Moderation torrent.") == StaleSignals.Pending, "classify: in moderation is pending");
        foreach (var other in new[] { "timeout", "connection closed", "not in private_tracker_hosts", "host not resolved", "", "   " })
        {
            check(StaleSignals.Classify(other) == null, "classify: '" + other + "' says nothing about the torrent");
        }

        check(StaleSignals.Classify(null) == null, "classify: null is nothing");
        check(StaleSignals.Classify("Torrent deleted by the uploader") == StaleSignals.Frozen, "classify: 'torrent' with 'deleted' is a dead one");
        check(StaleSignals.Classify("Торрент не зареєстрований на цьому трекері") == StaleSignals.Unregistered, "classify: Ukrainian wording");

        const long at = 1_700_000_000;
        TorrTrackerStatus S(bool ok, string? error, int fails, long when = at) => new() { Host = "tracker.example", Ok = ok, Error = error, Fails = fails, At = when };
        check(StaleSignals.Summarize(new[] { S(false, "Torrent not registered", 4), S(true, null, 0) })!.Verdict == null, "summarize: one tracker that answers fine means no verdict");
        check(StaleSignals.Summarize(new[] { S(false, "Torrent not registered", 4), S(true, null, 0) })!.AnyOk, "summarize: and says so");
        var dead = StaleSignals.Summarize(new[] { S(false, "Torrent not registered with this tracker.", 2) })!;
        check(dead.Verdict == StaleSignals.Unregistered && dead.Fails == 2 && !dead.AnyOk && dead.AtUtc == DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime, "summarize: only unregistered with fails=2");
        check(StaleSignals.Summarize(new List<TorrTrackerStatus>()) == null && StaleSignals.Summarize(null) == null, "summarize: an empty list says nothing");
        check(StaleSignals.Summarize(new[] { S(false, "Torrent not registered", 3, 0) }) == null, "summarize: a tracker that never answered (at=0) says nothing");
        var strongest = StaleSignals.Summarize(new[] { S(false, "PENDING in moderation", 1), S(false, "Torrent frozen", 1), S(false, "Torrent not registered", 5) })!;
        check(strongest.Verdict == StaleSignals.Unregistered && strongest.Fails == 5, "summarize: the strongest verdict wins, with its own fails");
        var network = StaleSignals.Summarize(new[] { S(false, "connection closed", 3) })!;
        check(network.Verdict == null && network.Message == "connection closed" && !network.AnyOk, "summarize: a network error is no verdict, its message is kept");
        check(StaleSignals.Summarize(new[] { S(false, "Torrent not registered", 0) })!.Fails == 1, "summarize: a verdict counts at least one fail");
    }

    // ---------------------------------------------------------------- 2. what a search shows
    private static void Observing(Action<bool, string> check)
    {
        var hash = H('a');
        const string Key = "tracker.example/100";
        const long Size = 5_000_000_000;
        ReleaseOrigin Origin(DateTime? published = null) => new() { Topics = { new ReleaseTopic { Indexer = "Example", Key = Key, Size = Size, PublishedUtc = published } } };
        var page = "https://tracker.example/t100";

        var same = StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", page, Size, seeders: 7) });
        check(same.Seen == 1 && same.Replaced == 0 && same.Missing == 0 && same.SeenSeeders == 7, "observe: the same page and size is seen, with its seeders");
        check(StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", page, Size + 100_000) }).Seen == 1, "observe: a size off by listing rounding is still the same torrent");

        var resized = StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", page, Size * 2) });
        check(resized.Seen == 0 && resized.Replaced == 1 && !resized.ReplacedExact && resized.Replacement != null, "observe: the same page with another size is replaced, not exact");
        var otherHash = StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", page, Size, H('b')) });
        check(otherHash.Replaced == 1 && otherHash.ReplacedExact, "observe: the same page with another info-hash is replaced, exact");
        var sameHash = StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", page, Size * 2, hash.ToUpperInvariant()) });
        check(sameHash.Seen == 1 && sameHash.Replaced == 0, "observe: the torrent's own info-hash on the page wins over a size");

        var older = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var missing = StaleSignals.Observe(Origin(older), hash, new[] { Listing("Example", "https://tracker.example/t999", 1, published: older.AddDays(-5)) });
        check(missing.Missing == 1 && missing.Inconclusive == 0 && missing.Seen == 0, "observe: no page, but the indexer showed a release older than it, is missing");
        check(StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", "https://tracker.example/t999", 1) }).Missing == 1, "observe: a short answer from the indexer shows every page it has");

        check(StaleSignals.Observe(Origin(), hash, Array.Empty<TorrentSearchResult>()).Inconclusive == 1, "observe: an indexer that gave nothing is inconclusive");
        check(StaleSignals.Observe(Origin(), hash, new[] { Listing("Another", "https://tracker.example/t999", 1) }).Inconclusive == 1, "observe: another indexer's answer says nothing of this page");
        var cut = Enumerable.Range(0, 40).Select(i => Listing("Example", "https://tracker.example/t" + (2000 + i), 1, published: older.AddDays(10 + i))).ToList();
        check(StaleSignals.Observe(Origin(older), hash, cut).Inconclusive == 1, "observe: a long answer that only reaches newer releases may simply not reach the page");

        var elsewhere = StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", "https://forum.example/viewtopic.php?t=7", Size, hash) });
        check(elsewhere.NewTopics.Count == 1 && elsewhere.NewTopics[0].Key == "forum.example/7" && elsewhere.Missing == 1, "observe: another page with our info-hash is a new topic to watch");
        check(StaleSignals.Observe(Origin(), hash, new[] { Listing("Example", page, Size, hash) }).NewTopics.Count == 0, "observe: a known page is not a new topic");
    }

    private static void Recognizing(Action<bool, string> check)
    {
        var hash = H('a');
        const long Size = 5_000_000_000;
        const string Title = "Example Show (S2E1) (2026) WEB-DL 1080p";
        var byHash = StaleSignals.Recognize(hash, Title, Size, new[] { Listing("Example", "https://tracker.example/t1", 123, hash), Listing("Example", "https://tracker.example/t2", Size) });
        check(byHash.Select(t => t.Key).SequenceEqual(new[] { "tracker.example/1" }), "recognize: by info-hash (a listing of the torrent's size without a hash is not taken then)");

        var cross = StaleSignals.Recognize(hash, Title, Size, new[]
        {
            Listing("Example", "https://tracker.example/t1", 7_000_000_000, hash),
            Listing("Other", "https://forum.example/viewtopic.php?t=9", 7_000_000_000),
            Listing("Other", "https://forum.example/viewtopic.php?t=10", 7_000_000_001)
        });
        check(cross.Select(t => t.Key).OrderBy(k => k).SequenceEqual(new[] { "forum.example/9", "tracker.example/1" }), "recognize: a cross-post without a hash of exactly the same size is the same torrent");

        var near = StaleSignals.Recognize(hash, Title, Size, new[] { Listing("Example", "https://tracker.example/t3", Size + 1_000_000, title: "Example.Show.S2E1.2026.WEB-DL.1080p") });
        check(near.Single().Key == "tracker.example/3", "recognize: a size within 0.03% with the same name");
        var tooFar = StaleSignals.Recognize(hash, "Sample Movie (2020) 1080p", Size, new[] { Listing("Example", "https://tracker.example/t3", Size + 10_000_000, title: "Sample Movie (2020) 1080p") });
        check(tooFar.Count == 0, "recognize: a size 0.2% off is not the torrent's");
        var unnamed = StaleSignals.Recognize(hash, "Something Else (2020)", Size, new[] { Listing("Example", "https://tracker.example/t3", Size + 1_000_000, title: "Completely Different Name") });
        check(unnamed.Single().Key == "tracker.example/3", "recognize: a single listing of about the torrent's size is taken even under another name");
        var ambiguous = StaleSignals.Recognize(hash, "Something Else (2020)", Size, new[]
        {
            Listing("Example", "https://tracker.example/t3", Size + 1_000_000, title: "Completely Different Name"),
            Listing("Example", "https://tracker.example/t4", Size + 50_000_000, title: "Another Different Name")
        });
        check(ambiguous.Count == 0, "recognize: two listings of about that size and neither named like it is no recognition");
        var named = StaleSignals.Recognize(hash, Title, Size, new[]
        {
            // Both within the listing's rounding of the torrent's size (0.03%).
            Listing("Example", "https://tracker.example/t3", Size + 500_000, title: "Completely Different Name"),
            Listing("Example", "https://tracker.example/t4", Size + 1_000_000, title: Title)
        });
        check(named.Single().Key == "tracker.example/4", "recognize: the listing that carries the torrent's name wins");

        // A season release re-uploaded under the same topic: the listing is bigger, newer, named like the season.
        var added = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var later = Listing("Example", "https://tracker.example/t5", Size * 2, title: "Example Show (S2E1-3) (2026) WEB-DL 1080p", published: added.AddDays(2));
        var season = StaleSignals.Recognize(hash, Title, Size, new[] { later }, added);
        check(season.Count == 1 && season[0].Key == "tracker.example/5" && season[0].Size == Size && season[0].Title == Title && season[0].InfoHash == null && season[0].PublishedUtc == null,
            "recognize: the same season release at a later moment is recorded with the torrent's own size and name");
        var oldListing = Listing("Example", "https://tracker.example/t5", Size * 2, title: "Example Show (S2E1-3) (2026) WEB-DL 1080p", published: added.AddDays(-2));
        check(StaleSignals.Recognize(hash, Title, Size, new[] { oldListing }, added).Count == 0, "recognize: a listing published before the torrent was added is no later moment");
        check(StaleSignals.Recognize(hash, Title, Size, new[] { oldListing }).Count == 0 && StaleSignals.Recognize(hash, Title, Size, new[] { later }).Count == 0,
            "recognize: without the time the torrent was added no listing counts as a later moment");
        check(StaleSignals.Recognize(hash, null, Size, new[] { later }, added).Count == 0, "recognize: a nameless torrent cannot be recognised as a later release");

        check(StaleSignals.SameReleaseLater("Example Show (S2E1) (2026) WEB-DL 1080p", "Example Show (S2E1-3) (2026) WEB-DL 1080p"), "same release later: the counter grows");
        check(!StaleSignals.SameReleaseLater("Example Show (S4) (2025) WEB-DL 1080p", "Example Show (S5) (2026) WEB-DL 1080p"), "same release later: another season and year is another release");
        check(!StaleSignals.SameReleaseLater("Example Show (S2E1) (2026) WEB-DL 1080p", "Example Show (S2E1-3) (2026) WEB-DL 720p"), "same release later: another picture is another release");
        check(!StaleSignals.SameReleaseLater("Example Show (S2E1) (2026) WEB-DL 1080p", "Example Show (S3E1) (2026) WEB-DL 1080p"), "same release later: another season is another release");
        check(!StaleSignals.SameReleaseLater("Sample Movie (2020) BDRip 1080p", "Sample Movie (2020) BDRip 1080p"), "same release later: never for a name without a season");
        check(!StaleSignals.SameReleaseLater(null, "Example Show (S2E1) (2026) WEB-DL 1080p") && !StaleSignals.SameReleaseLater("Example Show (S2E1) (2026)", null), "same release later: null names are nothing");
    }

    // ---------------------------------------------------------------- 2. the verdict
    private static void Verdicts(Action<bool, string> check)
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        StaleEntryDto Entry(Action<StaleEntryDto> set) { var e = new StaleEntryDto { Hash = H('a') }; set(e); return e; }
        StaleSignals.Verdict V(Action<StaleEntryDto> set) => StaleSignals.Evaluate(Entry(set), now);

        var healthy = V(_ => { });
        check(!healthy.Stale && !healthy.Suspect && healthy.Signals.Count == 0, "verdict: nothing wrong is neither stale nor suspect");

        var missingOnce = V(e => { e.MissingCount = 1; e.MissingSinceUtc = now; });
        check(!missingOnce.Stale && missingOnce.Suspect && missingOnce.Signals.Contains(StaleSignals.SignalMissing), "verdict: missing once is suspect");
        var replacedOnce = V(e => e.ReplacedCount = 1);
        check(!replacedOnce.Stale && replacedOnce.Suspect && replacedOnce.Signals.Contains(StaleSignals.SignalReuploaded), "verdict: replaced once, not exact, is suspect");
        var trackerOnce = V(e => { e.TrackerVerdict = StaleSignals.Unregistered; e.TrackerFails = 1; });
        check(!trackerOnce.Stale && trackerOnce.Suspect && trackerOnce.Signals.Contains(StaleSignals.SignalTrackerUnregistered), "verdict: the tracker not knowing it once is suspect");
        check(V(e => { e.MissingCount = 1; e.ReplacedCount = 1; e.TrackerVerdict = StaleSignals.Unregistered; e.TrackerFails = 1; }) is { Stale: false, Suspect: true }, "verdict: three weak signals at once are still not stale");

        void Dead(StaleEntryDto e, string verdict, int fails, double hoursAgo, double? lastHoursAgo = null) { e.TrackerVerdict = verdict; e.TrackerFails = fails; e.TrackerFirstFailUtc = now.AddHours(-hoursAgo); e.TrackerAtUtc = now.AddHours(-(lastHoursAgo ?? 0)); }
        check(V(e => Dead(e, StaleSignals.Unregistered, 2, 7)) is { Stale: true } && V(e => Dead(e, StaleSignals.Frozen, 3, 30)).Stale, "verdict: the tracker saying it twice, hours apart, is stale (unregistered, frozen)");
        var tooSoon = V(e => Dead(e, StaleSignals.Unregistered, 2, 1));
        check(!tooSoon.Stale && tooSoon.Suspect, "verdict: twice within hours is a tracker hiccup, only suspect");
        check(!V(e => { e.TrackerVerdict = StaleSignals.Unregistered; e.TrackerFails = 5; }).Stale, "verdict: without a known first failure the tracker's word is not confirmed");
        check(StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Unregistered, 2, 6)), now) && !StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Unregistered, 2, 5.9)), now)
              && !StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Unregistered, 1, 50)), now) && !StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Pending, 4, 50)), now),
            "verdict: TrackerConfirmed needs fails >= 2, six hours since the first one, and unregistered/frozen");
        // the span that counts is from the first failure to the LAST answer, not to now
        check(!StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Unregistered, 2, 10, 10 - 1.0 / 6)), now.AddHours(30)), "verdict: two answers ten minutes apart and then silence confirm nothing, however late it is");
        var hiccup = StaleSignals.Evaluate(Entry(e => Dead(e, StaleSignals.Unregistered, 2, 10, 10 - 1.0 / 6)), now.AddHours(30));
        check(!hiccup.Stale && hiccup.Suspect, "verdict: and the torrent is only suspect");
        check(!StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Unregistered, 2, 10, 4.1)), now), "verdict: last answer 5.9 hours after the first is not confirmed");
        check(StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Unregistered, 2, 10, 4)), now), "verdict: last answer exactly 6 hours after the first is confirmed");
        check(StaleSignals.TrackerConfirmed(Entry(e => Dead(e, StaleSignals.Frozen, 2, 30, 0)), now.AddHours(100)) && !StaleSignals.TrackerConfirmed(Entry(e => { Dead(e, StaleSignals.Unregistered, 2, 10, 0); e.TrackerAtUtc = null; }), now), "verdict: a later 'now' changes nothing; without a last answer there is no confirmation");
        var pending = V(e => { e.TrackerVerdict = StaleSignals.Pending; e.TrackerFails = 9; e.TrackerFirstFailUtc = now.AddDays(-3); });
        check(!pending.Stale && !pending.Suspect && pending.Signals.Contains(StaleSignals.SignalTrackerPending), "verdict: a torrent in moderation is shown as a signal but is neither stale nor suspect");
        check(V(e => e.ReplacedCount = 2).Stale, "verdict: replaced in two checks is stale");
        check(V(e => { e.ReplacedCount = 1; e.ReplacedExact = true; }).Stale, "verdict: replaced once, exact, is stale");

        var staleMissing = V(e => { e.MissingCount = 3; e.MissingSinceUtc = now.AddHours(-49); e.ZeroSeedersSinceUtc = now.AddDays(-8); });
        check(staleMissing.Stale && staleMissing.Signals.Contains(StaleSignals.SignalNoSeeders), "verdict: missing three times over 48 hours with the trackers reporting no seeders for a week is stale");
        check(V(e => { e.MissingCount = 3; e.MissingSinceUtc = now.AddHours(-49); e.LastSeenSeeders = 0; }) is { Stale: false, Suspect: true }, "verdict: seeders seen as 0 in a search are not 'no seeders' (only the trackers' own answers count)");
        check(V(e => { e.MissingCount = 3; e.MissingSinceUtc = now.AddHours(-49); e.ZeroSeedersSinceUtc = now.AddDays(-2); }) is { Stale: false, Suspect: true }, "verdict: no seeders for two days is not yet no_seeders");
        check(V(e => { e.MissingCount = 3; e.MissingSinceUtc = now.AddHours(-49); }) is { Stale: false, Suspect: true }, "verdict: only missing is suspect");
        check(V(e => { e.MissingCount = 3; e.MissingSinceUtc = now.AddHours(-10); e.ZeroSeedersSinceUtc = now.AddDays(-8); }) is { Stale: false, Suspect: true }, "verdict: missing three times in under 48 hours is not enough");
        check(V(e => { e.MissingCount = 2; e.MissingSinceUtc = now.AddHours(-70); e.ZeroSeedersSinceUtc = now.AddDays(-8); }) is { Stale: false, Suspect: true }, "verdict: missing twice is not enough");
        check(V(e => { e.MissingCount = 3; e.MissingSinceUtc = now.AddHours(-49); Dead(e, StaleSignals.Frozen, 1, 1); }).Stale, "verdict: missing for long plus the tracker once is stale");
        check(V(e => e.ZeroSeedersSinceUtc = now.AddDays(-8)) is { Stale: false, Suspect: true }, "verdict: nobody seeding for a week alone is only suspect");
    }

    private static void Worse(Action<bool, string> check)
    {
        bool Worse(string old, string candidate) => StaleSignals.IsWorse(ReleaseLabels.Parse(old, 0), ReleaseLabels.Parse(candidate, 0));
        check(Worse("Sample Movie (2020) 2160p WEB-DL", "Sample Movie (2020) 1080p WEB-DL"), "worse: 2160p to 1080p");
        check(Worse("Sample Movie (2020) 2160p HDR10 WEB-DL", "Sample Movie (2020) 2160p WEB-DL"), "worse: HDR to SDR");
        check(Worse("Sample Movie (2020) 1080p Remux", "Sample Movie (2020) 1080p WEBRip"), "worse: Remux to WEBRip");
        check(Worse("Sample Movie (2020) 1080p WEB-DL", "Sample Movie (2020) 1080p WEBRip"), "worse: WEB-DL to WEBRip");
        check(!Worse("Sample Movie (2020) 1080p WEB-DL", "Sample Movie (2020) 1080p WEB-DL"), "not worse: the same picture");
        check(!Worse("Sample Movie (2020) 1080p WEB-DL", "Sample Movie (2020) 2160p WEB-DL"), "not worse: a better resolution");
        check(!Worse("Sample Movie (2020) 1080p WEBRip", "Sample Movie (2020) 1080p WEB-DL"), "not worse: a better source");
        check(!Worse("Sample Movie (2020)", "Sample Movie (2020) 1080p"), "not worse: an unknown old picture");
        check(!Worse("Sample Movie (2020) 1080p WEB-DL", "Sample Movie (2020)"), "not worse: an unknown new picture");
        check(!Worse("Sample Movie (2020) 1080p", "Sample Movie (2020) 1080p HDR10"), "not worse: HDR where there was none");
    }

    // ---------------------------------------------------------------- 6. settings
    private static void Settings(Action<bool, string> check)
    {
        var defaults = new PluginConfiguration();
        check(defaults.StaleCheckEnabled && defaults.StaleCheckIntervalHours == 24 && defaults.StaleSearchesPerRun == 10 && defaults.StaleReplacementsPerRun == 3 && defaults.NotifyStaleReleases, "settings: the stale-release defaults");

        PluginConfiguration Merge(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return SettingsMerger.TryMerge(new PluginConfiguration(), doc.RootElement, out var merged, out _) ? merged : throw new Exception("merge refused: " + json);
        }

        check(Merge("{\"StaleCheckIntervalHours\":1}").StaleCheckIntervalHours == 6 && Merge("{\"StaleCheckIntervalHours\":99999}").StaleCheckIntervalHours == 24 * 30 && Merge("{\"StaleCheckIntervalHours\":48}").StaleCheckIntervalHours == 48, "settings: the interval is clamped to 6 hours .. 30 days");
        check(Merge("{\"StaleSearchesPerRun\":0}").StaleSearchesPerRun == 1 && Merge("{\"StaleSearchesPerRun\":999}").StaleSearchesPerRun == 200 && Merge("{\"StaleSearchesPerRun\":40}").StaleSearchesPerRun == 40, "settings: searches per run are clamped to 1..200");
        check(Merge("{\"StaleReplacementsPerRun\":-4}").StaleReplacementsPerRun == 0 && Merge("{\"StaleReplacementsPerRun\":99}").StaleReplacementsPerRun == 20 && Merge("{\"StaleReplacementsPerRun\":0}").StaleReplacementsPerRun == 0, "settings: replacements per run are clamped to 0..20 (0 = only notice)");
        var off = Merge("{\"StaleCheckEnabled\":false,\"NotifyStaleReleases\":false}");
        check(!off.StaleCheckEnabled && !off.NotifyStaleReleases, "settings: the switches are saved");
    }
}
