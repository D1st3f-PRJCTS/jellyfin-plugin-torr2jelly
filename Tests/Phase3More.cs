using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Microsoft.Extensions.Logging.Abstractions;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

public static partial class Phase3Tests
{
    private static byte[] MultiFile(string name, params (string Path, int Length)[] files)
    {
        var sb = new StringBuilder();
        foreach (var (path, length) in files) sb.Append("d6:lengthi").Append(length).Append("e4:pathl").Append(string.Concat(path.Split('/').Select(c => Encoding.UTF8.GetByteCount(c) + ":" + c))).Append("ee");
        return Encoding.UTF8.GetBytes("d4:infod5:filesl" + sb + "e4:name" + Encoding.UTF8.GetByteCount(name) + ":" + name + "ee");
    }

    // ---------------------------------------------------------------- 6
    private static async Task SeriesDiagnostics(Action<bool, string> check)
    {
        // a picked candidate, and what the state remembers
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3);
            await f.Service.RunAsync(false, null, default);
            var state = f.Service.Status().Single();
            var picked = state.Candidates.SingleOrDefault(c => c.Picked);
            check(picked != null && picked.Title == "Show S02E01-03 1080p UKR" && picked.Rejection == null && state.LastCandidatesUtc == f.Now, "series: the taken candidate is Picked and the time is recorded");
        }

        // rejections: wrong season, another title, nothing wanted inside
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("W", "Show S03E01-03 1080p UKR", 3, 1, 3);
            f.Offer("T", "Another Series S02E03 1080p UKR", 2, 3, 3, tvdb: null);
            f.Offer("N", "Show S02E01-03 720p UKR", 2, 1, 2);   // says E03, holds E01-02 only
            await f.Service.RunAsync(false, null, default);
            var state = f.Service.Status().Single();
            string? Why(string title) => state.Candidates.SingleOrDefault(c => c.Title == title)?.Rejection;
            check(Why("Show S03E01-03 1080p UKR") == "wrong_season", "series: another season is wrong_season");
            check(Why("Another Series S02E03 1080p UKR") == "title_mismatch", "series: a release without ids and with another title is title_mismatch");
            check(Why("Show S02E01-03 720p UKR") == "no_wanted_episodes", "series: a torrent without the wanted episodes is no_wanted_episodes");
            check(state.RejectionCounts.GetValueOrDefault("wrong_season") == 1 && state.RejectionCounts.GetValueOrDefault("no_wanted_episodes") == 1 && !state.Candidates.Any(c => c.Picked), "series: counts match and nothing was picked");
        }

        // required UKR
        using (var f = new SeriesFixture())
        {
            f.Config.PreferredAudioLanguage = "uk"; f.Config.PreferredAudioMode = "required";
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p", 2, 1, 3);
            await f.Service.RunAsync(false, null, default);
            var state = f.Service.Status().Single();
            check(state.Message != null && state.Message.Contains("без озвучки бажаною мовою") && f.Downloads == 0, "series: required UKR with only non-UKR releases says so, and downloads nothing");
            check(state.Candidates.Any(c => c.Rejection == "no_preferred_audio"), "series: the release is a no_ukrainian candidate");
        }

        // episode size limit from the files
        using (var f = new SeriesFixture())
        {
            f.Config.QualityMaxEpisodeSizeMb = 1; // the fixture's episodes are ~1 KB: fits
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3);
            await f.Service.RunAsync(false, null, default);
            check(f.Service.Status().Single().Candidates.Any(c => c.Picked), "series: an episode under the size limit is taken");
        }

        // EpisodeBytes
        var meta = TorrentMetadata.Read(MultiFile("Show", ("Show.S02E01.mkv", 1000), ("Show.S02E02.mkv", 3000), ("Show.S02E03.mkv", 8000), ("readme.txt", 99999)))!;
        check(NewEpisodesService.EpisodeBytes(meta, new HashSet<(int, int)> { (2, 1), (2, 2) }) == 2000, "EpisodeBytes: the average of the wanted episodes' video files");
        check(NewEpisodesService.EpisodeBytes(meta, new HashSet<(int, int)> { (2, 3) }) == 8000, "EpisodeBytes: only the wanted episode counts");
        check(NewEpisodesService.EpisodeBytes(meta, new HashSet<(int, int)> { (5, 1) }) == null, "EpisodeBytes: none of the wanted episodes inside is null");
        var multi = TorrentMetadata.Read(MultiFile("Show", ("Show.S02E01-02.mkv", 6000)))!;
        check(NewEpisodesService.EpisodeBytes(multi, new HashSet<(int, int)> { (2, 1) }) == 3000, "EpisodeBytes: a file with two episodes is split");

        // ExplainNoCandidate
        PickRecorder Rec(params string[] codes) { var r = new PickRecorder(); var i = 0; foreach (var c in codes) r.Reject(Rel("r" + i, 0, 1, "u" + i++), c); return r; }
        check(NewEpisodesService.ExplainNoCandidate(Rec("title_mismatch", "no_preferred_audio"))!.Contains("без озвучки бажаною мовою"), "explain: no_ukrainian wins");
        check(NewEpisodesService.ExplainNoCandidate(Rec("too_large", "not_freeleech"))!.Contains("профіль якості"), "explain: profile refusals come before not_freeleech");
        check(NewEpisodesService.ExplainNoCandidate(Rec("not_freeleech"))!.Contains("не freeleech"), "explain: not freeleech");
        check(NewEpisodesService.ExplainNoCandidate(Rec("title_mismatch")) == null && NewEpisodesService.ExplainNoCandidate(new PickRecorder()) == null, "explain: nothing to say for other reasons");
    }

    // ---------------------------------------------------------------- 7
    private static void AudioEvidenceTests(Action<bool, string> check)
    {
        using var scratch = new TempDir();
        var V = AudioEvidence.Verdict.Has;
        AudioEvidence.Verdict D(params (string?, string?)[] t) => AudioEvidence.Decide(t, "uk");
        check(D(("ukr", null)) == V && D(("uk", null)) == V && D(("UKR", "x")) == V, "audio: ukr / uk is Ukrainian");
        check(D(("eng", null)) == AudioEvidence.Verdict.Lacks && D(("eng", null), ("rus", null)) == AudioEvidence.Verdict.Lacks, "audio: only foreign languages is NotUkrainian");
        check(D(("und", null)) == AudioEvidence.Verdict.Unknown && D((null, null)) == AudioEvidence.Verdict.Unknown && D() == AudioEvidence.Verdict.Unknown && D(("", "")) == AudioEvidence.Verdict.Unknown, "audio: only und, or no tracks, is Unknown");
        check(D(("und", "Укр. дубляж")) == V, "audio: a Ukrainian track title wins over language und");
        check(D(("eng", null), ("und", "Дубляж UKR")) == V, "audio: one Ukrainian track among others");
        check(D(("und", null), ("eng", null)) == AudioEvidence.Verdict.Lacks, "audio: und next to eng is NotUkrainian");

        var kodi = "<episodedetails><title>x</title><fileinfo><streamdetails><video><codec>h264</codec></video><audio><language>ukr</language><title>Дубляж</title></audio><audio><language>eng</language></audio></streamdetails></fileinfo></episodedetails>";
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Path, "show")).FullName;
        File.WriteAllText(Path.Combine(dir, "S01E01.nfo"), kodi);
        var tracks = AudioEvidence.NfoAudio(Path.Combine(dir, "S01E01.strm"));
        check(tracks.Count == 2 && tracks[0] == ("ukr", "Дубляж") && tracks[1].Language == "eng", "nfo: Kodi streamdetails audio tracks are read");
        File.WriteAllText(Path.Combine(dir, "S01E02.nfo"), "<episodedetails><fileinfo><streamdetails><audio><language>eng</language></audio></streamdetails></fileinfo></episodedetails>");
        check(AudioEvidence.NfoAudio(Path.Combine(dir, "S01E02.strm")).Single().Language == "eng", "nfo: compact XML without whitespace");
        check(AudioEvidence.NfoAudio(Path.Combine(dir, "S01E09.strm")).Count == 0, "nfo: no .nfo, no tracks");

        var movieDir = Directory.CreateDirectory(Path.Combine(scratch.Path, "movie")).FullName;
        File.WriteAllText(Path.Combine(movieDir, "movie.nfo"), "<movie><fileinfo><streamdetails><audio><language>ukr</language></audio></streamdetails></fileinfo></movie>");
        File.WriteAllText(Path.Combine(movieDir, "A.strm"), "x");
        check(AudioEvidence.NfoAudio(Path.Combine(movieDir, "A.strm")).Count == 1, "nfo: movie.nfo is the fallback for a folder with one .strm");
        File.WriteAllText(Path.Combine(movieDir, "B.strm"), "x");
        check(AudioEvidence.NfoAudio(Path.Combine(movieDir, "A.strm")).Count == 0, "nfo: movie.nfo is ignored when the folder has two .strm");

        var xxeDir = Directory.CreateDirectory(Path.Combine(scratch.Path, "xxe")).FullName;
        File.WriteAllText(Path.Combine(xxeDir, "E.nfo"), "<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY e SYSTEM \"file:///etc/hostname\">]><d><fileinfo><streamdetails><audio><language>&e;</language></audio></streamdetails></fileinfo></d>");
        check(AudioEvidence.NfoAudio(Path.Combine(xxeDir, "E.strm")).Count == 0, "nfo: a DTD is refused, nothing is read");
        File.WriteAllText(Path.Combine(xxeDir, "Bad.nfo"), "<not closed");
        check(AudioEvidence.NfoAudio(Path.Combine(xxeDir, "Bad.strm")).Count == 0, "nfo: broken XML says nothing");

        // Judge: nfo > streams > release name; the mark only when nothing else is known
        var strm = Path.Combine(dir, "S01E01.strm");
        var noNfo = Path.Combine(dir, "S01E05.strm");
        var j = AudioEvidence.Judge(strm, null, "Show 1080p", addedWithoutLanguage: true, "uk");
        check(j.Verdict == V && j.Source == "nfo", "judge: the nfo outranks the release name and the mark");
        j = AudioEvidence.Judge(Path.Combine(dir, "S01E02.strm"), null, "Show 1080p UKR", false, "uk");
        check(j.Verdict == AudioEvidence.Verdict.Lacks && j.Source == "nfo", "judge: an nfo saying eng outranks a UKR release name");
        j = AudioEvidence.Judge(noNfo, null, "Show 1080p 2xUkr/Eng", false, "uk");
        check(j.Verdict == V && j.Source == "release_name", "judge: the release name is the last resort");
        j = AudioEvidence.Judge(noNfo, null, "Show 1080p", true, "uk");
        check(j.Verdict == AudioEvidence.Verdict.Lacks, "judge: the added-without-Ukrainian mark gives NotUkrainian when nothing else is known");
        j = AudioEvidence.Judge(noNfo, null, "Show 1080p UKR", true, "uk");
        check(j.Verdict == V, "judge: the mark does not beat a release name saying UKR");
        j = AudioEvidence.Judge(noNfo, null, null, false, "uk");
        check(j.Verdict == AudioEvidence.Verdict.Unknown && j.Source == "", "judge: nothing known is Unknown, never 'no Ukrainian'");
        check(AudioEvidence.StreamAudio(null).Count() == 0, "audio: no item, no streams");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t2j-p3-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }
    // ---------------------------------------------------------------- 8
    private static string Hex(char c) => new(c, 40);

    private static async Task UpgradeTests(Action<bool, string> check)
    {
        // ---- Scan: movies
        using (var f = new SeriesFixture())
        {
            f.Config.Categories = new() { new("Shows", "shows", "show", new() { 5000 }, true), new("Movies", "movies", "movie", new() { 2000 }, true) };
            var svc = f.NewUpgrade();
            string MovieDir(string name) => Directory.CreateDirectory(Path.Combine(f.Config.MediaRootPath, "movies", name)).FullName;
            string Strm(string dir, string file, char hash) { var p = Path.Combine(dir, file); File.WriteAllText(p, "http://torrserver.test/stream?link=" + Hex(hash) + "&index=1&play\n"); return p; }
            AudioUpgradeService.LibraryEntry Entry(string dir, string name) => new(Guid.NewGuid(), false, name, name, 2020, Path.Combine(dir, Path.GetFileName(dir) + ".strm"), null, 1, null);

            var single = MovieDir("Single (2020)"); var s1 = Strm(single, "Single (2020).strm", 'a');
            var withUkr = MovieDir("WithUkr (2020)"); var w1 = Strm(withUkr, "WithUkr (2020).strm", 'b'); Strm(withUkr, "WithUkr (2020) - UKR.strm", 'c');
            var withUnknown = MovieDir("WithUnknown (2020)"); var u1 = Strm(withUnknown, "WithUnknown (2020).strm", 'd'); Strm(withUnknown, "WithUnknown (2020) - B.strm", 'e');
            var bothNoted = MovieDir("Both (2020)"); var b1 = Strm(bothNoted, "Both (2020).strm", 'f'); var b2 = Strm(bothNoted, "Both (2020) - B.strm", '1');
            var unprobed = MovieDir("Unprobed (2020)"); Strm(unprobed, "Unprobed (2020).strm", '2');
            svc.ListLibrary = () => new[] { Entry(single, "Single"), Entry(withUkr, "WithUkr"), Entry(withUnknown, "WithUnknown"), Entry(bothNoted, "Both"), Entry(unprobed, "Unprobed") };
            svc.NoteAddedWithoutPreferredAudio(new[] { s1, w1, u1, b1, b2 }, "Film 1080p");
            var titles = new Dictionary<string, string> { [Hex('c')] = "Film 2xUkr/Eng 1080p" };
            var targets = svc.Scan(titles, "uk");
            var keys = targets.Select(t => Path.GetFileName(t.Key)).OrderBy(k => k).ToList();
            check(keys.SequenceEqual(new[] { "Both (2020)", "Single (2020)" }), "upgrade scan: a movie whose only version is marked is a target; a UKR second version, an unknown one, an unprobed file all exclude it");
            check(targets.All(t => t.Season == null && t.Evidence == "release_name"), "upgrade scan: movie targets carry the evidence");
            titles[Hex('c')] = "Film 1080p";
            titles[Hex('e')] = "Film 1080p UKR";
            check(!svc.Scan(titles, "uk").Any(t => t.Key.EndsWith("WithUnknown (2020)")), "upgrade scan: a UKR torrent title on the other version keeps it out");
        }

        // ---- Scan: series seasons
        using (var f = new SeriesFixture())
        {
            var svc = f.NewUpgrade();
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            await f.Have("B", "Show S01E01-02 1080p UKR", 1, 1, 2);
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), true, "Show", "Show", 2024, f.SeriesDir, null, 4242, 77) };
            var all = f.Strm();
            svc.NoteAddedWithoutPreferredAudio(all.Where(kv => kv.Key.Contains("S02")).Select(kv => Path.Combine(f.SeriesDir, kv.Key)), "Show S02E01-02 1080p");
            var titles = f.Server.ToDictionary(kv => kv.Key, kv => kv.Value.Title);
            var targets = svc.Scan(titles, "uk");
            check(targets.Count == 1 && targets[0].Key == f.SeriesDir + "|S02" && targets[0].Season == 2 && targets[0].Episodes.SequenceEqual(new[] { (2, 1), (2, 2) }), "upgrade scan: the season's episodes without UKR are one target 'dir|S02'");
        }

        // ---- RunAsync: a UKR pack arrives as one more version; old files stay; watched state of existing episodes untouched
        foreach (var withNew in new[] { false, true })
        {
            using var f = new SeriesFixture();
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var alice = new Jellyfin.Data.Entities.User("alice", "default", "default");
            var data = new Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>();
            var saved = new List<Guid>();
            var userData = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.IUserDataManager, Proxy>();
            ((Proxy)(object)userData).Handler = (m, a) => m.Name switch
            {
                "GetUserData" when a![0] is Jellyfin.Data.Entities.User && a[1] is MediaBrowser.Controller.Entities.BaseItem it => data[it.Id],
                "SaveUserData" when a![1] is MediaBrowser.Controller.Entities.BaseItem it => Save(saved, it.Id),
                _ => null
            };
            var users = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.IUserManager, Proxy>();
            ((Proxy)(object)users).Handler = (m, _) => m.Name == "get_Users" ? new List<Jellyfin.Data.Entities.User> { alice } : null;
            var items = new Dictionary<Guid, MediaBrowser.Controller.Entities.BaseItem>();
            var library = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>();
            ((Proxy)(object)library).Handler = (m, a) => m.Name == "GetItemById" && !m.IsGenericMethod && a![0] is Guid g ? items.GetValueOrDefault(g) : null;
            var guard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { Clock = () => now };
            var svc = f.NewUpgrade(guard);
            var oldHash = await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            var oldFiles = f.Strm().Keys.OrderBy(k => k).ToList();
            f.Air(2, withNew ? 3 : 2);
            var ukrHash = f.Offer("U", withNew ? "Show S02E01-03 1080p UKR" : "Show S02E01-02 1080p UKR", 2, 1, withNew ? 3 : 2);
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), true, "Show", "Show", 2024, f.SeriesDir, null, 4242, 77) };
            svc.NoteAddedWithoutPreferredAudio(oldFiles.Select(k => Path.Combine(f.SeriesDir, k)), "Show S02E01-02 1080p");

            var report = await svc.RunAsync(true, default);
            var tag = withNew ? "(pack brings a new episode)" : "(pack covers existing episodes)";
            check(f.Downloads == 1, "upgrade run: the Ukrainian release's .torrent is downloaded once " + tag);
            var entry = svc.Status().Single();
            check(report.Added == 1 && entry.State == "added" && entry.Kind == "season" && entry.Season == 2 && entry.ReleaseTitle!.Contains("UKR"), "upgrade run: state is 'added' " + tag);
            check(entry.Candidates.Any(c => c.Picked && c.Title.Contains("UKR")) && entry.LastCandidatesUtc == f.Now, "upgrade run: candidates recorded, the pick marked " + tag);
            var after = f.Strm();
            check(oldFiles.All(k => after.ContainsKey(k) && File.Exists(Path.Combine(f.SeriesDir, k)) && after[k] == oldHash), "upgrade run: the old version's files stay on disk " + tag);
            check(after.Values.Contains(ukrHash) && f.Server.ContainsKey(oldHash) && f.Server.ContainsKey(ukrHash), "upgrade run: the Ukrainian torrent is added as a version " + tag);

            var fresh = ((System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(WatchedStateGuard)
                .GetField("_fresh", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(guard)!).Keys.Select(Path.GetFileName).ToList();
            if (!withNew)
            {
                check(fresh.Count == 0, "upgrade run: MarkFresh is not called for versions of episodes that were already there");
            }
            else
            {
                check(fresh.Count == 1 && fresh[0]!.Contains("S02E03"), "upgrade run: MarkFresh covers only the episode the pack brought new");
                // The real guard: both Ukrainian files were watched by the user; only the new episode's mark goes.
                var ukrFiles = after.Where(kv => kv.Value == ukrHash).Select(kv => Path.Combine(f.SeriesDir, kv.Key)).ToList();
                foreach (var path in ukrFiles)
                {
                    var ep = new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), Path = path };
                    items[ep.Id] = ep;
                    data[ep.Id] = new MediaBrowser.Controller.Entities.UserItemData { Key = "k", Played = true, PlayCount = 2, LastPlayedDate = now.AddDays(-30) };
                    guard.Enqueue(ep);
                }

                var previous = MediaBrowser.Controller.Entities.BaseItem.UserDataManager;
                MediaBrowser.Controller.Entities.BaseItem.UserDataManager = userData;
                try
                {
                    now = now.AddSeconds(61);
                    var cleared = guard.Process();
                    var clearedPaths = saved.Select(id => Path.GetFileName(items[id].Path)).ToList();
                    check(cleared == 1 && clearedPaths.Count == 1 && clearedPaths[0].Contains("S02E03"), "upgrade run: a watched mark is taken off the new episode only, never off the Ukrainian version of a watched one");
                    check(items.Values.Where(i => i.Path.Contains("S02E01") || i.Path.Contains("S02E02")).All(i => data[i.Id].Played), "upgrade run: existing episodes stay watched");
                }
                finally { MediaBrowser.Controller.Entities.BaseItem.UserDataManager = previous; }
            }
        }

        // ---- RunAsync: nothing Ukrainian on offer
        using (var f = new SeriesFixture())
        {
            var svc = f.NewUpgrade();
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            f.Offer("N", "Show S02E01-02 720p", 2, 1, 2);
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), true, "Show", "Show", 2024, f.SeriesDir, null, 4242, 77) };
            svc.NoteAddedWithoutPreferredAudio(f.Strm().Keys.Select(k => Path.Combine(f.SeriesDir, k)), null);
            await svc.RunAsync(true, default);
            var e = svc.Status().Single();
            check(e.State == "waiting" && e.NextCheckUtc == f.Now.AddHours(24) && e.Candidates.Any(c => c.Rejection == "no_preferred_audio") && e.Message!.Contains("жодна з озвучкою бажаною мовою"), "upgrade run: without a UKR release the item waits a day and says why");
        }
    }

    private static object? Save(List<Guid> saved, Guid id) { saved.Add(id); return null; }
    // ---------------------------------------------------------------- 9
    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        /// <summary>TorrServer's /settings (the prewarm asks whether it keeps its cache on disk); not counted among Requests.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage> RespondSettings = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"UseDisk\":true}") };
        public List<string> SettingsRequests = new();
        public List<(string Method, Uri Uri, string Body, IDictionary<string, string> Headers)> Requests = new();
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            if (request.RequestUri!.AbsolutePath == "/settings")
            {
                lock (Requests) SettingsRequests.Add(body);
                return RespondSettings(request);
            }

            lock (Requests) Requests.Add((request.Method.Method, request.RequestUri!, body, headers));
            return Respond(request);
        }
    }

    private sealed class RecordingChannel : Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.INotificationChannel
    {
        public List<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notification> Got = new();
        public string Name => "Rec";
        public bool IsConfigured(Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration config) => true;
        public Task<string?> SendAsync(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notification n, Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration config, CancellationToken ct)
        { lock (Got) Got.Add(n); return Task.FromResult<string?>(null); }
    }

    private static async Task NotificationTests(Action<bool, string> check)
    {
        using var f = new SeriesFixture();
        var cfg = Plugin.Instance!.Configuration;
        var http = new FakeHttp();
        var telegram = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.TelegramChannel(http, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.TelegramChannel>.Instance) { ApiBase = "http://tg.test" };
        const string Token = "123456789:AAEabcdefghijklmnopqrstuvwxyz0123456";

        // ---- IsWanted
        var real = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier(new[] { telegram }, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier>.Instance);
        var c = new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration();
        var K = typeof(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind);
        bool Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind k) => real.IsWanted(k, c);
        check(!Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.EpisodeAdded), "notify: no token and no chat id, nothing is wanted");
        c.TelegramBotToken = Token;
        check(!Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.EpisodeAdded), "notify: a token without a chat id, nothing is wanted");
        c.TelegramBotToken = ""; c.TelegramChatId = "1";
        check(!Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.EpisodeAdded), "notify: a chat id without a token, nothing is wanted");
        c.TelegramBotToken = Token;
        var N = Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.EpisodeAdded;
        check(Wanted(N) && Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test), "notify: configured, defaults want everything");
        c.NotifyNewEpisodes = false; check(!Wanted(N) && Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.PlaceholderFilled), "notify: the new-episodes switch");
        c.NotifyPlaceholderFilled = false; check(!Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.PlaceholderFilled), "notify: the placeholder switch");
        c.NotifyAudioUpgrade = false; check(!Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.AudioVersionAdded), "notify: the UKR upgrade switch");
        c.NotifyRequests = false;
        check(new[] { Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.RequestReady, Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.RequestNotFound, Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.NewRequest }.All(k => !Wanted(k)), "notify: the requests switch covers all three request kinds");
        c.NotifyFailures = false;
        check(!Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure) && !Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Recovery), "notify: the failures switch covers recoveries too");
        c.TelegramEnabled = false; c.NotifyFailures = true;
        check(!Wanted(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure), "notify: Telegram disabled, nothing is wanted");

        // ---- Publish / dedup / Forget (worker started, sentinel-ordered)
        var oldToken = cfg.TelegramBotToken; var oldChat = cfg.TelegramChatId; var oldEnabled = cfg.TelegramEnabled;
        try
        {
            var rec = new RecordingChannel();
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var notifier = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier(new[] { rec }, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier>.Instance) { Clock = () => now, SendGap = TimeSpan.Zero };
            await notifier.StartAsync(default);
            async Task Flush(string marker)
            {
                notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test, marker);
                for (var i = 0; i < 200 && !rec.Got.ToArray().Any(g => g.Text == marker); i++) await Task.Delay(10);
            }

            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure, "down", "k1");
            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure, "down again", "k1");
            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure, "other", "k2");
            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure, "   ");
            now = now.AddHours(1);
            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure, "still down", "k1");
            await Flush("m1");
            check(rec.Got.ToArray().Select(g => g.Text).SequenceEqual(new[] { "down", "other", "m1" }), "notify: a key is sent once per window, blanks never");
            notifier.Forget("k1");
            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure, "down 2", "k1");
            await Flush("m2");
            check(rec.Got.ToArray().Select(g => g.Text).Contains("down 2"), "notify: Forget lets the same key through again");
            now = now.AddHours(7);
            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure, "after window", "k2");
            await Flush("m3");
            check(rec.Got.ToArray().Select(g => g.Text).Contains("after window"), "notify: a key is allowed again after the window");
            notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test, new string('x', 5000));
            await Flush("m4");
            check(rec.Got.ToArray().Any(g => g.Text.Length == 3501 && g.Text.EndsWith("…")), "notify: long text is trimmed");
            await notifier.StopAsync(default);
        }
        finally { cfg.TelegramBotToken = oldToken; cfg.TelegramChatId = oldChat; cfg.TelegramEnabled = oldEnabled; }

        // ---- TelegramChannel
        var good = new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration { TelegramBotToken = " " + Token + " ", TelegramChatId = "987654321" };
        var msg = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notification(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test, "Привіт");
        check(await telegram.SendAsync(msg, good, default) == null, "telegram: 200 is delivered");
        var req = http.Requests.Single();
        check(req.Method == "POST" && req.Uri.ToString() == "http://tg.test/bot" + Token + "/sendMessage", "telegram: POST /bot{token}/sendMessage (token trimmed)");
        using (var body = JsonDocument.Parse(req.Body))
        {
            check(body.RootElement.GetProperty("chat_id").ValueKind == JsonValueKind.Number && body.RootElement.GetProperty("chat_id").GetInt64() == 987654321 &&
                  body.RootElement.GetProperty("text").GetString() == "Привіт", "telegram: a numeric chat id is a JSON number, text intact");
        }

        http.Requests.Clear();
        good.TelegramChatId = "@my_channel";
        await telegram.SendAsync(msg, good, default);
        using (var body = JsonDocument.Parse(http.Requests.Single().Body)) check(body.RootElement.GetProperty("chat_id").ValueKind == JsonValueKind.String && body.RootElement.GetProperty("chat_id").GetString() == "@my_channel", "telegram: an @channel id is a JSON string");
        good.TelegramChatId = "-1001234567890";
        http.Requests.Clear();
        await telegram.SendAsync(msg, good, default);
        using (var body = JsonDocument.Parse(http.Requests.Single().Body)) check(body.RootElement.GetProperty("chat_id").GetInt64() == -1001234567890, "telegram: a negative supergroup id is a number");

        foreach (var (status, code) in new[] { (401, "unauthorized"), (404, "unauthorized"), (400, "chat_not_found"), (403, "chat_not_found"), (429, "rate_limited"), (500, "http_500") })
        {
            http.Respond = _ => new HttpResponseMessage((System.Net.HttpStatusCode)status);
            check(await telegram.SendAsync(msg, good, default) == code, $"telegram: HTTP {status} is '{code}'");
        }

        http.Respond = _ => throw new HttpRequestException("secret " + Token);
        var failed = await telegram.SendAsync(msg, good, default);
        check(failed == "failed" && !failed.Contains(Token), "telegram: a transport error is 'failed' without a secret");
        check(await telegram.SendAsync(msg, new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration(), default) == "not_configured", "telegram: not configured is reported, nothing sent");
        check(!telegram.IsConfigured(new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration { TelegramBotToken = Token, TelegramChatId = "1", TelegramEnabled = false }), "telegram: the master switch");

        // SendTestAsync goes through the configured channel right away
        try
        {
            http.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            var viaNotifier = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier(new[] { telegram }, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier>.Instance);
            cfg.TelegramBotToken = ""; cfg.TelegramChatId = "";
            check(await viaNotifier.SendTestAsync(default) == "not_configured", "notify: a test message without settings is 'not_configured'");
            cfg.TelegramBotToken = Token; cfg.TelegramChatId = "1"; cfg.TelegramEnabled = true;
            http.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
            check(await viaNotifier.SendTestAsync(default) == "unauthorized", "notify: a test message reports the channel's error");
            http.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            check(await viaNotifier.SendTestAsync(default) == null, "notify: a test message is delivered");
        }
        finally { cfg.TelegramBotToken = oldToken; cfg.TelegramChatId = oldChat; cfg.TelegramEnabled = oldEnabled; }

        // ---- HealthMonitor
        var oldDisk = cfg.NotifyLowDiskSpaceGb;
        try
        {
            var rec = new RecordingChannel();
            var t = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var notifier = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier(new[] { rec }, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier>.Instance) { Clock = () => t, SendGap = TimeSpan.Zero };
            await notifier.StartAsync(default);
            var daemon = new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, f, f.AppPaths);
            var tasks = System.Reflection.DispatchProxy.Create<MediaBrowser.Model.Tasks.ITaskManager, Proxy>();
            var up = true; long? free = 500L * 1024 * 1024 * 1024;
            var monitor = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.HealthMonitor(notifier, daemon, tasks, f.AppPaths, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.HealthMonitor>.Instance)
            { Clock = () => t, IsTorrServerUp = () => up, FreeBytes = _ => free };
            async Task<List<string>> Settle() { notifier.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test, "flush" + t.Ticks); for (var i = 0; i < 200 && !rec.Got.ToArray().Any(g => g.Text == "flush" + t.Ticks); i++) await Task.Delay(10); return rec.Got.ToArray().Select(g => g.Text).Where(x => !x.StartsWith("flush")).ToList(); }

            monitor.Check();
            check((await Settle()).Count == 0, "health: all fine, no message");
            up = false;
            t = t.AddMinutes(1); monitor.Check();
            t = t.AddMinutes(3); monitor.Check();
            check((await Settle()).Count == 0, "health: TorrServer down for under 5 minutes is not reported");
            t = t.AddMinutes(2); monitor.Check();
            var texts = await Settle();
            check(texts.Count == 1 && texts[0].Contains("TorrServer недоступний") && rec.Got.ToArray().Any(g => g.Kind == Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Failure), "health: down for 5 minutes is one Failure message");
            t = t.AddMinutes(10); monitor.Check(); t = t.AddMinutes(10); monitor.Check();
            check((await Settle()).Count == 1, "health: a long outage is not repeated");
            up = true; t = t.AddMinutes(1); monitor.Check();
            texts = await Settle();
            check(texts.Count == 2 && texts[1].Contains("знову доступний") && rec.Got.ToArray().Any(g => g.Kind == Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Recovery), "health: the recovery is one Recovery message");
            t = t.AddMinutes(1); monitor.Check();
            check((await Settle()).Count == 2, "health: staying up says nothing more");
            up = false; t = t.AddMinutes(1); monitor.Check(); t = t.AddMinutes(6); monitor.Check();
            check((await Settle()).Count == 3, "health: a second outage is reported again");
            up = true; t = t.AddMinutes(1); monitor.Check(); await Settle();

            // disk: first check runs at once; the same free space under several paths is one line
            cfg.NotifyLowDiskSpaceGb = 20;
            var rec2 = new RecordingChannel();
            var n2 = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier(new[] { rec2 }, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier>.Instance) { Clock = () => t, SendGap = TimeSpan.Zero };
            await n2.StartAsync(default);
            free = 3L * 1024 * 1024 * 1024;
            var m2 = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.HealthMonitor(n2, daemon, tasks, f.AppPaths, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.HealthMonitor>.Instance)
            { Clock = () => t, IsTorrServerUp = () => true, FreeBytes = _ => free };
            m2.Check();
            for (var i = 0; i < 100 && rec2.Got.Count == 0; i++) await Task.Delay(10);
            check(rec2.Got.Count == 1 && rec2.Got[0].Text.Contains("Мало місця") && rec2.Got[0].Text.Split('\n').Count(l => l.StartsWith("•")) == 1 && rec2.Got[0].Text.Contains("3.0 GB"), "health: low disk space is one message, one line per disk");
            t = t.AddMinutes(31); m2.Check();
            t = t.AddHours(1); m2.Check();
            n2.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test, "end");
            for (var i = 0; i < 100 && !rec2.Got.ToArray().Any(g => g.Text == "end"); i++) await Task.Delay(10);
            check(rec2.Got.Count == 2, "health: low disk space is not repeated within the dedup window");
            cfg.NotifyLowDiskSpaceGb = 0;
            t = t.AddDays(1); m2.Check();
            n2.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test, "end2");
            for (var i = 0; i < 100 && !rec2.Got.ToArray().Any(g => g.Text == "end2"); i++) await Task.Delay(10);
            check(rec2.Got.Count == 3, "health: a zero threshold turns the disk check off");
            await n2.StopAsync(default);
            await notifier.StopAsync(default);

            // the name of the backend follows the mode
            var oldMode = cfg.Engine.Mode;
            try
            {
                foreach (var (mode, down, back) in new[] { ("Embedded", "⚠️ Вбудований двигун недоступний", "✅ Вбудований двигун знову доступний"), ("External", "⚠️ TorrServer недоступний", "✅ TorrServer знову доступний") })
                {
                    cfg.Engine.Mode = mode;
                    var rec3 = new RecordingChannel();
                    var n3 = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier(new[] { rec3 }, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier>.Instance) { Clock = () => t, SendGap = TimeSpan.Zero };
                    await n3.StartAsync(default);
                    var up3 = false;
                    var m3 = new Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.HealthMonitor(n3, daemon, tasks, f.AppPaths, NullLogger<Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.HealthMonitor>.Instance)
                    { Clock = () => t, IsTorrServerUp = () => up3, FreeBytes = _ => free };
                    m3.Check(); t = t.AddMinutes(6); m3.Check();
                    up3 = true; t = t.AddMinutes(1); m3.Check();
                    n3.Publish(Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.NotificationKind.Test, "end3" + mode);
                    for (var i = 0; i < 200 && !rec3.Got.ToArray().Any(g => g.Text == "end3" + mode); i++) await Task.Delay(10);
                    var got = rec3.Got.ToArray().Select(g => g.Text).ToList();
                    check(got.Any(x => x.StartsWith(down)) && got.Any(x => x.StartsWith(back)), $"backend name: in the {mode} mode the outage and recovery messages say '{down.Substring(3)}'");
                    await n3.StopAsync(default);
                }
            }
            finally { cfg.Engine.Mode = oldMode; }
        }
        finally { cfg.NotifyLowDiskSpaceGb = oldDisk; }
    }
    // ---------------------------------------------------------------- 10
    private static async Task PrewarmTests(Action<bool, string> check)
    {
        var sessions = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Session.ISessionManager, Proxy>();
        var http = new FakeHttp();
        using (var g = new SeriesFixture())
        {
            var series2 = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Name = "Show", Path = g.SeriesDir };
            var lib2 = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>();
            ((Proxy)(object)lib2).Handler = (m, a) => m.Name == "GetItemById" && !m.IsGenericMethod ? series2 : null;
            var daemon2 = new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, g, g.AppPaths);
            var w2 = new NextEpisodePrewarmer(sessions, lib2, g.Engine, daemon2, http, NullLogger<NextEpisodePrewarmer>.Instance);
            var h1 = await g.Have("A", "Show S01E01 1080p", 1, 1, 1);
            var h3 = await g.Have("C", "Show S01E03 1080p", 1, 3, 3);
            var season2 = await g.Have("D", "Show S02E01 1080p", 2, 1, 1);
            var seasonDir = Directory.CreateDirectory(Path.Combine(g.SeriesDir, "Season 01")).FullName;
            File.WriteAllText(Path.Combine(seasonDir, "Show - S01E02.strm"), "http://torrserver.test/t2j-placeholder?tmdb=4242&kind=tv\n");
            var all = g.Strm();
            string P(string hash) => Path.Combine(g.SeriesDir, all.Single(kv => kv.Value == hash).Key);
            var n1 = w2.FindNext(new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), SeriesId = series2.Id, Path = P(h1), ParentIndexNumber = 1, IndexNumber = 1 }, null);
            check(n1 != null && n1.Value.File.Episode == 3 && TorrentHash.Equal(n1.Value.Hash, h3), "prewarm: a placeholder episode is skipped");
            var n2 = w2.FindNext(new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), SeriesId = series2.Id, Path = P(h3), ParentIndexNumber = 1, IndexNumber = 3 }, null);
            check(n2 != null && n2.Value.File.Season == 2 && n2.Value.File.Episode == 1 && TorrentHash.Equal(n2.Value.Hash, season2), "prewarm: after the last episode of a season, the first of the next");
            check(w2.FindNext(new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), SeriesId = Guid.Empty, Path = P(h1) }, null) == null, "prewarm: an episode without a series has no next");
        }

        using var f = new SeriesFixture();
        var cfg = f.Config;
        var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var series = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Name = "Show", Path = f.SeriesDir };
        var lib = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>();
        var versions = new Dictionary<Guid, MediaBrowser.Controller.Entities.BaseItem>();
        ((Proxy)(object)lib).Handler = (m, a) => m.Name == "GetItemById" && !m.IsGenericMethod && a![0] is Guid g ? (g == series.Id ? series : versions.GetValueOrDefault(g)) : null;
        var daemon = new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, f, f.AppPaths);
        var warmer = new NextEpisodePrewarmer(sessions, lib, f.Engine, daemon, http, NullLogger<NextEpisodePrewarmer>.Instance) { Clock = () => now };

        MediaBrowser.Controller.Entities.TV.Episode Ep(string path, int season, int episode) => new() { Id = Guid.NewGuid(), SeriesId = series.Id, Path = path, ParentIndexNumber = season, IndexNumber = episode };
        string PathOf(string hash, string tag) => Path.Combine(f.SeriesDir, f.Strm().Single(kv => kv.Value == hash && kv.Key.Contains(tag)).Key);

        // ---- FindNext: the next episode, the other version, placeholders, the next season, the end
        var hashA = await f.Have("A", "Show S01E01-03 1080p", 1, 1, 3);
        var hashB = await f.Have("B", "Show S01E01-03 1080p UKR", 1, 1, 3);
        var strms = f.Strm();
        check(strms.Values.Contains(hashA) && strms.Values.Contains(hashB) && strms.Count == 6, "prewarm: fixture holds two versions of three episodes");
        foreach (var (hash, other) in new[] { (hashA, hashB), (hashB, hashA) })
        {
            var playing = Ep(PathOf(hash, "S01E01"), 1, 1);
            var next = warmer.FindNext(playing, null);
            check(next != null && next.Value.File.Episode == 2 && next.Value.File.Season == 1 && TorrentHash.Equal(next.Value.Hash, hash) && next.Value.SeriesName == "Show", "prewarm: the next episode comes from the torrent that is playing now");
        }

        var viaSource = Ep(PathOf(hashA, "S01E01"), 1, 1);
        var versionItem = new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), Path = PathOf(hashB, "S01E01") };
        versions[versionItem.Id] = versionItem;
        check(TorrentHash.Equal(warmer.FindNext(viaSource, versionItem.Id.ToString())!.Value.Hash, hashB), "prewarm: a playing version named by the media source decides the torrent");
        check(warmer.FindNext(Ep(PathOf(hashA, "S01E03"), 1, 3), null) == null, "prewarm: the last episode has no next");

        // ---- Trigger
        cfg.PrewarmNextEpisodeEnabled = true; cfg.PrewarmAfterSeconds = 120; cfg.PrewarmMegabytes = 64;
        var ep1 = Ep(PathOf(hashA, "S01E01"), 1, 1);
        long Ticks(int s) => TimeSpan.FromSeconds(s).Ticks;
        check(warmer.Trigger(ep1, null, Ticks(10), "tv") == null, "prewarm: a short play starts nothing");
        http.Respond = _ =>
        {
            var r = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[4096]) };
            r.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 4095, 1024L * 1024 * 1024);
            return r;
        };
        var task = warmer.Trigger(ep1, null, Ticks(200), "tv");
        check(task != null, "prewarm: after the threshold the next episode is prewarmed");
        await task!;
        check(warmer.Trigger(ep1, null, Ticks(300), "tv") == null, "prewarm: the same episode and device is not triggered twice");
        var phone = warmer.Trigger(ep1, null, Ticks(300), "phone");
        check(phone != null, "prewarm: another device triggers on its own");
        await phone!;
        cfg.PrewarmNextEpisodeEnabled = false;
        check(warmer.Trigger(Ep(PathOf(hashA, "S01E02"), 1, 2), null, Ticks(500), "tv") == null, "prewarm: switched off, nothing starts");
        cfg.PrewarmNextEpisodeEnabled = true;
        now = now.AddHours(7);
        var again = warmer.Trigger(ep1, null, Ticks(300), "tv");
        check(again != null, "prewarm: the trigger is forgotten after six hours");
        await again!;

        // ---- the requests
        var nextFile = warmer.FindNext(ep1, null)!.Value;
        var link = $"http://torrserver.test/stream?link={nextFile.Hash}&index={nextFile.Index}&play";
        var first = http.Requests.First();
        check(first.Method == "GET" && first.Uri.ToString() == link && first.Headers["Range"] == "bytes=0-" + (64L * 1024 * 1024 - 1), "prewarm: GET .../stream?link=HASH&index=N&play with Range bytes=0-(64MB-1)");
        var tail = http.Requests[1];
        check(tail.Uri.ToString() == link && tail.Headers["Range"] == $"bytes={1024L * 1024 * 1024 - 8L * 1024 * 1024}-{1024L * 1024 * 1024 - 1}", "prewarm: a second request reads the last 8 MB when Content-Range gives the length");

        // ---- not twice within six hours (PrewarmNextAsync directly), again after
        http.Requests.Clear();
        now = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var warmerB = new NextEpisodePrewarmer(sessions, lib, f.Engine, daemon, http, NullLogger<NextEpisodePrewarmer>.Instance) { Clock = () => now };
        http.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) };
        await warmerB.PrewarmNextAsync(ep1, null, cfg, default);
        check(http.Requests.Count == 1 && warmerB.Recent().Single().Result == "done" && warmerB.Recent().Single().Bytes == 100 && warmerB.Recent()[0].Episode == "S01E02", "prewarm: with no Content-Range there is no tail request");
        await warmerB.PrewarmNextAsync(ep1, null, cfg, default);
        now = now.AddHours(5); await warmerB.PrewarmNextAsync(ep1, null, cfg, default);
        check(http.Requests.Count == 1, "prewarm: the same file within six hours makes no requests");
        now = now.AddHours(2); await warmerB.PrewarmNextAsync(ep1, null, cfg, default);
        check(http.Requests.Count == 2, "prewarm: after six hours the file is warmed again");

        http.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
        now = now.AddHours(10);
        await warmerB.PrewarmNextAsync(ep1, null, cfg, default);
        check(warmerB.Recent()[0].Result == "failed", "prewarm: a TorrServer error is a failed record, not an exception");
        var before = http.Requests.Count;
        await warmerB.PrewarmNextAsync(ep1, null, cfg, default);
        check(http.Requests.Count == before + 1, "prewarm: a failed file may be retried at once");
    }
}
