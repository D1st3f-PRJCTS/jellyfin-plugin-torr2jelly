using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Review fixes: quota of withdrawn requests, series panel, privacy, approval without the HTTP token, atomic add.</summary>
public static class ReviewTests
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), "t2j-review-test-" + Guid.NewGuid().ToString("N"));

    private static IApplicationPaths PathsIn(string dir)
    {
        Directory.CreateDirectory(dir);
        var paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)paths).Handler = (m, _) => m.Name.StartsWith("get_") ? dir : null;
        return paths;
    }

    private static WatchRequest Req(string kind, int tmdb, Guid user, string status = RequestStatus.Pending, DateTime? created = null) =>
        new() { Kind = kind, TmdbId = tmdb, Title = "T" + tmdb, UserId = user, UserName = "u", Status = status, CreatedUtc = created ?? DateTime.UtcNow };

    private static IApplicationPaths EnginePaths(StrmEngine engine) =>
        (IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;

    private static ILibraryManager LibraryOf(params BaseItem[] items)
    {
        var lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)lib).Handler = (m, _) => m.Name switch
        {
            "GetItemList" => new List<BaseItem>(items),
            "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo>(),
            _ => null
        };
        return lib;
    }

    private sealed class FakeVisibility : ItemVisibility
    {
        public bool Allow;
        public override bool CanSee(Guid userId, Guid itemId) => Allow;
    }

    // Counts (and can hook) every request that reaches TMDb, then lets the movie fixture answer it.
    private sealed class HookHandler : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner;
        public int Calls;
        public Action? OnCall;
        public HookHandler(HttpMessageHandler inner) => _inner = new HttpMessageInvoker(inner, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            OnCall?.Invoke();
            return _inner.SendAsync(request, ct);
        }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        StoreChecks(check);
        await TryAddConcurrencyChecks(check);
        await ServiceChecks(check);
        await SeriesPanelChecks(check);
        PrivacyChecks(check);
        await AnnotateAndControllerChecks(check);
        Misc(check);
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void StoreChecks(Action<bool, string> check)
    {
        var dir = TempDir();
        try
        {
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
            var alice = Guid.NewGuid();
            var a = store.Add(Req("movie", 603, alice, created: now));
            check(store.MarkWithdrawn(a.Id) && !store.MarkWithdrawn(a.Id) && !store.MarkWithdrawn(Guid.NewGuid()), "MarkWithdrawn: once for an open request, not again, not for an unknown id");
            check(store.Get(a.Id) == null && store.All().Count == 0 && store.FindOpen("movie", 603) == null && store.Update(a.Id, _ => { }) == null && !store.IsRequestedSeries(603), "a withdrawn request is invisible to Get/All/FindOpen/Update");
            check(store.CountCreatedSince(alice, now.AddDays(-1)) == 1 && store.CountCreatedSince(alice, now.AddDays(1)) == 0, "CountCreatedSince keeps counting a withdrawn request until the window has passed");

            var again = store.TryAdd(Req("movie", 603, alice, created: now), 0, now.AddDays(-7));
            check(again.Outcome == RequestAddOutcome.Added && again.Request!.Id != a.Id, "a withdrawn request does not block a new one for the same title");

            var reread = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
            check(reread.All().Count == 1 && reread.CountCreatedSince(alice, now.AddDays(-1)) == 2, "withdrawn marks survive a reload");

            // Prune: a withdrawn request lives 366 days, counted from its creation.
            var oldW = store.Add(Req("movie", 800, alice, created: now.AddDays(-400)));
            var youngW = store.Add(Req("movie", 801, alice, created: now.AddDays(-100)));
            store.MarkWithdrawn(oldW.Id);
            store.MarkWithdrawn(youngW.Id);
            store.Add(Req("movie", 802, alice, created: now));
            var stored = JsonSerializer.Deserialize<List<WatchRequest>>(File.ReadAllText(Path.Combine(dir, "torr2jelly-requests.json")))!;
            check(!stored.Any(r => r.Id == oldW.Id) && stored.Any(r => r.Id == youngW.Id && r.IsWithdrawn), "Prune: a withdrawn request older than 366 days leaves the file, a younger one stays");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task TryAddConcurrencyChecks(Action<bool, string> check)
    {
        var dir = TempDir();
        try
        {
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
            var alice = Guid.NewGuid();
            var since = now.AddDays(-7);

            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => store.TryAdd(Req("movie", 1000 + i, alice, created: now), 3, since))));
            check(results.Count(r => r.Outcome == RequestAddOutcome.Added) == 3 && results.Count(r => r.Outcome == RequestAddOutcome.QuotaExceeded) == 17, "20 parallel TryAdd of different titles with limit 3: exactly 3 added");
            check(store.All().Count == 3 && store.CountCreatedSince(alice, since) == 3, "...and exactly 3 are stored");

            var bob = Guid.NewGuid();
            var same = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.TryAdd(Req("series", 4242, bob, created: now), 0, since))));
            check(same.Count(r => r.Outcome == RequestAddOutcome.Added) == 1 && same.Count(r => r.Outcome == RequestAddOutcome.Exists) == 19, "parallel TryAdd of one title: exactly one added, the rest Exists");
            check(same.Select(r => r.Request!.Id).Distinct().Count() == 1 && store.All().Count(r => r.TmdbId == 4242) == 1, "...and they all see the same request");

            // Exists wins over the quota (the user joins instead); no limit means no refusal.
            var exists = store.TryAdd(Req("movie", store.All().First(r => r.CreatedBy == alice).TmdbId, alice, created: now), 1, since);
            var other = store.TryAdd(Req("movie", 2000, alice, created: now), 3, since);
            check(exists.Outcome == RequestAddOutcome.Exists && other.Outcome == RequestAddOutcome.QuotaExceeded && other.Request == null, "TryAdd: an open title is returned even over the quota; a new one over the quota is refused");
            check(store.TryAdd(Req("movie", 2001, alice, created: now), 0, since).Outcome == RequestAddOutcome.Added, "TryAdd: limit 0 is no limit");
            check(store.TryAdd(Req("movie", 2002, alice, created: now), 3, now.AddDays(1)).Outcome == RequestAddOutcome.Added, "TryAdd: requests older than the window are not counted");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task ServiceChecks(Action<bool, string> check)
    {
        using var f = new Fixture();
        var cfg = Plugin.Instance!.Configuration!;
        var paths = EnginePaths(f.Engine);
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var alice = new RequestUser(Guid.NewGuid(), "alice", false);
        var admin = new RequestUser(Guid.NewGuid(), "root", true);
        cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = false; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;

        // ---- the quota is checked before TMDb is asked, and once more atomically when the request is stored
        {
            var dir = TempDir();
            try
            {
                var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
                var hook = new HookHandler(f);
                var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, new HttpClient(hook));
                var jobs = new DiscoveryJobs(f.Service, NullLogger<DiscoveryJobs>.Instance);
                var movies = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance);
                var svc = new RequestService(store, f.Engine, tmdb, jobs, null!, movies, LibraryOf(), NullLogger<RequestService>.Instance) { Clock = () => now };

                store.Add(Req("movie", 11, alice.Id, created: now));
                var refused = await svc.CreateAsync(alice, "movie", 603, null, default);
                check(refused.Error == "quota_exceeded" && hook.Calls == 0, "over the quota: refused before TMDb is asked");

                var other = new RequestUser(Guid.NewGuid(), "bob", false);
                hook.OnCall = () => { hook.OnCall = null; store.Add(Req("movie", 12, other.Id, created: now)); };
                var raced = await svc.CreateAsync(other, "movie", 603, null, default);
                check(hook.Calls > 0 && raced.Error == "quota_exceeded" && store.FindOpen("movie", 603) == null, "a request that took the last place while TMDb answered is refused by the atomic add");

                var ok = await svc.CreateAsync(admin, "movie", 603, null, default);
                check(ok.Error == null && hook.Calls > 0 && store.FindOpen("movie", 603) != null, "within the quota (an administrator has none): TMDb is asked, then the request is stored");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }

        // ---- approval does not depend on the HTTP request's token
        {
            var dir = TempDir();
            try
            {
                var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
                var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
                var jobs = new DiscoveryJobs(f.Service, NullLogger<DiscoveryJobs>.Instance);
                var movies = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance);
                var journal = new RunJournal(PathsIn(Path.Combine(dir, "j")), NullLogger<RunJournal>.Instance);
                var svc = new RequestService(store, f.Engine, tmdb, jobs, null!, movies, LibraryOf(), NullLogger<RequestService>.Instance, journal) { Clock = () => now };
                var notices = new List<RequestNotice>();
                svc.Notice += notices.Add;
                var cancelled = new CancellationTokenSource();
                cancelled.Cancel();

                var movie = store.Add(Req("movie", 603, alice.Id, created: now));
                var view = await svc.ApproveAsync(movie.Id, admin, cancelled.Token);
                check(view != null && view.Status == RequestStatus.Approved && store.Get(movie.Id)!.Problem == null && store.Get(movie.Id)!.Status == RequestStatus.Approved, "a movie is approved with an already cancelled token");
                check(jobs.ActiveFor(603) != null, "...and its search job has started (queued: no worker in tests)");
                check(journal.Recent().Any(r => r.Kind == "request" && r.Outcome == "ok") && notices.Count == 0, "...recorded as a successful run, no failure announced");

                // A series without a show category fails at once, clearly.
                var saved = cfg.Categories;
                cfg.Categories = new() { new("Movies", "movies", "movie", new() { 2000 }, true), new("Shows", "shows", "movie", new() { 5000 }, false) };
                try
                {
                    var series = store.Add(Req("series", 4242, alice.Id, created: now));
                    var failed = await svc.ApproveAsync(series.Id, admin, cancelled.Token);
                    check(failed != null && failed.Reason == "category_unavailable" && store.Get(series.Id)!.Problem == "category_unavailable", "a series without a show category: Problem is category_unavailable");
                    check(journal.Recent().Any(r => r.Kind == "request" && r.Outcome == "failed"), "...recorded as a failed run");
                    check(notices.Count == 1 && notices[0].Kind == "start_failed" && notices[0].Title == "T4242", "...and announced as start_failed");
                }
                finally { cfg.Categories = saved; }
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }

        // ---- RequestViewDto.ReadyUtc for the ready state
        {
            var dir = TempDir();
            try
            {
                var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid() };
                MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(movie, MediaBrowser.Model.Entities.MetadataProvider.Tmdb, "603");
                f.LibraryMovie = movie;
                var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
                var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
                var jobs = new DiscoveryJobs(f.Service, NullLogger<DiscoveryJobs>.Instance);
                var movies = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance);
                var svc = new RequestService(store, f.Engine, tmdb, jobs, null!, movies, LibraryOf(movie), NullLogger<RequestService>.Instance) { Clock = () => now };
                store.Add(Req("movie", 603, alice.Id, RequestStatus.Approved, now.AddDays(-1)));
                var first = svc.List(alice, false).Single();
                check(first.State == "ready" && first.ReadyUtc == now, "a request whose title is in the library is ready, ReadyUtc is set");
                now = now.AddHours(5);
                check(svc.List(alice, false).Single().ReadyUtc == now.AddHours(-5), "ReadyUtc stays the first moment it was seen ready");
                f.LibraryMovie = null;
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task SeriesPanelChecks(Action<bool, string> check)
    {
        using var f = new SeriesFixture();
        var root = Path.Combine(f.Config.MediaRootPath, "shows");

        var created = await f.Engine.CreateSeriesPlaceholderAsync("Shows", "Example Show", 2024, null, null, 5555);
        check(created.Status == PlaceholderResult.StatusCreated && !string.IsNullOrEmpty(created.Folder), "setup: a series placeholder is created");
        var placeholder = StrmFolder(created.Folder!);
        var p = ItemStatusController.DecideSeries(f.Engine, placeholder, null);
        check(p.Show && p.IsPlaceholder && p.RealEpisodes == 0, "a real series placeholder: shown, IsPlaceholder");

        var videos = Path.Combine(root, "Video Show (2024)");
        Directory.CreateDirectory(Path.Combine(videos, "Season 01"));
        File.WriteAllBytes(Path.Combine(videos, "Season 01", "Video Show - S01E01.mkv"), new byte[10]);
        var v = ItemStatusController.DecideSeries(f.Engine, videos, null);
        check(!v.Show && !v.IsPlaceholder, "a series of video files without a torrent .strm: not shown");

        var empty = Path.Combine(root, "Empty Show (2024)");
        Directory.CreateDirectory(empty);
        check(!ItemStatusController.DecideSeries(f.Engine, empty, null).Show, "an empty folder: not shown");

        var outside = Path.Combine(f.Root, "elsewhere", "Foreign Show (2024)");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "Foreign - S01E01.strm"), "http://torrserver.test/t2j-placeholder?tmdb=1&kind=tv\n");
        check(!ItemStatusController.DecideSeries(f.Engine, outside, null).Show, "a folder outside the managed roots: not shown");
        check(!ItemStatusController.DecideSeries(f.Engine, root, null).Show, "the category root itself: not shown");

        await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
        var none = ItemStatusController.DecideSeries(f.Engine, f.SeriesDir, null);
        check(!none.Show && !none.IsPlaceholder && none.RealEpisodes == 2, "torrent episodes without a state: not shown");
        var complete = ItemStatusController.DecideSeries(f.Engine, f.SeriesDir, new EpisodeWatchDto { State = "complete" });
        check(!complete.Show, "torrent episodes, state complete: not shown");
        var missing = ItemStatusController.DecideSeries(f.Engine, f.SeriesDir, new EpisodeWatchDto { State = "missing", Missing = new() { "S01E02" } });
        check(missing.Show && !missing.IsPlaceholder && missing.RealEpisodes == 2, "torrent episodes with Missing [S01E02]: shown, not a placeholder");
    }

    // The placeholder folder CreateSeriesPlaceholderAsync reports may be the series folder or a file below it.
    private static string StrmFolder(string folder) => Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder)!;

    // ------------------------------------------------------------------------------------------------------------
    private static void PrivacyChecks(Action<bool, string> check)
    {
        var whitelist = new HashSet<string> { "State", "Missing", "Message", "LastAdded", "LastCheckedUtc", "NextCheckUtc", "WaitingSinceUtc", "MissingSinceUtc", "Name", "TmdbId" };
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

        JsonNode Episode()
        {
            var node = JsonSerializer.SerializeToNode(new EpisodeWatchDto
            {
                Key = "/media/shows/Example Show", ItemId = Guid.NewGuid(), Name = "Example Show", TmdbId = 4242, State = "missing",
                Missing = new() { "S01E02" }, Message = "m", LastAdded = "S01E01", LastAddedUtc = now, LastCheckedUtc = now, NextCheckUtc = now, MissingSinceUtc = now
            })!;
            Extras(node);
            return node;
        }

        JsonNode Movie()
        {
            var node = JsonSerializer.SerializeToNode(new MovieWatchDto
            {
                Key = "/media/movies/The Matrix", Name = "The Matrix", TmdbId = 603, State = "waiting", Message = "m", ReleaseTitle = "The.Matrix.1999.1080p",
                AddedUtc = now, LastCheckedUtc = now, NextCheckUtc = now, WaitingSinceUtc = now
            })!;
            Extras(node);
            return node;
        }

        void Extras(JsonNode node)
        {
            node["Candidates"] = new JsonArray("a", "b");
            node["RejectionCounts"] = new JsonObject { ["size"] = 3 };
            node["Key"] = "/media/some/path";
            node["ReleaseTitle"] = "Some.Release.2024";
            node["LastCandidatesUtc"] = now;
        }

        foreach (var (label, make) in new (string, Func<JsonNode>)[] { ("episode", Episode), ("movie", Movie) })
        {
            var user = ItemStatusController.Sanitize(make(), false) as JsonObject;
            var keys = user!.Select(p => p.Key).ToList();
            check(keys.All(whitelist.Contains) && keys.Contains("State") && keys.Contains("Name") && keys.Contains("TmdbId"), label + ": a regular user gets the white list only");
            check(!keys.Contains("Candidates") && !keys.Contains("RejectionCounts") && !keys.Contains("Key") && !keys.Contains("ReleaseTitle") && !keys.Contains("LastCandidatesUtc"), label + ": no candidates, rejection counts, key or release for a regular user");

            var source = make();
            var expected = ((JsonObject)source).Select(p => p.Key).Where(k => k != "Key").OrderBy(k => k).ToList();
            var admin = ItemStatusController.Sanitize(source, true) as JsonObject;
            var adminKeys = admin!.Select(p => p.Key).OrderBy(k => k).ToList();
            check(adminKeys.SequenceEqual(expected) && adminKeys.Contains("Candidates") && adminKeys.Contains("RejectionCounts") && adminKeys.Contains("ReleaseTitle") && adminKeys.Contains("LastCandidatesUtc"), label + ": an administrator gets everything except the server path (Key)");
        }

        var m = ItemStatusController.Sanitize(Episode(), false)!;
        check(m["Missing"]!.AsArray().Single()!.GetValue<string>() == "S01E02" && m["TmdbId"]!.GetValue<int>() == 4242, "the white-listed values are kept intact");
        check(ItemStatusController.Sanitize(null, false) == null, "Sanitize(null) is null");
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task AnnotateAndControllerChecks(Action<bool, string> check)
    {
        using var f = new Fixture();
        var cfg = Plugin.Instance!.Configuration!;
        var dir = TempDir();
        try
        {
            var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid() };
            MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(movie, MediaBrowser.Model.Entities.MetadataProvider.Tmdb, "603");
            f.LibraryMovie = movie;
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var jobs = new DiscoveryJobs(f.Service, NullLogger<DiscoveryJobs>.Instance);
            var movies = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, EnginePaths(f.Engine), NullLogger<PlaceholderMoviesService>.Instance);
            var visibility = new FakeVisibility();
            var svc = new RequestService(store, f.Engine, tmdb, jobs, null!, movies, LibraryOf(movie), NullLogger<RequestService>.Instance, visibility: visibility) { Clock = () => now };
            var user = new RequestUser(Guid.NewGuid(), "alice", false);
            var admin = new RequestUser(Guid.NewGuid(), "root", true);
            List<TmdbResultDto> Results() => new() { new TmdbResultDto { TmdbId = 603, Kind = "movie", Title = "The Matrix" }, new TmdbResultDto { TmdbId = 604, Kind = "movie", Title = "Other" } };

            visibility.Allow = false;
            var hidden = svc.Annotate(Results(), user);
            check(hidden[0].InLibraryAs == null && hidden[0].ItemId == null, "a regular user who may not see the item: no InLibraryAs, no ItemId");
            visibility.Allow = true;
            var shown = svc.Annotate(Results(), user);
            check(shown[0].InLibraryAs == LibraryIdSnapshot.AsStream && shown[0].ItemId == movie.Id && shown[1].InLibraryAs == null && shown[1].ItemId == null, "a user who may see it gets InLibraryAs and ItemId; a title that is not in the library has neither");
            visibility.Allow = false;
            var adm = svc.Annotate(Results(), admin);
            check(adm[0].InLibraryAs == LibraryIdSnapshot.AsStream && adm[0].ItemId == movie.Id, "an administrator always sees the item");
            var noVisibility = new RequestService(store, f.Engine, tmdb, jobs, null!, movies, LibraryOf(movie), NullLogger<RequestService>.Instance) { Clock = () => now };
            var strict = noVisibility.Annotate(Results(), user);
            check(strict[0].InLibraryAs == null && strict[0].ItemId == null, "without a visibility check a regular user sees nothing (less, never more)");

            // ---- the controller
            var controller = new RequestsController(svc, tmdb, NullLogger<RequestsController>.Instance);
            ControllerContext Context(bool isAdmin)
            {
                var claims = new List<Claim> { new("Jellyfin-UserId", Guid.NewGuid().ToString("N")), new(ClaimTypes.Name, "alice") };
                if (isAdmin) claims.Add(new Claim(ClaimTypes.Role, ApiPolicies.AdministratorRole));
                return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role)) } };
            }

            cfg.RequestsEnabled = false;
            controller.ControllerContext = Context(false);
            var denied = await controller.Search("matrix", null, default);
            var deniedResult = denied.Result as ObjectResult;
            check(deniedResult?.StatusCode == 403 && JsonSerializer.Serialize(deniedResult.Value).Contains("requests_disabled"), "Search with requests off: a regular user gets 403 requests_disabled");
            controller.ControllerContext = Context(true);
            var allowed = await controller.Search("m", null, default); // too short: an empty list, not 403
            check(allowed.Result is OkObjectResult, "Search with requests off: an administrator is not refused");
            cfg.RequestsEnabled = true;
            controller.ControllerContext = Context(false);
            check((await controller.Search("m", null, default)).Result is OkObjectResult, "Search with requests on: a regular user is not refused");
        }
        finally { f.LibraryMovie = null; try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void Misc(Action<bool, string> check)
    {
        check(StorageProbe.Unescape("/mnt/a\\040b\\011c\\134d") == "/mnt/a b\tc\\d" && StorageProbe.Unescape("/mnt/x\\012y") == "/mnt/x\ny" && StorageProbe.Unescape("/plain") == "/plain", "StorageProbe.Unescape: space, tab, newline, backslash");

        var dir = TempDir();
        try
        {
            var journal = new RunJournal(PathsIn(dir), NullLogger<RunJournal>.Instance);
            using (var s = journal.Begin("sync", "manual")) { s.Warn(new RunSummary(new() { ["failed"] = 1 }, "one failed")); }
            var r = journal.Recent()[0];
            check(r.Outcome == "warning" && r.Counts["failed"] == 1 && r.Summary == "one failed" && r.FinishedUtc != null && r.Error == null, "RunScope.Warn records the outcome 'warning' with the summary");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
