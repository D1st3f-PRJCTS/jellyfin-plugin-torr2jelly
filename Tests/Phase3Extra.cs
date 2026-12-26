using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Phase 3, second pass: Jellyfin's media streams, the movie upgrade run, task failures, real ranges.</summary>
public static partial class Phase3Tests
{
    public static async Task RunExtraAsync(Action<bool, string> check)
    {
        MediaStreamsTests(check);
        await MovieUpgradeTests(check);
        await TaskFailureTests(check);
        await RangePrewarmTests(check);
    }

    // ---------------------------------------------------------------- streams
    private static void MediaStreamsTests(Action<bool, string> check)
    {
        using var scratch = new TempDir();
        var streams = new Dictionary<Guid, List<MediaStream>>();
        var manager = DispatchProxy.Create<IMediaSourceManager, Proxy>();
        ((Proxy)(object)manager).Handler = (m, a) =>
        {
            if (m.Name != "GetMediaStreams") return null;
            var id = a![0] is Guid g ? g : (Guid)a[0]!.GetType().GetProperty("ItemId")!.GetValue(a[0])!;
            return streams.TryGetValue(id, out var list) ? list : new List<MediaStream>();
        };
        var previous = BaseItem.MediaSourceManager;
        BaseItem.MediaSourceManager = manager;
        try
        {
            Episode Item(params MediaStream[] s) { var e = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(scratch.Path, "x.strm") }; streams[e.Id] = s.ToList(); return e; }
            MediaStream Audio(string? lang, string? title = null) => new() { Type = MediaStreamType.Audio, Language = lang, Title = title };
            var strm = Path.Combine(scratch.Path, "none.strm");

            var eng = Item(Audio("eng"));
            check(AudioEvidence.StreamAudio(eng).Single() == ("eng", null), "streams: the audio tracks of the item are read through Jellyfin's media source manager");
            var j = AudioEvidence.Judge(strm, eng, "Show 1080p", false, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Lacks && j.Source == "streams", "streams: only eng is NotUkrainian from 'streams'");
            j = AudioEvidence.Judge(strm, eng, "Show 1080p UKR", false, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Lacks && j.Source == "streams", "streams: a probed eng track outranks a UKR release name");
            j = AudioEvidence.Judge(strm, Item(Audio("eng"), Audio("ukr")), null, true, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Has && j.Source == "streams", "streams: a ukr track is Ukrainian, the mark notwithstanding");
            j = AudioEvidence.Judge(strm, Item(Audio("und")), "Show 1080p 2xUkr/Eng", false, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Has && j.Source == "release_name", "streams: only und passes on to the release name");
            j = AudioEvidence.Judge(strm, Item(Audio("und")), null, false, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Unknown, "streams: only und and no name is Unknown");
            j = AudioEvidence.Judge(strm, Item(Audio("und")), "Show 1080p", true, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Lacks && j.Source == "release_name", "streams: und, a plain name and the mark is NotUkrainian");
            j = AudioEvidence.Judge(strm, Item(Audio("und", "Українська")), null, false, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Has && j.Source == "streams", "streams: the title 'Українська' on an und track is Ukrainian");
            j = AudioEvidence.Judge(strm, Item(new MediaStream { Type = MediaStreamType.Video, Language = "eng" }, new MediaStream { Type = MediaStreamType.Subtitle, Language = "eng" }), null, false, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Unknown, "streams: video and subtitle streams say nothing about audio");
            check(AudioEvidence.Judge(strm, Item(), null, false, "uk").Verdict == AudioEvidence.Verdict.Unknown, "streams: an item with no streams is Unknown");

            var dir = Directory.CreateDirectory(Path.Combine(scratch.Path, "n")).FullName;
            File.WriteAllText(Path.Combine(dir, "E.nfo"), "<episodedetails><fileinfo><streamdetails><audio><language>ukr</language></audio></streamdetails></fileinfo></episodedetails>");
            j = AudioEvidence.Judge(Path.Combine(dir, "E.strm"), eng, "Show 1080p", true, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Has && j.Source == "nfo", "streams: the .nfo outranks the streams");
            File.WriteAllText(Path.Combine(dir, "F.nfo"), "<episodedetails><fileinfo><streamdetails><audio><language>eng</language></audio></streamdetails></fileinfo></episodedetails>");
            j = AudioEvidence.Judge(Path.Combine(dir, "F.strm"), Item(Audio("ukr")), null, false, "uk");
            check(j.Verdict == AudioEvidence.Verdict.Lacks && j.Source == "nfo", "streams: an eng .nfo outranks a ukr stream");

            // Scan: a movie whose probed audio is eng only, with no mark, is a target with evidence 'streams'
            using var f = new SeriesFixture();
            f.Config.Categories = new() { new("Shows", "shows", "show", new() { 5000 }, true), new("Movies", "movies", "movie", new() { 2000 }, true) };
            var svc = f.NewUpgrade();
            var folder = Directory.CreateDirectory(Path.Combine(f.Config.MediaRootPath, "movies", "Probed (2020)")).FullName;
            var file = Path.Combine(folder, "Probed (2020).strm");
            File.WriteAllText(file, "http://torrserver.test/stream?link=" + Hex('a') + "&index=1&play\n");
            var probed = Item(Audio("eng"));
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "Probed", "Probed", 2020, file, null, 1, null) };
            svc.FindItem = p => p == file ? probed : null;
            var targets = svc.Scan(new Dictionary<string, string>(), "uk");
            check(targets.Count == 1 && targets[0].Evidence == "streams" && targets[0].Season == null, "upgrade scan: a probed eng-only item with no mark is a target, evidence 'streams'");
            streams[probed.Id] = new List<MediaStream> { Audio("eng"), Audio("ukr") };
            check(svc.Scan(new Dictionary<string, string>(), "uk").Count == 0, "upgrade scan: once a ukr track is probed it is no target");
            streams[probed.Id] = new List<MediaStream>();
            check(svc.Scan(new Dictionary<string, string>(), "uk").Count == 0, "upgrade scan: an unprobed item with no mark is never assumed to lack it");
        }
        finally { BaseItem.MediaSourceManager = previous; }
    }

    // ---------------------------------------------------------------- movie upgrade
    private static async Task MovieUpgradeTests(Action<bool, string> check)
    {
        const string Plain = "The Quiver 1999 2160p Remux";
        const string Ukr = "The Quiver 1999 1080p WEB-DL UKR";

        // the first version: a release with no Ukrainian audio in its name
        async Task<(Fixture F, string Folder, string Old, AudioUpgradeService Svc, RecordingChannel Rec, Notifier Notifier)> Stage()
        {
            var f = new Fixture();
            f.ReleaseTitle = Plain;
            var first = await f.Service.AddAsync(603, default);
            if (first.Status != "stream") throw new Exception("fixture: the first version was not added: " + first.Reason);
            var old = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).Single();
            var rec = new RecordingChannel();
            var notifier = new Notifier(new[] { rec }, NullLogger<Notifier>.Instance) { SendGap = TimeSpan.Zero };
            await notifier.StartAsync(default);
            var guard = new WatchedStateGuard(DispatchProxy.Create<ILibraryManager, Proxy>(), DispatchProxy.Create<IUserDataManager, Proxy>(), DispatchProxy.Create<MediaBrowser.Controller.Library.IUserManager, Proxy>(), NullLogger<WatchedStateGuard>.Instance);
            var svc = f.NewUpgrade(guard, notifier);
            svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, old, "tt0700603", 603, null) };
            svc.NoteAddedWithoutPreferredAudio(new[] { old }, Plain);
            f.UseTorrent(Fixture.Variant()); // what the Ukrainian release will be: another torrent, same single file
            f.ReleaseTitle = Ukr;
            return (f, Path.GetDirectoryName(old)!, old, svc, rec, notifier);
        }

        FieldInfo FreshField() => typeof(WatchedStateGuard).GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // ---- success
        {
            var (f, folder, old, svc, rec, notifier) = await Stage();
            using (f)
            {
                var guardFresh = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)FreshField().GetValue(typeof(AudioUpgradeService).GetField("_guard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(svc))!;
                var report = await svc.RunAsync(true, default);
                var entry = svc.Status().Single();
                var strms = Directory.GetFiles(folder, "*.strm");
                check(report.Added == 1 && entry.State == "added" && entry.Kind == "movie" && entry.Evidence == "release_name" && entry.ReleaseTitle == Ukr, "movie upgrade: the Ukrainian release is added, state 'added'");
                check(strms.Length == 2 && File.Exists(old) && strms.Any(p => p != old && Path.GetFileName(p).Contains("UKR")), "movie upgrade: a second .strm named UKR appears, the old one stays");
                check(entry.Candidates.Count(c => c.Picked) == 1 && entry.Candidates.Single(c => c.Picked).Title == Ukr && entry.LastCandidatesUtc != null, "movie upgrade: the candidates are recorded, the taken one is Picked");
                check(guardFresh.IsEmpty, "movie upgrade: MarkFresh is not called for a version of a movie that is there");
                for (var i = 0; i < 200 && !rec.Got.ToArray().Any(g => g.Kind == NotificationKind.AudioVersionAdded); i++) await Task.Delay(10);
                var note = rec.Got.ToArray().SingleOrDefault(g => g.Kind == NotificationKind.AudioVersionAdded);
                check(note != null && note.Text.Contains("The Quiver") && note.Text.Contains(Ukr) && note.Text.Contains("UKR"), "movie upgrade: a UkrVersionAdded notification arrives");
                await notifier.StopAsync(default);
            }
        }

        // ---- no Ukrainian audio in the offer
        {
            var (f, folder, old, svc, rec, notifier) = await Stage();
            using (f)
            {
                f.ReleaseTitle = Plain + " Sub Ukr";
                await svc.RunAsync(true, default);
                var entry = svc.Status().Single();
                check(entry.State == "waiting" && entry.Candidates.Any(c => c.Rejection == "no_preferred_audio" && !c.Picked) && entry.Message!.Contains("жодна з озвучкою бажаною мовою"), "movie upgrade: a release without UKR audio leaves the movie waiting");
                check(f.Uploads == 1 && Directory.GetFiles(folder, "*.strm").Length == 1, "movie upgrade: nothing is uploaded or written");
                check(!rec.Got.ToArray().Any(g => g.Kind == NotificationKind.AudioVersionAdded), "movie upgrade: no notification when nothing was added");
                await notifier.StopAsync(default);
            }
        }

        // ---- two movie files: ambiguous
        {
            var (f, folder, old, svc, rec, notifier) = await Stage();
            using (f)
            {
                f.UseTorrent(MultiFile("Pack", ("The.Quiver.1999.mkv", 900000000), ("The.Quiver.1999.Extended.mkv", 900000000)));
                var uploadsBefore = f.Uploads;
                await svc.RunAsync(true, default);
                var entry = svc.Status().Single();
                check(entry.State == "waiting" && entry.Candidates.Any(c => c.Rejection == "ambiguous_files") && f.Uploads == uploadsBefore && Directory.GetFiles(folder, "*.strm").Length == 1, "movie upgrade: a torrent with two movie files is ambiguous, refused before any upload");
                await notifier.StopAsync(default);
            }
        }

        // ---- TorrServer lists other files than the .torrent says: the uploaded torrent is removed again
        {
            var (f, folder, old, svc, rec, notifier) = await Stage();
            using (f)
            {
                f.WrongActualFile = true;
                var uploadsBefore = f.Uploads; var removalsBefore = f.Removals;
                await svc.RunAsync(true, default);
                var entry = svc.Status().Single();
                check(entry.State == "waiting" && f.Uploads == uploadsBefore + 1 && f.Removals > removalsBefore && !f.Present && Directory.GetFiles(folder, "*.strm").Length == 1, "movie upgrade: a torrent TorrServer reads differently is removed again, nothing is written");
                check(entry.Candidates.Any(c => c.Rejection is "file_metadata_mismatch" or "metadata_pending" && !c.Picked), "movie upgrade: the refusal is recorded");
                await notifier.StopAsync(default);
            }
        }
    }

    // ---------------------------------------------------------------- task failures
    private static async Task TaskFailureTests(Action<bool, string> check)
    {
        using var f = new SeriesFixture();
        var rec = new RecordingChannel();
        var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var notifier = new Notifier(new[] { rec }, NullLogger<Notifier>.Instance) { Clock = () => now, SendGap = TimeSpan.Zero };
        await notifier.StartAsync(default);
        EventHandler<TaskCompletionEventArgs>? handler = null;
        var tasks = DispatchProxy.Create<ITaskManager, Proxy>();
        ((Proxy)(object)tasks).Handler = (m, a) =>
        {
            if (m.Name == "add_TaskCompleted") handler = (EventHandler<TaskCompletionEventArgs>?)Delegate.Combine(handler, (Delegate?)a![0]);
            if (m.Name == "remove_TaskCompleted") handler = (EventHandler<TaskCompletionEventArgs>?)Delegate.Remove(handler, (Delegate?)a![0]);
            return null;
        };
        var daemon = new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, f, f.AppPaths);
        var monitor = new HealthMonitor(notifier, daemon, tasks, f.AppPaths, NullLogger<HealthMonitor>.Instance) { Clock = () => now, IsTorrServerUp = () => true };
        check(handler == null, "task failures: nothing is subscribed before the monitor starts");
        await monitor.StartAsync(default);
        check(handler != null, "task failures: StartAsync subscribes to TaskCompleted");

        void Raise(TaskCompletionStatus status, string key, string? error = null, string name = "Нові серії")
            => handler!(tasks, new TaskCompletionEventArgs(null!, new TaskResult { Status = status, Key = key, Name = name, ErrorMessage = error }));
        async Task<List<string>> Settle()
        {
            var marker = "flush" + Guid.NewGuid().ToString("N");
            notifier.Publish(NotificationKind.Test, marker);
            for (var i = 0; i < 200 && !rec.Got.ToArray().Any(g => g.Text == marker); i++) await Task.Delay(10);
            return rec.Got.ToArray().Where(g => g.Kind != NotificationKind.Test).Select(g => g.Text).ToList();
        }

        Raise(TaskCompletionStatus.Failed, "Torr2JellyNewEpisodesTask", "GET http://x/api?apikey=SECRET failed", "Нові серії");
        var texts = await Settle();
        check(texts.Count == 1 && texts[0].Contains("Нові серії") && !texts[0].Contains("SECRET") && !texts[0].Contains("apikey") && rec.Got.ToArray().Any(g => g.Kind == NotificationKind.Failure), "task failures: one Failure message with the task's name and without the secret");
        Raise(TaskCompletionStatus.Failed, "Torr2JellyNewEpisodesTask", "again");
        check((await Settle()).Count == 1, "task failures: the same task failing again is not repeated");
        Raise(TaskCompletionStatus.Failed, "SomeOtherPluginTask", "x");
        check((await Settle()).Count == 1, "task failures: a task of another plugin is ignored");
        Raise(TaskCompletionStatus.Completed, "Torr2JellyTorrSync");
        Raise(TaskCompletionStatus.Cancelled, "Torr2JellyTorrSync");
        check((await Settle()).Count == 1, "task failures: Completed and Cancelled say nothing");
        Raise(TaskCompletionStatus.Failed, "torr2jellytorrsync", null, "Синхронізація");
        texts = await Settle();
        check(texts.Count == 2 && texts[1].Contains("Синхронізація") && !texts[1].Contains(": "), "task failures: the key is matched without case; no error text is fine");
        Raise(TaskCompletionStatus.Failed, "Torr2JellyOther", new string('e', 1000));
        texts = await Settle();
        check(texts.Count == 3 && texts[2].Length < 450, "task failures: a long error is cut");
        await monitor.StopAsync(default);
        check(handler == null, "task failures: StopAsync unsubscribes");
        await notifier.StopAsync(default);
    }

    // ---------------------------------------------------------------- ranges
    private static async Task RangePrewarmTests(Action<bool, string> check)
    {
        const long Mb = 1024L * 1024;
        using var f = new SeriesFixture();
        var cfg = f.Config;
        var series = new Series { Id = Guid.NewGuid(), Name = "Show", Path = f.SeriesDir };
        var lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)lib).Handler = (m, a) => m.Name == "GetItemById" && !m.IsGenericMethod ? series : null;
        var daemon = new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, f, f.AppPaths);
        var sessions = DispatchProxy.Create<MediaBrowser.Controller.Session.ISessionManager, Proxy>();
        var hash = await f.Have("A", "Show S01E01-02 1080p", 1, 1, 2);
        var playingPath = Path.Combine(f.SeriesDir, f.Strm().Single(kv => kv.Value == hash && kv.Key.Contains("S01E01")).Key);
        var playing = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = playingPath, ParentIndexNumber = 1, IndexNumber = 1 };
        cfg.PrewarmMegabytes = 8;

        // A TorrServer that honours Range over a virtual file of the given length.
        HttpResponseMessage Serve(HttpRequestMessage r, long total, bool honour = true)
        {
            if (!honour) return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[total]) };
            var range = r.Headers.Range!.Ranges.Single();
            var a = range.From ?? 0; var b = Math.Min(range.To ?? total - 1, total - 1);
            var body = new byte[b - a + 1];
            for (var i = 0; i < body.Length; i += 4096) body[i] = (byte)((a + i) / 4096 % 251);
            var resp = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(a, b, total);
            return resp;
        }

        async Task<(FakeHttp Http, NextEpisodePrewarmer Warmer)> Run(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            var http = new FakeHttp { Respond = respond };
            var warmer = new NextEpisodePrewarmer(sessions, lib, f.Engine, daemon, http, NullLogger<NextEpisodePrewarmer>.Instance);
            await warmer.PrewarmNextAsync(playing, null, cfg, default);
            return (http, warmer);
        }

        var (h1, w1) = await Run(r => Serve(r, 40 * Mb));
        check(h1.Requests.Count == 2 && h1.Requests[0].Headers["Range"] == $"bytes=0-{8 * Mb - 1}" && h1.Requests[1].Headers["Range"] == $"bytes={32 * Mb}-{40 * Mb - 1}", "ranges: head 8 MB from 0 and tail 8 MB from total-8MB are asked for exactly");
        check(w1.Recent().Single().Bytes == 16 * Mb && w1.Recent().Single().Result == "done", "ranges: 16 MB were read in all");

        var (h2, w2) = await Run(r => Serve(r, 40 * Mb, honour: false));
        check(h2.Requests.Count == 1 && w2.Recent().Single().Bytes == 8 * Mb && w2.Recent().Single().Result == "done", "ranges: a server that ignores Range gives at most 8 MB read and no tail request");

        var (h3, w3) = await Run(r => Serve(r, 10 * Mb));
        check(h3.Requests.Count == 1 && w3.Recent().Single().Bytes == 8 * Mb, "ranges: a file shorter than head + tail is one request");
        var (h4, w4) = await Run(r => Serve(r, 5 * Mb));
        check(h4.Requests.Count == 1 && w4.Recent().Single().Bytes == 5 * Mb, "ranges: a file shorter than the head is read whole, once");
        var (h5, w5) = await Run(r => Serve(r, 16 * Mb));
        check(h5.Requests.Count == 1, "ranges: a file of exactly head + tail is one request");

        foreach (var status in new[] { System.Net.HttpStatusCode.NotFound, System.Net.HttpStatusCode.ServiceUnavailable })
        {
            var http = new FakeHttp { Respond = _ => new HttpResponseMessage(status) };
            var warmer = new NextEpisodePrewarmer(sessions, lib, f.Engine, daemon, http, NullLogger<NextEpisodePrewarmer>.Instance);
            await warmer.PrewarmNextAsync(playing, null, cfg, default);
            check(warmer.Recent().Single().Result == "failed" && http.Requests.Count == 1, $"ranges: {(int)status} is a failed record");
            http.Respond = r => Serve(r, 40 * Mb);
            await warmer.PrewarmNextAsync(playing, null, cfg, default);
            check(warmer.Recent().Count == 2 && warmer.Recent()[0].Result == "done" && http.Requests.Count == 3, $"ranges: after {(int)status} the file is warmed again at once");
        }
    }
}
