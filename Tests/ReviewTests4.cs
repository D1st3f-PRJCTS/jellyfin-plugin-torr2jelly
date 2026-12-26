using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Fourth review round: a title that is in the library only as a placeholder, in a library the user may not open.</summary>
public static class ReviewTests4
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), "t2j-review4-test-" + Guid.NewGuid().ToString("N"));

    private static IApplicationPaths PathsIn(string dir)
    {
        Directory.CreateDirectory(dir);
        var paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)paths).Handler = (m, _) => m.Name.StartsWith("get_") ? dir : null;
        return paths;
    }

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

    private static MediaBrowser.Controller.Entities.Movies.Movie MovieOf(int tmdb)
    {
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid() };
        MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(movie, MediaBrowser.Model.Entities.MetadataProvider.Tmdb, tmdb.ToString());
        return movie;
    }

    private static WatchRequest Req(int tmdb, Guid user, string status, DateTime created) =>
        new() { Kind = "movie", TmdbId = tmdb, Title = "T" + tmdb, UserId = user, UserName = "u", Status = status, CreatedUtc = created };

    private sealed class FakeVisibility : ItemVisibility
    {
        public bool Allow;
        public override bool CanSee(Guid userId, Guid itemId) => Allow;
    }

    private sealed class Env : IDisposable
    {
        public Fixture F = new();
        public string Dir = TempDir();
        public DateTime Now = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        public RequestStore Store = null!;
        public RequestService Svc = null!;
        public DiscoveryJobs Jobs = null!;
        public FakeVisibility Visibility = new();

        public Env(params BaseItem[] libraryItems)
        {
            Store = new RequestStore(PathsIn(Dir), NullLogger<RequestStore>.Instance) { Clock = () => Now };
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, F);
            Jobs = new DiscoveryJobs(F.Service, NullLogger<DiscoveryJobs>.Instance);
            var movies = new PlaceholderMoviesService(tmdb, F.Engine, F.Service, EnginePaths(F.Engine), NullLogger<PlaceholderMoviesService>.Instance);
            Svc = new RequestService(Store, F.Engine, tmdb, Jobs, null!, movies, LibraryOf(libraryItems), NullLogger<RequestService>.Instance, visibility: Visibility) { Clock = () => Now };
        }

        public async Task SettleAsync()
        {
            for (var i = 0; i < 100 && Store.All().Any() && Jobs.ActiveFor(603) != null; i++) await Task.Delay(50);
        }

        public void Dispose()
        {
            F.LibraryMovie = null;
            F.Dispose();
            try { Directory.Delete(Dir, true); } catch (IOException) { }
        }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        await HiddenPlaceholderChecks(check);
        await AutoApproveChecks(check);
        VisiblePlaceholderChecks(check);
        TryAddChecks(check);
    }

    private static async Task<Env> PlaceholderEnvAsync(BaseItem item)
    {
        var e = new Env(item);
        await e.F.Engine.CreateMoviePlaceholderAsync("Movies", "Synthetic Film", 2020, "tt0000702", 603);
        return e;
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task HiddenPlaceholderChecks(Action<bool, string> check)
    {
        var item = MovieOf(603);
        using var e = await PlaceholderEnvAsync(item);
        var cfg = Plugin.Instance!.Configuration!;
        try
        {
            cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = false; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;
            check(e.F.Engine.BuildLibraryIdSnapshot().Lookup("movie", 603, null) == LibraryIdSnapshot.AsPlaceholder, "setup: 603 is in the library as a placeholder");
            e.Visibility.Allow = false;
            var alice = new RequestUser(Guid.NewGuid(), "alice", false);
            var carol = new RequestUser(Guid.NewGuid(), "carol", false);
            var aliceReq = e.Store.Add(Req(603, alice.Id, RequestStatus.Pending, e.Now));
            check(e.Svc.GetConfig(carol).Used == 0, "setup: carol has used nothing");

            var created = await e.Svc.CreateAsync(carol, "movie", 603, null, default);
            var stored = e.Store.All().SingleOrDefault(r => r.TmdbId == 603 && r.UserId == carol.Id);
            check(created.Error == null && created.Request != null && created.Request.Id != aliceReq.Id && stored != null && created.Request.Id == stored.Id, "hidden placeholder: carol gets her own request, not alice's");
            check(created.Request?.Requesters == 1 && created.Request.Mine && created.Request.ItemId == null, "...one requester, mine, no item id");
            check(e.Svc.GetConfig(carol).Used == 1, "...and the quota goes 0 -> 1");
            check(stored != null && !stored.InHiddenLibrary, "...stored without InHiddenLibrary (it is a placeholder, not a stream)");
            check(e.Store.Get(aliceReq.Id)!.AlsoRequestedBy.Count == 0, "alice's request is not joined by carol");

            var again = await e.Svc.CreateAsync(carol, "movie", 603, null, default);
            check(again.Error == null && again.Request?.Id == created.Request?.Id && e.Svc.GetConfig(carol).Used == 1, "asking again: the same request, the quota stays 1");
            check(e.Store.All().Count(r => r.TmdbId == 603) == 2, "...no third request appeared");
        }
        finally { cfg.RequestsAutoApprove = false; }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task AutoApproveChecks(Action<bool, string> check)
    {
        // a hidden placeholder follows the setting
        {
            var item = MovieOf(603);
            using var e = await PlaceholderEnvAsync(item);
            var cfg = Plugin.Instance!.Configuration!;
            try
            {
                cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = true; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;
                e.Visibility.Allow = false;
                var alice = new RequestUser(Guid.NewGuid(), "alice", false);
                var carol = new RequestUser(Guid.NewGuid(), "carol", false);
                e.Store.Add(Req(603, alice.Id, RequestStatus.Pending, e.Now));
                var res = await e.Svc.CreateAsync(carol, "movie", 603, null, default);
                var stored = e.Store.All().Single(r => r.UserId == carol.Id);
                check(res.Error == null && res.Request?.Status == RequestStatus.Approved && stored.Status == RequestStatus.Approved && stored.DecidedBy == "auto",
                    "auto-approve on: carol's own request for a hidden placeholder is approved automatically");
                check(e.Svc.GetConfig(carol).Used == 1 && res.Request?.ItemId == null && res.Request.DecidedBy == null, "...quota spent, no item id, no decider shown");
                await e.SettleAsync();
            }
            finally { cfg.RequestsAutoApprove = false; }
        }

        // a hidden stream waits for an administrator
        {
            var item = MovieOf(603);
            using var e = new Env(item);
            var cfg = Plugin.Instance!.Configuration!;
            try
            {
                cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = true; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;
                e.F.LibraryMovie = item;
                e.Visibility.Allow = false;
                var carol = new RequestUser(Guid.NewGuid(), "carol", false);
                var res = await e.Svc.CreateAsync(carol, "movie", 603, null, default);
                var stored = e.Store.All().Single(r => r.UserId == carol.Id);
                check(res.Error == null && stored.Status == RequestStatus.Pending && stored.InHiddenLibrary && res.Request?.State == "pending", "auto-approve on: a hidden stream is not approved, it waits (InHiddenLibrary)");
            }
            finally { cfg.RequestsAutoApprove = false; }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void VisiblePlaceholderChecks(Action<bool, string> check)
    {
        VisiblePlaceholderAsync(check).GetAwaiter().GetResult();
    }

    private static async Task VisiblePlaceholderAsync(Action<bool, string> check)
    {
        var item = MovieOf(603);
        using var e = await PlaceholderEnvAsync(item);
        var cfg = Plugin.Instance!.Configuration!;
        try
        {
            cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = false; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;
            e.Visibility.Allow = true;
            var alice = new RequestUser(Guid.NewGuid(), "alice", false);
            var carol = new RequestUser(Guid.NewGuid(), "carol", false);
            var aliceReq = e.Store.Add(Req(603, alice.Id, RequestStatus.Pending, e.Now));

            var res = await e.Svc.CreateAsync(carol, "movie", 603, null, default);
            check(res.Error == null && res.Request?.Id == aliceReq.Id, "visible placeholder: carol joins alice's request");
            check(e.Store.Get(aliceReq.Id)!.AlsoRequestedBy.SequenceEqual(new[] { carol.Id }), "...she is in AlsoRequestedBy");
            check(e.Svc.GetConfig(carol).Used == 0 && e.Store.All().Count == 1, "...no quota spent, no new request");
        }
        finally { cfg.RequestsAutoApprove = false; }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void TryAddChecks(Action<bool, string> check)
    {
        var dir = TempDir();
        try
        {
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var since = now.AddDays(-7);
            var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
            var alice = Guid.NewGuid();
            var carol = Guid.NewGuid();
            var first = store.Add(Req(603, alice, RequestStatus.Pending, now));

            var own = store.TryAdd(Req(603, carol, RequestStatus.Pending, now), 0, since, ownOnly: true);
            check(own.Outcome == RequestAddOutcome.Added && own.Request != null && own.Request.Id != first.Id, "TryAdd ownOnly: somebody else's open request is not an existing one");
            check(store.All().Count(r => r.TmdbId == 603) == 2, "...a second request was stored");

            var ownAgain = store.TryAdd(Req(603, carol, RequestStatus.Pending, now), 0, since, ownOnly: true);
            check(ownAgain.Outcome == RequestAddOutcome.Exists && ownAgain.Request?.Id == own.Request!.Id, "TryAdd ownOnly: the user's own open request is an existing one");

            var dave = Guid.NewGuid();
            store.Update(first.Id, r => r.AlsoRequestedBy.Add(dave));
            var joined = store.TryAdd(Req(603, dave, RequestStatus.Pending, now), 0, since, ownOnly: true);
            check(joined.Outcome == RequestAddOutcome.Exists && joined.Request?.Id == first.Id, "TryAdd ownOnly: a request the user joined counts as theirs");

            var shared = store.TryAdd(Req(603, Guid.NewGuid(), RequestStatus.Pending, now), 0, since, ownOnly: false);
            check(shared.Outcome == RequestAddOutcome.Exists && shared.Request != null, "TryAdd without ownOnly: somebody else's open request counts as existing");
            check(store.TryAdd(Req(603, Guid.NewGuid(), RequestStatus.Pending, now), 0, since).Outcome == RequestAddOutcome.Exists, "...also by default (ownOnly defaults to false)");

            var flagged = Req(604, alice, RequestStatus.Pending, now); flagged.InHiddenLibrary = true;
            store.Add(flagged);
            var byFlag = store.TryAdd(Req(604, carol, RequestStatus.Pending, now), 0, since, ownOnly: false);
            check(byFlag.Outcome == RequestAddOutcome.Exists, "TryAdd: InHiddenLibrary on the stored request does not change what counts as existing; only the parameter does");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
