using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Third review round: a title in a hidden library (stream or placeholder) gets the user's own request; an auto-approved answer is the caller's view.</summary>
public static class ReviewTests3
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), "t2j-review3-test-" + Guid.NewGuid().ToString("N"));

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
        await OwnRequestChecks(check);
        MaskingChecks(check);
        await AutoApproveChecks(check);
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task OwnRequestChecks(Action<bool, string> check)
    {
        var m603 = MovieOf(603);
        using var e = new Env(m603);
        var cfg = Plugin.Instance!.Configuration!;
        try
        {
            cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = true; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;
            e.F.LibraryMovie = m603;
            e.Visibility.Allow = false;
            var alice = new RequestUser(Guid.NewGuid(), "alice", false);
            var carol = new RequestUser(Guid.NewGuid(), "carol", false);
            var dave = new RequestUser(Guid.NewGuid(), "dave", false);
            var since = e.Now.AddDays(-7);

            var aliceReq = e.Store.Add(Req(603, alice.Id, RequestStatus.Approved, e.Now));
            e.Store.Update(aliceReq.Id, r => { r.DecidedUtc = e.Now; r.DecidedBy = "root"; });
            check(e.Svc.GetConfig(carol).Used == 0, "setup: carol has used nothing");

            var created = await e.Svc.CreateAsync(carol, "movie", 603, null, default);
            var view = created.Request;
            check(created.Error == null && view != null && view.Id != aliceReq.Id, "reviewer's probe: carol gets her own request, not alice's");
            check(view?.Status == "pending" && view.State == "pending" && view.DecidedUtc == null && view.Requesters == 1 && view.Mine, "...pending, not decided, one requester, mine");
            check(view?.ItemId == null && view?.DecidedBy == null, "...no item id, no decider");
            check(e.Svc.GetConfig(carol).Used == 1, "...and it cost carol one place of the quota");
            var open = e.Store.All().Where(r => r.Kind == "movie" && r.TmdbId == 603 && r.Status != RequestStatus.Rejected && !r.IsWithdrawn).ToList();
            var stored = open.SingleOrDefault(r => r.UserId == carol.Id);
            check(open.Count == 2 && open.Any(r => r.Id == aliceReq.Id && r.Status == RequestStatus.Approved), "the store holds two open requests for 603: alice's approved one...");
            check(stored != null && stored.Status == RequestStatus.Pending && stored.InHiddenLibrary && stored.AlsoRequestedBy.Count == 0, "...and carol's pending one with InHiddenLibrary");
            check(e.Store.Get(aliceReq.Id)!.AlsoRequestedBy.Count == 0, "alice's request was not joined by carol");

            var again = await e.Svc.CreateAsync(carol, "movie", 603, null, default);
            check(again.Error == null && again.Request?.Id == view?.Id && e.Svc.GetConfig(carol).Used == 1, "asking again returns the same request, the quota stays 1");
            check(e.Store.All().Count(r => r.TmdbId == 603) == 2, "...and no third request appeared");

            var other = await e.Svc.CreateAsync(carol, "movie", 604, null, default);
            check(other.Error == "quota_exceeded" && other.Request == null, "another title for carol: quota_exceeded");

            // ---- FindForTitle and Annotate with several open requests for the title
            check(e.Svc.FindForTitle("movie", 603, carol)?.Id == stored!.Id, "FindForTitle shows carol her own request first");
            var results = new List<TmdbResultDto> { new() { TmdbId = 603, Kind = "movie", Title = "Hidden" } };
            var forCarol = e.Svc.Annotate(results, carol)[0];
            check(forCarol.RequestedByMe && forCarol.RequestId == stored.Id && forCarol.RequestState == "pending", "Annotate shows carol her own request, requested by me");
            var forDave = e.Svc.Annotate(results, dave)[0];
            check(forDave.RequestId == null && forDave.RequestState == null && !forDave.RequestedByMe && forDave.ItemId == null && forDave.InLibraryAs == null,
                "a third user who may not see the title: nothing at all");
            var forAlice = e.Svc.Annotate(results, alice)[0];
            check(forAlice.RequestedByMe && forAlice.RequestId == aliceReq.Id, "alice still sees her own request");
        }
        finally { cfg.RequestsAutoApprove = false; }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void MaskingChecks(Action<bool, string> check)
    {
        var m603 = MovieOf(603);
        using var e = new Env(m603);
        var cfg = Plugin.Instance!.Configuration!;
        try
        {
            cfg.RequestsEnabled = true;
            e.F.LibraryMovie = m603;
            e.Visibility.Allow = false;
            var alice = new RequestUser(Guid.NewGuid(), "alice", false);
            var carol = new RequestUser(Guid.NewGuid(), "carol", false);
            var bob = new RequestUser(Guid.NewGuid(), "bob", false);
            var admin = new RequestUser(Guid.NewGuid(), "root", true);

            var r = e.Store.Add(Req(603, alice.Id, RequestStatus.Approved, e.Now));
            var decided = e.Now.AddMinutes(5);
            e.Store.Update(r.Id, x =>
            {
                x.DecidedUtc = decided; x.DecidedBy = "root"; x.Note = "synthetic note";
                x.AlsoRequestedBy.Add(carol.Id); x.AlsoRequestedBy.Add(bob.Id);
            });

            var listed = e.Svc.List(carol, false).Single();
            var found = e.Svc.FindForTitle("movie", 603, carol)!;
            foreach (var (name, v) in new[] { ("List", listed), ("FindForTitle", found) })
            {
                check(v.State == "ready" && v.ReadyElsewhere && v.Status == RequestStatus.Approved, name + ": an earlier joiner of a now hidden title reads ready, ReadyElsewhere, like the creator");
                check(v.DecidedUtc == decided && v.Note == "synthetic note", name + ": ...with the real decision time and note");
                check(v.Requesters == 3 && v.ItemId == null, name + ": ...the real requesters, no item id");
            }

            var own = e.Svc.List(alice, false).Single();
            check(own.State == "ready" && own.Status == RequestStatus.Approved && own.DecidedUtc == decided && own.Note == "synthetic note" && own.Requesters == 3,
                "the creator sees the request as it is");
            var asAdmin = e.Svc.List(admin, true).Single();
            check(asAdmin.DecidedBy == "root" && asAdmin.Status == RequestStatus.Approved, "the administrator sees the decider");
        }
        finally { cfg.RequestsAutoApprove = false; }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task AutoApproveChecks(Action<bool, string> check)
    {
        // ---- a title that is not in the library
        {
            using var e = new Env();
            var cfg = Plugin.Instance!.Configuration!;
            try
            {
                cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = true; cfg.RequestsPerUserLimit = 0;
                e.Visibility.Allow = true;
                var user = new RequestUser(Guid.NewGuid(), "alice", false);
                var admin = new RequestUser(Guid.NewGuid(), "root", true);

                var res = await e.Svc.CreateAsync(user, "movie", 603, null, default);
                var v = res.Request;
                check(res.Error == null && v != null && v.Status == RequestStatus.Approved, "auto-approve: the answer to a regular user is approved");
                check(v?.DecidedBy == null && v.Mine, "...with no DecidedBy (not the 'auto' administrator) and Mine");
                check(v?.ItemId == null, "...and no item id for a title that is not in the library");
                check(e.Store.Get(v!.Id)!.DecidedBy == "auto", "...while the stored request still records who decided");

                await e.SettleAsync();
            }
            finally { cfg.RequestsAutoApprove = false; }
        }

        // ---- an administrator's own request (a fresh store: the fixture's TMDb knows only 603)
        {
            using var e = new Env();
            var cfg = Plugin.Instance!.Configuration!;
            try
            {
                cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = false; cfg.RequestsPerUserLimit = 0;
                e.Visibility.Allow = true;
                var admin = new RequestUser(Guid.NewGuid(), "root", true);
                var adminRes = await e.Svc.CreateAsync(admin, "movie", 603, null, default);
                check(adminRes.Error == null && adminRes.Request?.Status == RequestStatus.Approved && adminRes.Request.DecidedBy == "root" && adminRes.Request.Mine,
                    "an administrator's request: approved, DecidedBy is the administrator's name");
                await e.SettleAsync();
            }
            finally { cfg.RequestsAutoApprove = false; }
        }

        // ---- a title that is in the library only as a placeholder, in a library the user may not open
        {
            var mPh = MovieOf(603);
            using var e = new Env(mPh);
            var cfg = Plugin.Instance!.Configuration!;
            try
            {
                cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = true; cfg.RequestsPerUserLimit = 0;
                await e.F.Engine.CreateMoviePlaceholderAsync("Movies", "Synthetic Film", 2020, "tt0000702", 603);
                check(e.F.Engine.BuildLibraryIdSnapshot().Lookup("movie", 603, null) == LibraryIdSnapshot.AsPlaceholder, "setup: 603 is in the library as a placeholder");

                var user = new RequestUser(Guid.NewGuid(), "alice", false);
                var bob = new RequestUser(Guid.NewGuid(), "bob", false);
                e.Visibility.Allow = false;
                var res = await e.Svc.CreateAsync(user, "movie", 603, null, default);
                check(res.Error == null && res.Request?.Status == RequestStatus.Approved && res.Request.DecidedBy == null && res.Request.Mine,
                    "placeholder title: auto-approved, answered as the caller sees it");
                check(res.Request?.ItemId == null, "...no item id when the user may not see the item");

                e.Visibility.Allow = true;
                var visible = await e.Svc.CreateAsync(bob, "movie", 603, null, default);
                check(visible.Request?.ItemId == mPh.Id, "control: a user who may see the item gets its id");
            }
            finally { cfg.RequestsAutoApprove = false; }
        }
    }
}
