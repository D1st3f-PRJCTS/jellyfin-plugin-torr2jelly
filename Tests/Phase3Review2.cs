using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

public static partial class Phase3Tests
{
    private const string NfoEnglish = "<episodedetails><fileinfo><streamdetails><audio><language>eng</language></audio></streamdetails></fileinfo></episodedetails>";

    private static async Task RunReview2Async(Action<bool, string> check)
    {
        await AttentionTests(check);
        await SameReleaseTests(check);
        await PlayedTests(check);
        await AnnounceTests(check);
        LoggingTests(check);
        await UseDiskTests(check);
        MarginTests(check);
        MovieFolderTests(check);
    }

    private static string Stat(string root) => Path.Combine(root, "data", "torr2jelly-audio.json");

    private static List<JsonNode> StateItems(SeriesFixture f) => File.Exists(Stat(f.Root))
        ? (JsonNode.Parse(File.ReadAllText(Stat(f.Root)))!["Languages"]!["uk"]!["Items"]!.AsArray().Select(n => n!).ToList()) : new();

    // ---------------------------------------------------------------- other folders of a series, single-season preference
    private static async Task SiblingFolders(Action<bool, string> check)
    {
        using (var f = new SeriesFixture())
        {
            var guard = new WatchedStateGuard(DispatchProxy.Create<ILibraryManager, Proxy>(), DispatchProxy.Create<IUserDataManager, Proxy>(), DispatchProxy.Create<IUserManager, Proxy>(), NullLogger<WatchedStateGuard>.Instance);
            var svc = f.NewUpgrade(guard);
            await f.Have("B1", "Show S02E01-02 1080p", 2, 1, 2);
            var sibling = await f.AddTwinFolder("S1", 1, 1, 2);
            await f.AddTwinFolder("S2", 2, 3, 3); // the same series folder also holds S02E03
            svc.ListLibrary = () => new[] { SeriesEntry(f.SeriesDir), SeriesEntry(sibling) };
            svc.NoteAddedWithoutPreferredAudio(StrmPaths(f), "Show S02E01-02 1080p");
            f.OfferPack("P", "Show S01-S03 1080p UKR", (1, 1, 2), (2, 1, 4), (3, 1, 2));
            var report = await svc.RunAsync(true, default);
            var fresh = ((System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(WatchedStateGuard)
                .GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(guard)!).Keys.Select(Path.GetFileName).ToList();
            var files = f.Strm().Keys.ToList();
            check(report.Added == 1 && files.Any(k => k.Contains("S01E01")) && files.Any(k => k.Contains("S03E02")) && files.Any(k => k.Contains("S02E04")), "sibling folders: a multi-season pack for S02 puts the other seasons' files into the folder too");
            check(fresh.Count == 1 && fresh[0]!.Contains("S02E04"), "sibling folders: MarkFresh gets only the S02 episode that no folder of the series had (not S01, not S03, not the S02E03 another folder holds)");
        }

        // at equal gain a single-season release wins over a multi-season pack
        using (var f = new SeriesFixture())
        {
            var svc = f.NewUpgrade();
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            svc.ListLibrary = () => new[] { SeriesEntry(f.SeriesDir) };
            svc.NoteAddedWithoutPreferredAudio(StrmPaths(f), null);
            f.OfferPack("P", "Show S01-S03 1080p UKR", (1, 1, 2), (2, 1, 2), (3, 1, 2)); // seeded higher, so ranked first
            f.Offer("S", "Show S02E01-02 1080p UKR", 2, 1, 2, seeders: 1);
            await svc.RunAsync(true, default);
            var entry = svc.Status().Single();
            check(entry.State == "added" && entry.ReleaseTitle == "Show S02E01-02 1080p UKR" && f.Downloads == 2, "season pick: at the same coverage the single-season release is taken, not the multi-season pack");
            check(!f.Strm().Keys.Any(k => k.Contains("S01E") || k.Contains("S03E")), "season pick: no other season's files arrive");
        }
    }

    // ---------------------------------------------------------------- Ukrainian audio only as a separate file
    private static async Task ExternalAudioTests(Action<bool, string> check)
    {
        var files = new[] { ("Show.S02E01.mkv", 1001L), ("Show.S02E02.mkv", 1002L), ("Show.S02E01.UKR.mka", 50L) };

        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            var svc = f.NewUpgrade(grabs: Memory(f));
            svc.ListLibrary = () => new[] { SeriesEntry(f.SeriesDir) };
            svc.NoteAddedWithoutPreferredAudio(StrmPaths(f), null);
            f.OfferFiles("X", "Show S02E01-02 1080p UKR", files);
            await svc.RunAsync(true, default);
            var entry = svc.Status().Single();
            var c = entry.Candidates.Single();
            check(entry.State == "waiting" && c.Rejection == "preferred_audio_external_only" && c.RejectionDetail!.Contains(".mka") && f.Uploads == 0 && !c.Picked, "external audio: the Ukrainian switch refuses a release whose Ukrainian is a separate audio file");
            await svc.RunAsync(true, default);
            check(f.Downloads == 1 && svc.Status().Single().Candidates.Single().Rejection == "preferred_audio_external_only", "external audio: the refusal is answered from memory the next time");
        }

        // new episodes: only when Ukrainian is required
        foreach (var required in new[] { true, false })
        {
            using var f = new SeriesFixture();
if (required) { f.Config.PreferredAudioLanguage = "uk"; f.Config.PreferredAudioMode = "required"; }
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.OfferFiles("X", "Show S02E01-03 720p UKR", new[] { ("Show.S02E01.mkv", 1001L), ("Show.S02E02.mkv", 1002L), ("Show.S02E03.mkv", 1003L), ("Show.S02E03.UKR.mka", 50L) });
            var svc = f.NewService();
            await svc.RunAsync(true, null, default);
            var state = svc.Status().Single();
            if (required)
                check(state.Candidates.Single().Rejection == "preferred_audio_external_only" && !state.Candidates.Any(c => c.Picked), "external audio: new episodes with Ukrainian required refuse a release with only a separate Ukrainian file");
            else
                check(state.Candidates.Single().Picked, "external audio: with Ukrainian merely preferred the release is taken");
        }

        // a movie add
        var movieFiles = MultiFile("Pack", ("The.Quiver.1999.mkv", 900000000), ("The.Quiver.1999.UKR.mka", 5000));
        using (var f = new Fixture())
        {
            var cfg = Plugin.Instance!.Configuration;
            cfg.PreferredAudioLanguage = "uk"; cfg.PreferredAudioMode = "required";
            f.UseTorrent(movieFiles);
            var result = await f.Service.AddAsync(603, default);
            check(result.Status == "placeholder" && result.Rejections.Contains("preferred_audio_external_only") && f.Uploads == 0, "external audio: a movie add with Ukrainian required refuses a separate Ukrainian audio file");
        }

        using (var f = new Fixture())
        {
            f.UseTorrent(movieFiles);
            var result = await f.Service.AddAsync(603, default);
            check(!result.Rejections.Contains("preferred_audio_external_only"), "external audio: without 'required' a separate audio file is no reason to refuse a movie");
        }
    }

