using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Web patcher, run journal, requests (store and service), request-driven placeholders and the settings bounds.</summary>
public static class UiTests
{
    private static IApplicationPaths PathsIn(string dir)
    {
        Directory.CreateDirectory(dir);
        var paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)paths).Handler = (m, _) => m.Name == "get_DataPath" ? dir : m.Name.StartsWith("get_") ? dir : null;
        return paths;
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "t2j-ui-test-" + Guid.NewGuid().ToString("N"));

    private static ILibraryManager EmptyLibrary()
    {
        var lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)lib).Handler = (m, _) => m.Name switch
        {
            "GetItemList" => new List<BaseItem>(),
            "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo>(),
            _ => null
        };
        return lib;
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        WebPatcherChecks(check);
        JournalChecks(check);
        StoreChecks(check);
        await ServiceChecks(check);
        await EpisodesChecks(check);
        await MoviesChecks(check);
        SettingsChecks(check);
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void WebPatcherChecks(Action<bool, string> check)
    {
        var current = WebPatcher.BuildScriptTag();
        foreach (var tag in new[]
        {
            "<script defer src=\"/Plugins/Torr2Jelly/search.js\"></script>",
            "<script src=\"../Plugins/Torr2Jelly/search.js?v=1.2.3.0\" defer></script>",
            "<SCRIPT defer src=\"/web/torr2jellysearch.js\" type=\"text/javascript\"></SCRIPT>",
            "<script defer src=\"/jf/Plugins/Torr2Jelly/search.js?v=9\">\n</script>",
        })
        {
            var cleaned = WebPatcher.RemoveScriptTags("<head><title>x</title>" + tag + "</head>", out var changed);
            check(changed && cleaned == "<head><title>x</title></head>", "old tag removed: " + tag[..30]);
        }

        var many = WebPatcher.RemoveScriptTags("<head>" + "<script src=\"/Plugins/Torr2Jelly/search.js\"></script>" + "<script src=\"a.js\"></script>" + "<script src=\"torr2jellysearch.js?v=2\" defer></script></head>", out var ch);
        check(ch && many == "<head><script src=\"a.js\"></script></head>", "several copies are removed, a foreign tag is kept");
        var foreign = "<head><script src=\"/Plugins/Other/search.js\"></script><script src=\"/main.bundle.js\"></script></head>";
        check(WebPatcher.RemoveScriptTags(foreign, out ch) == foreign && !ch, "foreign tags are not touched and changed=false");

        // RemoveLegacyScriptTags on a real folder
        var dir = TempDir();
        try
        {
            Directory.CreateDirectory(dir);
            var index = Path.Combine(dir, "index.html");
            File.WriteAllText(index, "<html><head>" + current + "</head></html>");
            WebPatcher.RemoveLegacyScriptTags(NullLogger.Instance, dir);
            check(File.ReadAllText(index) == "<html><head></head></html>" && !File.Exists(index + ".t2j-tmp"), "a legacy tag is cleaned from index.html and no temp file stays");

            var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(index, stamp);
            WebPatcher.RemoveLegacyScriptTags(NullLogger.Instance, dir);
            check(File.GetLastWriteTimeUtc(index) == stamp && !File.Exists(index + ".t2j-tmp"), "a page without the tag is not rewritten");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }

        // ApplyScriptTag
        var stale = "<script defer src=\"../Plugins/Torr2Jelly/search.js?v=0.0.1\"></script>";
        var applied = WebPatcher.ApplyScriptTag("<head>" + stale + "</head>", current, out ch);
        check(ch && applied == "<head>" + current + "</head>", "a stale tag is replaced by the current one");
        applied = WebPatcher.ApplyScriptTag("<head>" + current + "</head>", current, out ch);
        check(!ch && applied == "<head>" + current + "</head>", "the exact current tag changes nothing");
        applied = WebPatcher.ApplyScriptTag("<head>" + stale + stale + "</head>", current, out ch);
        check(ch && applied == "<head>" + current + "</head>", "duplicates collapse to one current tag");
        applied = WebPatcher.ApplyScriptTag("<head></HEAD>", current, out ch);
        check(ch && applied == "<head>" + current + "</HEAD>", "a missing tag is inserted before </head>");
        check(WebPatcher.ApplyScriptTag("<body></body>", current, out ch) == null && !ch, "no </head>: nothing is inserted");
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void JournalChecks(Action<bool, string> check)
    {
        var dir = TempDir();
        try
        {
            var paths = PathsIn(dir);
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var j = new RunJournal(paths, NullLogger<RunJournal>.Instance) { Clock = () => now };
            var recorded = new List<RunRecordDto>();
            j.Recorded += r => recorded.Add(r);
            j.Recorded += _ => throw new InvalidOperationException("listener bug");

            var scope = j.Begin("sync", "manual");
            var r0 = j.Recent().Single();
            check(r0.Outcome == "running" && r0.Kind == "sync" && r0.Trigger == "manual" && r0.FinishedUtc == null, "Begin records a running entry");
            check(j.LastFinished("sync") == null, "a running entry is not a finished run");
            now = now.AddMinutes(2);
            scope.Succeed(new RunSummary(new() { ["synced"] = 3 }, "text"));
            scope.Fail(new InvalidOperationException("late"));
            scope.Dispose();
            var done = j.Recent().Single();
            check(done.Outcome == "ok" && done.Counts["synced"] == 3 && done.Summary == "text" && done.Error == null && done.FinishedUtc == now, "exactly the first outcome is kept");
            check(recorded.Count == 1 && recorded[0].Outcome == "ok", "Recorded fires once, and a throwing listener does not break recording");

            using (var s = j.Begin("movies")) { s.Fail(new OperationCanceledException()); }
            check(j.Recent()[0].Outcome == "cancelled" && j.Recent()[0].Error == "cancelled", "Fail with OperationCanceledException is cancelled");
            using (var s = j.Begin("episodes")) { s.Fail(new InvalidOperationException("secret http://x?apikey=KEY")); }
            var failed = j.Recent()[0];
            check(failed.Outcome == "failed" && failed.Error == "InvalidOperationException" && !(failed.Error ?? "").Contains("KEY"), "Describe gives the type only, never the message");
            check(RunJournal.Describe(new TmdbException("tmdb_auth")) == "TMDb: tmdb_auth" && RunJournal.Describe(new DiscoveryException("discovery_busy")) == "discovery_busy", "Describe: TMDb and discovery codes");
            using (var s = j.Begin("request")) { }
            check(j.Recent()[0].Outcome == "cancelled" && j.Recent()[0].Error == "interrupted", "a scope disposed without an outcome is cancelled/interrupted");
            using (var s = j.Begin("request")) { s.Skip("nothing"); }
            check(j.Recent()[0].Outcome == "skipped", "Skip records skipped");

            for (var i = 0; i < 120; i++) { using var s = j.Begin("sync"); s.Succeed(new RunSummary(new())); }
            check(j.Recent(500).Count == 100, "the journal keeps at most 100 records");

            var again = new RunJournal(paths, NullLogger<RunJournal>.Instance);
            check(again.Recent(500).Count == 100 && File.Exists(Path.Combine(dir, "torr2jelly-runs.json")), "the file is read back by a new instance");

            // a run left "running" in the file becomes cancelled/interrupted
            var path2 = TempDir();
            var paths2 = PathsIn(path2);
            File.WriteAllText(Path.Combine(path2, "torr2jelly-runs.json"), JsonSerializer.Serialize(new[]
            {
                new RunRecordDto { Kind = "sync", Outcome = "running", StartedUtc = now },
                new RunRecordDto { Kind = "movies", Outcome = "ok", StartedUtc = now.AddHours(-1) }
            }));
            var reloaded = new RunJournal(paths2, NullLogger<RunJournal>.Instance).Recent();
            check(reloaded.Count == 2 && reloaded[0].Outcome == "cancelled" && reloaded[0].Error == "interrupted" && reloaded[1].Outcome == "ok", "a stored running run is reported as interrupted");
            Directory.Delete(path2, true);

            var broken = TempDir();
            File.WriteAllText(Path.Combine(PathsIn(broken).DataPath, "torr2jelly-runs.json"), "{ not json");
            check(new RunJournal(PathsIn(broken), NullLogger<RunJournal>.Instance).Recent().Count == 0, "a broken journal file starts empty");
            Directory.Delete(broken, true);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static WatchRequest Req(string kind, int tmdb, Guid user, string status = RequestStatus.Pending, DateTime? created = null) =>
        new() { Kind = kind, TmdbId = tmdb, Title = "T" + tmdb, UserId = user, UserName = "u", Status = status, CreatedUtc = created ?? DateTime.UtcNow };

    private static void StoreChecks(Action<bool, string> check)
    {
        var dir = TempDir();
        try
        {
            var paths = PathsIn(dir);
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var store = new RequestStore(paths, NullLogger<RequestStore>.Instance) { Clock = () => now };
            var alice = Guid.NewGuid(); var bob = Guid.NewGuid();
            var a = store.Add(Req("movie", 603, alice, created: now));
            check(store.Get(a.Id)?.TmdbId == 603 && store.All().Count == 1, "Add then Get/All");
            store.Get(a.Id)!.Title = "mutated";
            check(store.Get(a.Id)!.Title == "T603", "reads return copies");
            check(store.FindOpen("movie", 603)?.Id == a.Id && store.FindOpen("series", 603) == null, "FindOpen matches kind and id");
            store.Update(a.Id, r => r.Status = RequestStatus.Rejected);
            check(store.FindOpen("movie", 603) == null, "a rejected request is not open");
            check(store.Update(Guid.NewGuid(), _ => { }) == null, "Update of an unknown id returns null");

            var s1 = store.Add(Req("series", 4242, alice, RequestStatus.Approved, now));
            store.Add(Req("series", 99, alice, RequestStatus.Pending, now));
            store.Add(Req("movie", 4243, alice, RequestStatus.Approved, now));
            check(store.IsRequestedSeries(4242) && !store.IsRequestedSeries(99) && !store.IsRequestedSeries(4243) && !store.IsRequestedSeries(null) && !store.IsRequestedSeries(0), "IsRequestedSeries: only approved series");
            check(store.CountCreatedSince(alice, now.AddMinutes(-1)) == 4 && store.CountCreatedSince(alice, now.AddMinutes(1)) == 0 && store.CountCreatedSince(bob, now.AddDays(-9)) == 0, "CountCreatedSince");

            var reread = new RequestStore(paths, NullLogger<RequestStore>.Instance) { Clock = () => now };
            check(reread.All().Count == 4 && reread.Get(s1.Id)?.Status == RequestStatus.Approved, "requests survive a reload");
            check(reread.Remove(s1.Id) && !reread.Remove(s1.Id) && new RequestStore(paths, NullLogger<RequestStore>.Instance).All().Count == 3, "Remove is saved and not repeatable");

            // pruning of old closed requests happens on Add
            var old = store.Add(Req("movie", 700, alice, RequestStatus.Rejected, now.AddDays(-400)));
            store.Update(old.Id, r => r.DecidedUtc = now.AddDays(-181));
            var ready = store.Add(Req("movie", 701, alice, RequestStatus.Approved, now.AddDays(-400)));
            store.Update(ready.Id, r => r.ReadyUtc = now.AddDays(-200));
            var fresh = store.Add(Req("movie", 702, alice, RequestStatus.Rejected, now.AddDays(-10)));
            store.Update(fresh.Id, r => r.DecidedUtc = now.AddDays(-10));
            store.Add(Req("movie", 703, alice, RequestStatus.Pending, now));
            check(store.Get(old.Id) == null && store.Get(ready.Id) == null && store.Get(fresh.Id) != null, "closed requests older than 180 days are pruned, newer stay");

            // broken file
            var bdir = TempDir();
            var bpaths = PathsIn(bdir);
            var file = Path.Combine(bdir, "torr2jelly-requests.json");
            File.WriteAllText(file, "[ broken");
            var bs = new RequestStore(bpaths, NullLogger<RequestStore>.Instance);
            check(bs.All().Count == 0 && File.Exists(file + ".broken") && File.ReadAllText(file + ".broken") == "[ broken", "broken JSON: empty list and a .broken copy");
            Directory.Delete(bdir, true);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task ServiceChecks(Action<bool, string> check)
    {
        check(RequestService.NormalizeKind(" Movie ") == "movie" && RequestService.NormalizeKind("TV") == "series" && RequestService.NormalizeKind("show") == "series" && RequestService.NormalizeKind("series") == "series" && RequestService.NormalizeKind("x") == null && RequestService.NormalizeKind(null) == null, "NormalizeKind");
        check(RequestService.SanitizePoster("https://image.tmdb.org/t/p/w500/abc.jpg") == "https://image.tmdb.org/t/p/w500/abc.jpg" &&
              RequestService.SanitizePoster("  https://image.tmdb.org/t/p/original/a-b_c.png ") == "https://image.tmdb.org/t/p/original/a-b_c.png", "SanitizePoster accepts TMDb image urls");
        foreach (var bad in new[] { "http://image.tmdb.org/t/p/w500/a.jpg", "https://evil.test/t/p/w500/a.jpg", "https://image.tmdb.org/t/p/w500/a.jpg?x=1", "https://image.tmdb.org/t/p/w500/../a.jpg", "https://image.tmdb.org.evil.test/t/p/w5/a.jpg", "https://image.tmdb.org/t/p/w500/a b.jpg", "", null })
        {
            check(RequestService.SanitizePoster(bad) == null, "SanitizePoster rejects " + (bad ?? "null"));
        }

        check(RequestService.SanitizePoster("https://image.tmdb.org/t/p/w500/" + new string('a', 300)) == null, "SanitizePoster rejects over-long urls");

        using var f = new Fixture();
        var cfg = Plugin.Instance!.Configuration!;
        var paths = (IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
        var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
        var store = new RequestStore(paths, NullLogger<RequestStore>.Instance);
        var jobs = new DiscoveryJobs(f.Service, NullLogger<DiscoveryJobs>.Instance);
        var movies = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance);
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var svc = new RequestService(store, f.Engine, tmdb, jobs, null!, movies, EmptyLibrary(), NullLogger<RequestService>.Instance) { Clock = () => now };
        var alice = new RequestUser(Guid.NewGuid(), "alice", false);
        var bob = new RequestUser(Guid.NewGuid(), "bob", false);
        var carol = new RequestUser(Guid.NewGuid(), "carol", false);
        var admin = new RequestUser(Guid.NewGuid(), "root", true);

        cfg.RequestsEnabled = false;
        check((await svc.CreateAsync(alice, "movie", 603, null, default)).Error == "requests_disabled", "disabled requests are refused");
        cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = false; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;
        check((await svc.CreateAsync(alice, "book", 603, null, default)).Error == "invalid_kind", "invalid kind");
        check((await svc.CreateAsync(alice, "movie", 0, null, default)).Error == "invalid_id" && (await svc.CreateAsync(alice, "movie", -5, null, default)).Error == "invalid_id", "invalid id");

        var first = await svc.CreateAsync(alice, "movie", 603, "https://evil.test/p.jpg", default);
        check(first.Error == null && first.Request!.State == "pending" && first.Request.Title == "Сагайдак" && first.Request.PosterUrl == null && first.Request.Mine, "a user's request is stored pending with the TMDb title, a foreign poster dropped");
        check((await svc.CreateAsync(alice, "movie", 604, null, default)).Error == "quota_exceeded", "the quota stops a second title");
        var joined = await svc.CreateAsync(bob, "movie", 603, null, default);
        check(joined.Error == null && store.FindOpen("movie", 603)!.AlsoRequestedBy.SequenceEqual(new[] { bob.Id }) && store.CountCreatedSince(bob.Id, now.AddDays(-7)) == 0 && store.All().Count == 1, "a second user joins the open request without spending quota");
        check((await svc.CreateAsync(bob, "movie", 603, null, default)).Error == null && store.FindOpen("movie", 603)!.AlsoRequestedBy.Count == 1, "joining twice does not duplicate");
        check(svc.GetConfig(alice).Limit == 1 && svc.GetConfig(alice).Used == 1 && svc.GetConfig(admin).Limit == 0, "config shows the limit for users and none for admins");

        // withdraw
        var req = store.FindOpen("movie", 603)!;
        check(svc.Withdraw(req.Id, carol) == "forbidden" && svc.Withdraw(Guid.NewGuid(), carol) == "not_found", "a stranger cannot withdraw, an unknown id is not_found");
        check(svc.Withdraw(req.Id, bob) == null && store.Get(req.Id)!.AlsoRequestedBy.Count == 0 && store.Get(req.Id)!.UserId == alice.Id, "a joined user leaves; the request stays");
        await svc.CreateAsync(bob, "movie", 603, null, default);
        check(svc.Withdraw(req.Id, alice) == null && store.Get(req.Id)!.UserId == bob.Id && store.Get(req.Id)!.AlsoRequestedBy.Count == 0, "the owner withdraws: the joined user takes over");
        check(svc.Withdraw(req.Id, bob) == null && store.Get(req.Id) == null, "the last owner removes the request");
        check(store.All().Count == 0 && store.FindOpen("movie", 603) == null && svc.List(alice, false).Count == 0 && svc.List(admin, true).Count == 0, "a withdrawn request is gone from Get/All/FindOpen/List");
        check(store.CountCreatedSince(alice.Id, now.AddDays(-7)) == 1 && store.CountCreatedSince(bob.Id, now.AddDays(-7)) == 0, "the withdrawn request still counts toward its creator (alice), not toward the one who took it over");
        check((await svc.CreateAsync(alice, "movie", 603, null, default)).Error == "quota_exceeded", "withdrawing and asking again does not get round the quota");
        check((await svc.CreateAsync(alice, "movie", 604, null, default)).Error == "quota_exceeded", "withdrawing and asking for another title does not either");
        now = now.AddDays(7).AddMinutes(1);
        var afterWindow = await svc.CreateAsync(alice, "movie", 603, null, default);
        check(afterWindow.Error == null && afterWindow.Request != null && store.FindOpen("movie", 603) != null, "once the window has passed the user may ask again");
        var again = afterWindow.Request!;
        await svc.CreateAsync(bob, "movie", 603, null, default);
        check(svc.Withdraw(again.Id, admin) == null && store.Get(again.Id) == null && store.FindOpen("movie", 603) == null, "an administrator removes any request");
        check(store.CountCreatedSince(alice.Id, now.AddDays(-7)) == 1, "an administrator's removal only marks the request: it still counts for its creator");

        // admin has no quota (title 603 is free again)
        cfg.RequestsPerUserLimit = 1;
        store.Add(Req("movie", 11, admin.Id, created: now)); store.Add(Req("movie", 12, admin.Id, created: now));
        var viaAdmin = await svc.CreateAsync(admin, "movie", 603, null, default);
        check(viaAdmin.Error == null && store.FindOpen("movie", 603)!.Status == RequestStatus.Approved, "an administrator has no quota, and the request is approved at once");

        // reject
        store.Remove(store.FindOpen("movie", 603)!.Id);
        var pend = (await svc.CreateAsync(carol, "movie", 603, null, default)).Request!;
        var rejected = svc.Reject(pend.Id, admin, "  no thanks  ");
        check(rejected!.State == "rejected" && rejected.Note == "no thanks" && store.FindOpen("movie", 603) == null && svc.Reject(Guid.NewGuid(), admin, null) == null, "Reject records the note; the title is no longer open");
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task EpisodesChecks(Action<bool, string> check)
    {
        using (var f = new SeriesFixture())
        {
            var store = new RequestStore(f.Paths, NullLogger<RequestStore>.Instance);
            f.Placeholder();
            f.Air(1, 3);
            f.Offer("B", "Show S01E01-03 1080p UKR", 1, 1, 3);
            f.Config.AutoEpisodesFillPlaceholders = false;
            var service = f.NewService(requests: store);
            await service.RunAsync(true, null, default);
            check(f.Searches.Count == 0 && service.Status().Single().State == "placeholder", "a placeholder without a request is not searched (switch off)");

            store.Add(Req("series", 4242, Guid.NewGuid(), RequestStatus.Pending));
            await service.RunAsync(true, null, default);
            check(f.Searches.Count == 0 && service.Status().Single().State == "placeholder", "a pending request does not trigger a search");

            store.Add(Req("series", 4242, Guid.NewGuid(), RequestStatus.Approved));
            await service.RunAsync(true, null, default);
            check(f.Searches.Count > 0 && f.Strm().Count == 3, "an approved request makes the placeholder searched even with the switch off");
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task MoviesChecks(Action<bool, string> check)
    {
        using var f = new Fixture();
        var a = await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Quiver", 1999, "tt0700603", 603);
        var b = await f.Engine.CreateMoviePlaceholderAsync("Movies", "Alien", 1979, "tt0078748", 348);
        var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
        var paths = (IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
        var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance) { SearchDelay = TimeSpan.Zero, Clock = () => now };
        f.FindReturnsQuiver = true;
        f.MissingIds = true; // never verified: stays waiting
        await service.RunAsync(true, default);
        var both = service.Status();
        check(both.Count == 2, "both placeholders are looked at by a full run (setup)");
        var before = service.Status().ToDictionary(s => s.Key);
        var checkedAt = now.AddHours(3);
        now = checkedAt;
        var report = await service.RunAsync(true, default, onlyFolder: a.Folder);
        var after = service.Status().ToDictionary(s => s.Key);
        check(report.Checked == 1, "onlyFolder checks exactly one placeholder");
        check(after.ContainsKey(a.Folder!) && after[a.Folder!].LastCheckedUtc == checkedAt, "the requested placeholder is re-checked");
        check(before.Keys.All(after.ContainsKey), "the other placeholders' state is not forgotten");
        foreach (var key in before.Keys.Where(k => k != a.Folder))
        {
            check(after[key].LastCheckedUtc == before[key].LastCheckedUtc, "another placeholder is not touched: " + Path.GetFileName(key));
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void SettingsChecks(Action<bool, string> check)
    {
        using var f = new SeriesFixture();
        bool Merge(string json, out PluginConfiguration merged) =>
            Jellyfin.Plugin.Torr2Jelly.Api.SettingsMerger.TryMerge(f.Config, JsonDocument.Parse(json).RootElement, out merged, out _);
        check(Merge("{\"RequestsPerUserLimit\":99999,\"RequestsPerUserDays\":9999}", out var m) && m.RequestsPerUserLimit == 1000 && m.RequestsPerUserDays == 365, "request limit and days are capped at 1000 / 365");
        check(Merge("{\"RequestsPerUserLimit\":-4,\"RequestsPerUserDays\":0}", out m) && m.RequestsPerUserLimit == 0 && m.RequestsPerUserDays == 1, "request limit floors at 0, days at 1");
        check(Merge("{\"RequestsPerUserLimit\":12,\"RequestsPerUserDays\":30}", out m) && m.RequestsPerUserLimit == 12 && m.RequestsPerUserDays == 30, "in-range values are kept");
    }
}