    // ---------------------------------------------------------------- states: attention, remembered items
    private static async Task AttentionTests(Action<bool, string> check)
    {
        async Task<(SeriesFixture F, AudioUpgradeService Svc, string Hash)> Added(Func<SeriesFixture, AudioUpgradeService>? make = null)
        {
            var f = new SeriesFixture();
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            var svc = make?.Invoke(f) ?? f.NewUpgrade();
            svc.ListLibrary = () => new[] { SeriesEntry(f.SeriesDir) };
            svc.NoteAddedWithoutPreferredAudio(StrmPaths(f), "Show S02E01-02 1080p");
            var hash = f.Offer("U", "Show S02E01-02 1080p UKR", 2, 1, 2);
            await svc.RunAsync(true, default);
            return (f, svc, TorrentHash.Normalize(hash));
        }

        void WriteNfo(SeriesFixture f, string hash) { foreach (var kv in f.Strm().Where(kv => TorrentHash.Equal(kv.Value, hash))) File.WriteAllText(Path.ChangeExtension(Path.Combine(f.SeriesDir, kv.Key), ".nfo"), NfoEnglish); }

        // a version that turned out to have no Ukrainian audio: attention, not another search
        var (f1, svc1, hash1) = await Added();
        using (f1)
        {
            var entry = svc1.Status().Single();
            check(entry.State == "added" && entry.AddedHash == hash1, "attention: an added version's hash is remembered");
            WriteNfo(f1, hash1);
            f1.Now = f1.Now.AddDays(1);
            var downloads = f1.Downloads;
            var report = await svc1.RunAsync(true, default);
            entry = svc1.Status().Single();
            check(entry.State == "attention" && entry.FailedHashes.Contains(hash1) && report.Searched == 0 && f1.Downloads == downloads && entry.NextCheckUtc == null, "attention: the added version has an English-only .nfo, so the item needs attention and is not searched, even when forced");
            await svc1.RunAsync(true, default);
            check(svc1.Status().Single().State == "attention" && StateItems(f1).Count == 1, "attention: it stays so on the next run");

            // searched again by hand (state edited): that torrent is never taken again
            foreach (var kv in f1.Strm().Where(kv => TorrentHash.Equal(kv.Value, hash1)).ToList()) { File.Delete(Path.Combine(f1.SeriesDir, kv.Key)); File.Delete(Path.ChangeExtension(Path.Combine(f1.SeriesDir, kv.Key), ".nfo")); }
            f1.Server.Remove(hash1);
            var json = JsonNode.Parse(File.ReadAllText(Stat(f1.Root)))!;
            json["Languages"]!["uk"]!["Items"]![0]!["State"] = "waiting";
            File.WriteAllText(Stat(f1.Root), json.ToJsonString());
            var fresh = f1.NewUpgrade();
            fresh.ListLibrary = () => new[] { SeriesEntry(f1.SeriesDir) };
            fresh.NoteAddedWithoutPreferredAudio(StrmPaths(f1), null);
            var before = f1.Downloads;
            await fresh.RunAsync(true, default);
            check(f1.Downloads == before && fresh.Status().Single().Candidates.Any(c => c.Rejection == "preferred_audio_not_delivered"), "attention: a release with a failed hash is refused as preferred_audio_not_delivered, without a download");
        }

        // part of the season is still without Ukrainian: back to waiting, not attention
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-03 1080p", 2, 1, 3);
            var svc = f.NewUpgrade();
            svc.ListLibrary = () => new[] { SeriesEntry(f.SeriesDir) };
            svc.NoteAddedWithoutPreferredAudio(StrmPaths(f), null);
            f.Offer("U", "Show S02E01-02 1080p UKR", 2, 1, 2);
            await svc.RunAsync(true, default);
            check(svc.Status().Single().State == "added" && svc.Status().Single().Episodes.SequenceEqual(new[] { "S02E01", "S02E02", "S02E03" }), "attention: a partial Ukrainian version is added");
            f.Now = f.Now.AddMinutes(1);
            await svc.RunAsync(true, default);
            var entry = svc.Status().Single();
            check(entry.State == "waiting" && entry.FailedHashes.Count == 0 && entry.Episodes.SequenceEqual(new[] { "S02E03" }), "attention: the episode the added pack lacked is waiting again, no attention");
        }

        // an added item stays remembered; only the list hides it
        var (f2, svc2, hash2) = await Added();
        using (f2)
        {
            check(svc2.Status().Count == 1 && StateItems(f2).Count == 1, "remembered: an added item is listed");
            f2.Now = f2.Now.AddDays(8);
            check(svc2.Status().Count == 0 && StateItems(f2).Count == 1, "remembered: after 7 days the list hides an added item, the state keeps it");
            await svc2.RunAsync(true, default);
            check(StateItems(f2).Count == 1, "remembered: a run does not forget it either");
            WriteNfo(f2, hash2);
            await svc2.RunAsync(true, default);
            var entry = svc2.Status().SingleOrDefault();
            check(entry?.State == "attention" && entry.FailedHashes.Contains(hash2) && StateItems(f2).Count == 1, "remembered: 8 days later, lacking Ukrainian again, the item is 'attention', not a new waiting entry");
            Directory.Delete(f2.SeriesDir, true);
            await svc2.RunAsync(true, default);
            check(StateItems(f2).Count == 0, "remembered: an attention entry whose folder is gone is removed");
        }

        var (f3, svc3, _) = await Added();
        using (f3)
        {
            Directory.Delete(f3.SeriesDir, true);
            await svc3.RunAsync(true, default);
            check(StateItems(f3).Count == 0, "remembered: an added entry whose folder is gone is removed");
        }
    }

    // ---------------------------------------------------------------- the season's own release
    private static async Task SameReleaseTests(Action<bool, string> check)
    {
        // the tracker's updated copy of the release in use is taken whatever the profile says
        using (var f = new SeriesFixture())
        {
            f.Config.PreferredAudioLanguage = "uk"; f.Config.PreferredAudioMode = "required";
            f.Config.QualityMaxResolution = 720;
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p", 2, 1, 3);
            var svc = f.NewService();
            await svc.RunAsync(true, null, default);
            var state = svc.Status().Single();
            var strm = f.Strm();
            var hashB = TorrentHash.Normalize(strm.Single(kv => kv.Key.Contains("S02E03")).Value);
            check(state.Candidates.Single().Picked && strm.Count == 3 && strm.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 && strm.Keys.Count(k => k.Contains("S02E01")) == 1, "same release: required UKR and a lower resolution cap do not stop the season's own updated release; it replaces the old files in place");
            check(f.Server.ContainsKey(hashB), "same release: the new torrent is in TorrServer");
        }

        // the same profile refuses another release
        using (var f = new SeriesFixture())
        {
            f.Config.PreferredAudioLanguage = "uk"; f.Config.PreferredAudioMode = "required";
            f.Config.QualityMaxResolution = 720;
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("C", "Show S02E01-03 2160p WEB-DL", 2, 1, 3);
            var svc = f.NewService();
            await svc.RunAsync(true, null, default);
            var state = svc.Status().Single();
            check(!state.Candidates.Any(c => c.Picked) && state.Candidates.Single().Rejection == "no_preferred_audio" && f.Downloads == 0, "same release: another release with the same parameters is refused by the profile");
        }

        // size by file
        foreach (var other in new[] { false, true })
        {
            using var f = new SeriesFixture();
            f.EpisodeLength = 5L * 1024 * 1024;
            f.Config.QualityMaxEpisodeSizeMb = 1;
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", other ? "Show S02E01-03 720p UKR" : "Show S02E01-03 1080p UKR", 2, 1, 3);
            var svc = f.NewService();
            await svc.RunAsync(true, null, default);
            var c = svc.Status().Single().Candidates.Single();
            if (other) check(c.Rejection == "too_large" && !c.Picked, "same release: another release is too_large by its files (control)");
            else check(c.Picked, "same release: the season's own release is taken though its files are over the episode size limit");
        }

        // separate Ukrainian audio file
        foreach (var other in new[] { false, true })
        {
            using var f = new SeriesFixture();
            f.Config.PreferredAudioLanguage = "uk"; f.Config.PreferredAudioMode = "required";
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.OfferFiles("B", other ? "Show S02E01-03 720p UKR" : "Show S02E01-03 1080p UKR", new[] { ("Show.S02E01.mkv", 1001L), ("Show.S02E02.mkv", 1002L), ("Show.S02E03.mkv", 1003L), ("Show.S02E03.UKR.mka", 50L) });
            var svc = f.NewService();
            await svc.RunAsync(true, null, default);
            var c = svc.Status().Single().Candidates.Single();
            if (other) check(c.Rejection == "preferred_audio_external_only" && !c.Picked, "same release: another release with a separate Ukrainian file is refused when required (control)");
            else check(c.Picked, "same release: the season's own release is not refused for a separate audio file");
        }
    }

    // ---------------------------------------------------------------- watched items are not upgraded
    private static async Task PlayedTests(Action<bool, string> check)
    {
        // movies
        using (var f = new SeriesFixture())
        {
            f.Config.Categories = new() { new("Shows", "shows", "show", new() { 5000 }, true), new("Movies", "movies", "movie", new() { 2000 }, true) };
            var svc = f.NewUpgrade();
            var dir = Directory.CreateDirectory(Path.Combine(f.Config.MediaRootPath, "movies", "Film (2020)")).FullName;
            var main = Path.Combine(dir, "Film (2020).strm");
            File.WriteAllText(main, "http://torrserver.test/stream?link=" + Hex('a') + "&index=1&play\n");
            var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = main };
            var played = false;
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(movie.Id, false, "Film", "Film", 2020, main, null, 1, null) };
            svc.FindItem = p => p == main ? movie : null;
            svc.IsPlayedByAll = item => played && item.Id == movie.Id;
            svc.NoteAddedWithoutPreferredAudio(new[] { main }, null);
            check(svc.Scan(new Dictionary<string, string>(), "uk").Count == 1, "played: an unwatched movie without Ukrainian audio is a target");
            played = true;
            check(svc.Scan(new Dictionary<string, string>(), "uk").Count == 0, "played: a movie everyone has watched is not a target");
        }

        // seasons
        using (var f = new SeriesFixture())
        {
            var svc = f.NewUpgrade();
            await f.Have("A", "Show S02E01-03 1080p", 2, 1, 3);
            var items = new Dictionary<string, Episode>();
            foreach (var path in StrmPaths(f)) items[path] = new Episode { Id = Guid.NewGuid(), Path = path };
            var watched = new HashSet<Guid>();
            svc.ListLibrary = () => new[] { SeriesEntry(f.SeriesDir) };
            svc.FindItem = p => items.GetValueOrDefault(p);
            svc.IsPlayedByAll = item => watched.Contains(item.Id);
            svc.NoteAddedWithoutPreferredAudio(items.Keys, null);
            Episode Of(string tag) => items.Single(kv => kv.Key.Contains(tag)).Value;
            watched.Add(Of("S02E01").Id);
            var targets = svc.Scan(new Dictionary<string, string>(), "uk");
            check(targets.Count == 1 && targets[0].Episodes.SequenceEqual(new[] { (2, 2), (2, 3) }), "played: watched episodes fall out of the season's target, the rest stay");
            watched.Add(Of("S02E02").Id); watched.Add(Of("S02E03").Id);
            check(svc.Scan(new Dictionary<string, string>(), "uk").Count == 0, "played: a season everyone has watched is not a target");
        }

        // the real play state
        var alice = new Jellyfin.Data.Entities.User("alice", "default", "default");
        var bob = new Jellyfin.Data.Entities.User("bob", "default", "default");
        var data = new Dictionary<string, UserItemData>();
        var userData = DispatchProxy.Create<IUserDataManager, Proxy>();
        ((Proxy)(object)userData).Handler = (m, a) => m.Name == "GetUserData" && a![0] is Jellyfin.Data.Entities.User u ? data[u.Username] : null;
        var userList = new List<Jellyfin.Data.Entities.User> { alice, bob };
        var users = DispatchProxy.Create<IUserManager, Proxy>();
        ((Proxy)(object)users).Handler = (m, _) => m.Name == "get_Users" ? userList : null;
        var state = new UserPlayState(users, userData);
        var item = new Episode { Id = Guid.NewGuid() };
        data["alice"] = new UserItemData { Key = "k", Played = true };
        data["bob"] = new UserItemData { Key = "k", Played = true };
        check(state.PlayedByAll(item), "play state: everyone has watched it");
        data["bob"].Played = false;
        check(!state.PlayedByAll(item), "play state: one user has not");
        userList.Clear();
        check(!state.PlayedByAll(item), "play state: with no users nothing counts as watched");
    }

    // ---------------------------------------------------------------- a movie add notes and announces
    private static async Task AnnounceTests(Action<bool, string> check)
    {
        foreach (var ukrainian in new[] { false, true })
        {
            using var f = new Fixture();
            var rec = new RecordingChannel();
            var notifier = new Notifier(new[] { rec }, NullLogger<Notifier>.Instance) { SendGap = TimeSpan.Zero };
            await notifier.StartAsync(default);
            var ukr = f.NewUpgrade();
            ukr.ListLibrary = () => Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories)
                .Select(p => new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, p, "tt0700603", 603, null)).Take(1).ToList();
            f.ReleaseTitle = ukrainian ? "The Quiver 1999 2160p Remux UKR" : "The Quiver 1999 2160p Remux";
            var result = await f.NewService(notifier, ukr).AddAsync(603, default);
            notifier.Publish(NotificationKind.Test, "flush");
            for (var i = 0; i < 200 && !rec.Got.ToArray().Any(g => g.Text == "flush"); i++) await Task.Delay(10);
            var filled = rec.Got.ToArray().Where(g => g.Kind == NotificationKind.PlaceholderFilled).ToList();
            check(result.Status == "stream" && filled.Count == 1 && filled[0].Text.StartsWith("🎬 Фільм додано") && filled[0].Text.Contains("The Quiver") && filled[0].Text.Contains("(1999)"), $"announce: a movie add publishes one 'Фільм додано' message ({(ukrainian ? "UKR" : "no UKR")})");
            check(ukr.Scan(new Dictionary<string, string>(), "uk").Count == (ukrainian ? 0 : 1), ukrainian ? "announce: a release with UKR in its name is not noted" : "announce: a release without UKR in its name is noted for the Ukrainian switch");
            await notifier.StopAsync(default);
        }

        // the placeholder service leaves both to the add
        using (var f = new Fixture())
        {
            var rec = new RecordingChannel();
            var notifier = new Notifier(new[] { rec }, NullLogger<Notifier>.Instance) { SendGap = TimeSpan.Zero };
            await notifier.StartAsync(default);
            var ukr = f.NewUpgrade();
            ukr.ListLibrary = () => Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories)
                .Select(p => new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, p, "tt0700603", 603, null)).Take(1).ToList();
            await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Quiver", 1999, "tt0700603", null);
            f.ReleaseTitle = "The Quiver 1999 2160p Remux";
            f.FindReturnsQuiver = true;
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.NewService(notifier, ukr), f.Paths, NullLogger<PlaceholderMoviesService>.Instance, null, notifier, ukr) { SearchDelay = TimeSpan.Zero };
            var report = await service.RunAsync(false, default);
            notifier.Publish(NotificationKind.Test, "flush");
            for (var i = 0; i < 200 && !rec.Got.ToArray().Any(g => g.Text == "flush"); i++) await Task.Delay(10);
            check(report.Added == 1 && rec.Got.ToArray().Count(g => g.Kind == NotificationKind.PlaceholderFilled) == 1, "announce: a placeholder fill gives exactly one message, not two");
            check(ukr.Scan(new Dictionary<string, string>(), "uk").Count == 1, "announce: and the movie is noted once for the Ukrainian switch");
            await notifier.StopAsync(default);
        }
    }

    // ---------------------------------------------------------------- Telegram client without request logging
    private static void LoggingTests(Action<bool, string> check)
    {
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
            new PluginServiceRegistrator().RegisterServices(services, null!);
            using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
            var factory = (IHttpClientFactory)provider.GetService(typeof(IHttpClientFactory))!;
            List<string> Chain(string name)
            {
                var client = factory.CreateClient(name);
                var handler = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client) as HttpMessageHandler;
                var names = new List<string>();
                for (; handler != null; handler = (handler as DelegatingHandler)?.InnerHandler) names.Add(handler.GetType().Name);
                return names;
            }

            var telegram = Chain(TelegramChannel.HttpClientName);
            var other = Chain("DiscoveryMetadata");
            check(other.Any(n => n.Contains("Logging")), "telegram logging: control, an ordinary client of the plugin has the logging handlers");
            check(telegram.Count > 0 && !telegram.Any(n => n.Contains("Logging")), "telegram logging: the Telegram client has no logging handler (the token is in the URL)");
        }
        catch (Exception ex) when (ex is not InvalidOperationException || true)
        {
            check(false, "telegram logging: could not be checked: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- no prewarm without TorrServer's disk cache
    private static async Task UseDiskTests(Action<bool, string> check)
    {
        using var f = new SeriesFixture();
        var series = new Series { Id = Guid.NewGuid(), Name = "Show", Path = f.SeriesDir };
        var lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)lib).Handler = (m, a) => m.Name == "GetItemById" && !m.IsGenericMethod ? series : null;
        var daemon = new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, f, f.AppPaths);
        var sessions = DispatchProxy.Create<MediaBrowser.Controller.Session.ISessionManager, Proxy>();
        var hash = await f.Have("A", "Show S01E01-02 1080p", 1, 1, 2);
        var playing = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = Path.Combine(f.SeriesDir, f.Strm().Single(kv => kv.Value == hash && kv.Key.Contains("S01E01")).Key), ParentIndexNumber = 1, IndexNumber = 1 };
        var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        (FakeHttp, NextEpisodePrewarmer) Make(Func<System.Net.Http.HttpRequestMessage, HttpResponseMessage> settings)
        {
            var http = new FakeHttp { RespondSettings = settings };
            return (http, new NextEpisodePrewarmer(sessions, lib, f.Engine, daemon, http, NullLogger<NextEpisodePrewarmer>.Instance) { Clock = () => now });
        }

        HttpResponseMessage Json(string body, System.Net.HttpStatusCode code = System.Net.HttpStatusCode.OK) => new(code) { Content = new StringContent(body) };

        var (http1, warmer1) = Make(_ => Json("{\"UseDisk\":false}"));
        await warmer1.PrewarmNextAsync(playing, null, f.Config, default);
        var record = warmer1.Recent().Single();
        check(record.Result == "skipped" && record.Detail!.Contains("UseDisk") && http1.Requests.Count == 0, "use disk: UseDisk=false skips the prewarm, no stream request");
        check(http1.SettingsRequests.Single().Contains("\"action\":\"get\""), "use disk: TorrServer is asked with {\"action\":\"get\"}");
        await warmer1.PrewarmNextAsync(playing, null, f.Config, default);
        now = now.AddMinutes(9);
        await warmer1.PrewarmNextAsync(playing, null, f.Config, default);
        check(http1.SettingsRequests.Count == 1 && warmer1.Recent().Count == 3, "use disk: the answer is cached for 10 minutes");
        now = now.AddMinutes(2);
        await warmer1.PrewarmNextAsync(playing, null, f.Config, default);
        check(http1.SettingsRequests.Count == 2, "use disk: and read again after that");

        foreach (var (name, respond, expected) in new (string, Func<HttpRequestMessage, HttpResponseMessage>, bool?)[]
        {
            ("true", _ => Json("{\"UseDisk\":true}"), true),
            ("false", _ => Json("{\"UseDisk\":false}"), false),
            ("an error status", _ => Json("{}", System.Net.HttpStatusCode.InternalServerError), null),
            ("no field", _ => Json("{\"CacheSize\":1}"), null),
            ("a non-boolean", _ => Json("{\"UseDisk\":\"yes\"}"), null),
            ("garbage", _ => Json("<html>"), null),
            ("a transport error", _ => throw new HttpRequestException("down"), null)
        })
        {
            var (_, warmer) = Make(respond);
            check(await warmer.UsesDiskCacheAsync(default) == expected, $"use disk: {name} reads as {(expected?.ToString() ?? "unknown")}");
        }

        foreach (var respond in new Func<HttpRequestMessage, HttpResponseMessage>[] { _ => Json("{\"UseDisk\":true}"), _ => Json("{}", System.Net.HttpStatusCode.ServiceUnavailable), _ => Json("nonsense") })
        {
            var (http, warmer) = Make(respond);
            http.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[10]) };
            await warmer.PrewarmNextAsync(playing, null, f.Config, default);
            check(http.Requests.Count == 1 && warmer.Recent().Single().Result == "done", "use disk: UseDisk true, or not known, still prewarms");
        }
    }

    // ---------------------------------------------------------------- size limits before and after the files are read
    private static void MarginTests(Action<bool, string> check)
    {
        const long Mb = 1024L * 1024;
        var p = QualityProfile.FromConfig(new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration { QualityMaxMovieSizeMb = 1000, QualityMinMovieSizeMb = 100, QualityMaxEpisodeSizeMb = 500 });
        check(QualityProfile.LargeMargin == 1.25, "margin: the margin is 25 %");
        check(p.Evaluate(Rel("M 1080p UKR", 1100 * Mb), false).Accepted && p.Evaluate(Rel("M 1080p UKR", 1250 * Mb), false).Accepted, "margin: a movie a bit over the limit (up to +25 %) passes the name check");
        var big = p.Evaluate(Rel("M 1080p UKR", 1300 * Mb), false);
        check(big.Rejection == "too_large" && big.Detail!.StartsWith("≈"), "margin: more than +25 % is too_large, the detail is approximate");
        var exact = p.CheckSize(1100 * Mb, false);
        check(exact?.Rejection == "too_large" && !exact.Value.Detail!.StartsWith("≈"), "margin: once the files are read the limit is exact");
        check(p.Evaluate(Rel("M 1080p UKR", 50 * Mb), false).Rejection == "too_small", "margin: too small is certain from the release size, with no margin");
        check(p.Evaluate(Rel("Show S01E01-04 1080p", 4 * 600 * Mb), true).Accepted, "margin: an episode of 600 MB passes a 500 MB limit by name");
        var ep = p.Evaluate(Rel("Show S01E01-04 1080p", 4 * 700 * Mb), true);
        check(ep.Rejection == "too_large" && ep.Detail!.StartsWith("≈") && ep.Detail.Contains("на серію"), "margin: an episode of 700 MB is too_large by name");
        check(p.CheckSize(600 * Mb, true)?.Rejection == "too_large", "margin: but exactly 600 MB per episode is too_large by the files");
    }

    // ---------------------------------------------------------------- a folder of several movies
    private static void MovieFolderTests(Action<bool, string> check)
    {
        using var f = new SeriesFixture();
        f.Config.Categories = new() { new("Shows", "shows", "show", new() { 5000 }, true), new("Movies", "movies", "movie", new() { 2000 }, true) };
        var svc = f.NewUpgrade();
        string Make(string dir, string file, char hash)
        {
            var d = Directory.CreateDirectory(Path.Combine(f.Config.MediaRootPath, "movies", dir)).FullName;
            var p = Path.Combine(d, file);
            File.WriteAllText(p, "http://torrserver.test/stream?link=" + Hex(hash) + "&index=1&play\n");
            return p;
        }

        AudioUpgradeService.LibraryEntry Entry(string path, string name) => new(Guid.NewGuid(), false, name, name, 2020, path, null, 1, null);

        var a = Make("Collection", "A (2020).strm", 'a');
        var b = Make("Collection", "B (2021).strm", 'b');
        svc.ListLibrary = () => new[] { Entry(a, "A"), Entry(b, "B") };
        svc.NoteAddedWithoutPreferredAudio(new[] { a, b }, null);
        check(svc.Scan(new Dictionary<string, string>(), "uk").Count == 0, "movie folders: in a folder holding several movies none is a target");

        var main = Make("Film (2020)", "Film (2020).strm", 'c');
        var version = Make("Film (2020)", "Film (2020) - extra.strm", 'd');
        var other = Make("Film (2020)", "Other (2021).strm", 'e');
        svc.ListLibrary = () => new[] { Entry(main, "Film") };
        svc.NoteAddedWithoutPreferredAudio(new[] { main, version }, null);
        var targets = svc.Scan(new Dictionary<string, string>(), "uk");
        check(targets.Count == 1 && targets[0].Folder.EndsWith("Film (2020)"), "movie folders: the film and its version are a target");
        check(targets[0].LackingHashes.Count == 2 && !targets[0].LackingHashes.Contains(Hex('e')), "movie folders: another movie's file in the same folder is not one of its versions");
        var titles = new Dictionary<string, string> { [Hex('e')] = "Other 1080p UKR" };
        check(svc.Scan(titles, "uk").Count == 1, "movie folders: another movie's Ukrainian file does not make the film one that has it");
    }
}
