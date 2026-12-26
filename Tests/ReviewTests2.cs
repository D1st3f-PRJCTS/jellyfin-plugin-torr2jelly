using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Second review round: a title in a hidden library, the request file overflow, the one-off check and the probe.</summary>
public static class ReviewTests2
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), "t2j-review2-test-" + Guid.NewGuid().ToString("N"));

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

    private static WatchRequest Req(string kind, int tmdb, Guid user, string status = RequestStatus.Pending, DateTime? created = null) =>
        new() { Kind = kind, TmdbId = tmdb, Title = "T" + tmdb, UserId = user, UserName = "u", Status = status, CreatedUtc = created ?? DateTime.UtcNow };

    private sealed class FakeVisibility : ItemVisibility
    {
        public bool Allow;
        public override bool CanSee(Guid userId, Guid itemId) => Allow;
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        await HiddenLibraryChecks(check);
        OverflowChecks(check);
        await DetailChecks(check);
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task HiddenLibraryChecks(Action<bool, string> check)
    {
        using var f = new Fixture();
        var cfg = Plugin.Instance!.Configuration!;
        var dir = TempDir();
        try
        {
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var m603 = MovieOf(603);
            var m604 = MovieOf(604);
            var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var jobs = new DiscoveryJobs(f.Service, NullLogger<DiscoveryJobs>.Instance);
            var movies = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, EnginePaths(f.Engine), NullLogger<PlaceholderMoviesService>.Instance);
            var visibility = new FakeVisibility();
            var svc = new RequestService(store, f.Engine, tmdb, jobs, null!, movies, LibraryOf(m603, m604), NullLogger<RequestService>.Instance, visibility: visibility) { Clock = () => now };
            var alice = new RequestUser(Guid.NewGuid(), "alice", false);
            var bob = new RequestUser(Guid.NewGuid(), "bob", false);
            var carol = new RequestUser(Guid.NewGuid(), "carol", false);
            var dave = new RequestUser(Guid.NewGuid(), "dave", false);
            var admin = new RequestUser(Guid.NewGuid(), "root", true);
            cfg.RequestsEnabled = true; cfg.RequestsAutoApprove = true; cfg.RequestsPerUserLimit = 1; cfg.RequestsPerUserDays = 7;

            // ---- 1. creating
            // The library snapshot comes from the engine (the fixture's one movie); the item ids from the manager above.
            f.LibraryMovie = m603;
            visibility.Allow = false;
            var created = await svc.CreateAsync(alice, "movie", 603, null, default);
            var stored = store.FindOpen("movie", 603);
            check(created.Error == null && created.Request?.State == "pending" && created.ItemId == null, "hidden library: no in_library, an ordinary pending request, no item id");
            check(stored != null && stored.InHiddenLibrary && stored.Status == RequestStatus.Pending, "...stored with InHiddenLibrary, still pending");
            check(jobs.ActiveFor(603) == null && stored!.DecidedUtc == null, "...auto-approve is on, yet nothing was approved or started");
            check(store.CountCreatedSince(alice.Id, now.AddDays(-7)) == 1, "...and it used a place of the quota");

            f.LibraryMovie = m604;
            var second = await svc.CreateAsync(alice, "movie", 604, null, default);
            check(second.Error == "quota_exceeded" && store.FindOpen("movie", 604) == null, "hidden library: the second such title is quota_exceeded (limit 1)");

            visibility.Allow = true;
            var seen = await svc.CreateAsync(bob, "movie", 604, null, default);
            check(seen.Error == "in_library" && seen.ItemId == m604.Id && store.FindOpen("movie", 604) == null, "a visible library title: in_library with the item id, no request");
            check(store.CountCreatedSince(bob.Id, now.AddDays(-7)) == 0, "...and no quota is spent");

            // ---- 2. what the list shows
            f.LibraryMovie = m603;
            now = now.AddHours(1); // the cached library snapshot is stale now
            visibility.Allow = false;
            var forAdmin = svc.List(admin, all: true).Single(r => r.TmdbId == 603);
            var forAlice = svc.List(alice, all: false).Single(r => r.TmdbId == 603);
            check(forAdmin.InHiddenLibrary && !forAlice.InHiddenLibrary, "the administrator sees InHiddenLibrary, the owner does not");
            check(forAlice.State == "pending" && !forAlice.ReadyElsewhere && forAlice.ItemId == null, "the owner sees a plain pending request");

            // ---- 3. approving
            var approved = await svc.ApproveAsync(stored!.Id, admin, default);
            check(approved != null && approved.Status == RequestStatus.Approved && store.Get(stored.Id)!.Problem == null, "approving a request for a title already in the library: approved, no problem");
            check(jobs.ActiveFor(603) == null, "...and nothing is started");
            var owner = svc.List(alice, false).Single(r => r.TmdbId == 603);
            check(owner.State == "ready" && owner.ReadyElsewhere && owner.ItemId == null, "the owner of an approved one: ready, ReadyElsewhere, no item id to open");

            // ---- 4. somebody else's request
            store.Add(Req("movie", 605, bob.Id, created: now));
            var results = new List<TmdbResultDto>
            {
                new() { TmdbId = 603, Kind = "movie", Title = "Hidden" },
                new() { TmdbId = 605, Kind = "movie", Title = "Absent" }
            };
            var annotated = svc.Annotate(results, carol);
            var h = annotated[0];
            check(h.RequestId == null && h.RequestState == null && !h.RequestedByMe && h.InLibraryAs == null && h.ItemId == null, "a stranger's search: somebody else's request for a hidden title is not shown at all");
            var absent = annotated[1];
            check(absent.RequestState == "pending" && absent.RequestId != null && !absent.RequestedByMe, "...but for a title that is not in the library it is shown as it is");

            var ownerSearch = svc.Annotate(results, alice)[0];
            check(ownerSearch.RequestedByMe && ownerSearch.RequestId != null, "the creator still sees their own request in the search");

            // dave joins the approved request of alice
            store.Update(stored.Id, r => r.AlsoRequestedBy.Add(dave.Id));
            var joinedList = svc.List(dave, false).Single(r => r.TmdbId == 603);
            var joinedFind = svc.FindForTitle("movie", 603, dave);
            var joinedSearch = svc.Annotate(results, dave)[0];
            check(joinedList.State == "ready" && joinedList.ReadyElsewhere && joinedList.ItemId == null, "a joiner of an approved request on a hidden title: List says ready, ReadyElsewhere, no item id (like the creator)");
            check(joinedList.Status == RequestStatus.Approved && joinedList.DecidedUtc != null && joinedList.Requesters == 2, "...with the real status, decision time and requesters");
            check(joinedFind?.State == "ready" && joinedFind.ReadyElsewhere && joinedFind.ItemId == null && joinedSearch.RequestedByMe && joinedSearch.RequestState == "ready" && joinedSearch.ItemId == null, "...View and the search say ready too, without an item id");
            check(svc.List(alice, false).Single(r => r.TmdbId == 603).State == "ready", "...while the creator still reads ready");
        }
        finally { f.LibraryMovie = null; cfg.RequestsAutoApprove = false; try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static void OverflowChecks(Action<bool, string> check)
    {
        var dir = TempDir();
        try
        {
            // The file starts full (2000): 1990 open ones of other users, 4 closed, 6 withdrawn. Seeded directly: every
            // add of the real thing writes the whole file, and 2000 of them are minutes for nothing.
            var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            var seed = new List<WatchRequest>();
            var open = new HashSet<Guid>();
            for (var i = 0; i < 1990; i++)
            {
                var r = Req("movie", 10000 + i, Guid.NewGuid(), i % 2 == 0 ? RequestStatus.Pending : RequestStatus.Approved, now.AddDays(-100).AddMinutes(i));
                seed.Add(r);
                open.Add(r.Id);
            }

            var closed = new List<WatchRequest>();
            for (var i = 0; i < 4; i++)
            {
                var r = Req("movie", 20000 + i, Guid.NewGuid(), i % 2 == 0 ? RequestStatus.Rejected : RequestStatus.Approved, now.AddDays(-150).AddMinutes(i));
                if (i % 2 == 0) r.DecidedUtc = now.AddDays(-20); else r.ReadyUtc = now.AddDays(-20);
                closed.Add(r);
                seed.Add(r);
            }

            var oldWithdrawn = new List<WatchRequest>();
            for (var i = 0; i < 6; i++)
            {
                var r = Req("movie", 30000 + i, Guid.NewGuid(), created: now.AddDays(-200).AddMinutes(i));
                r.WithdrawnUtc = now.AddDays(-190);
                oldWithdrawn.Add(r);
                seed.Add(r);
            }

            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "torr2jelly-requests.json");
            File.WriteAllText(file, JsonSerializer.Serialize(seed));
            var me = Guid.NewGuid();
            var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
            var since = now.AddDays(-7);
            List<WatchRequest> OnDisk() => JsonSerializer.Deserialize<List<WatchRequest>>(File.ReadAllText(file))!;
            bool OpenKept() => open.All(id => store.Get(id) != null);

            // create → withdraw, over and over
            var last = Guid.Empty;
            for (var i = 0; i < 40; i++)
            {
                var (outcome, added) = store.TryAdd(Req("movie", 40000 + i, me, created: now.AddMinutes(i)), 0, since);
                if (outcome != RequestAddOutcome.Added) { check(false, "setup: TryAdd added the request"); return; }
                last = added!.Id;
                store.MarkWithdrawn(last);
            }

            var disk = OnDisk();
            check(disk.Count <= 2000 + 1, "the file does not grow past MaxRequests (plus the one just added)");
            check(OpenKept(), "after the cycles every open request of the others is still there");
            check(closed.All(c => disk.Any(d => d.Id == c.Id)), "...and the closed ones are untouched while withdrawn ones can be dropped");
            check(oldWithdrawn.All(w => disk.All(d => d.Id != w.Id)), "the oldest withdrawn requests went first");
            check(disk.Any(d => d.Id == last && d.IsWithdrawn), "the newest withdrawn one is kept");

            // no more withdrawn ones: open requests are added and kept; the closed ones leave, the oldest first
            var added2 = new List<Guid>();
            for (var i = 0; i < 12; i++)
            {
                var (outcome, r) = store.TryAdd(Req("movie", 50000 + i, me, created: now.AddHours(1).AddMinutes(i)), 0, since);
                if (outcome != RequestAddOutcome.Added) { check(false, "setup: TryAdd added the open request"); return; }
                added2.Add(r!.Id);
                disk = OnDisk();
                if (i == 5)
                {
                    check(disk.All(d => !d.IsWithdrawn), "withdrawn requests are all gone before any closed one is dropped...");
                    check(closed.All(c => disk.Any(d => d.Id == c.Id)), "...none of the closed ones was dropped yet");
                }
            }

            disk = OnDisk();
            check(closed.All(c => disk.All(d => d.Id != c.Id)), "closed requests (rejected, ready) went once the withdrawn ones were out");
            check(OpenKept() && added2.All(id => store.Get(id) != null), "the open requests, old and new, were never dropped to make room");
            check(disk.Count == 1990 + 12 && disk.Count > 2000, "...even when that leaves the file over MaxRequests (the quota bounds open ones)");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ------------------------------------------------------------------------------------------------------------
    private static async Task DetailChecks(Action<bool, string> check)
    {
        // ---- an approved series with the automatic check off: auto_off only when no one-off check is ahead
        {
            using var f = new SeriesFixture();
            var dir = TempDir();
            try
            {
                var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
                var store = new RequestStore(PathsIn(dir), NullLogger<RequestStore>.Instance) { Clock = () => now };
                var svc = new RequestService(store, f.Engine, null!, null!, f.Service, null!, LibraryOf(), NullLogger<RequestService>.Instance) { Clock = () => now };
                var user = new RequestUser(Guid.NewGuid(), "alice", false);
                var request = store.Add(Req("series", 7777, user.Id, RequestStatus.Approved, now));
                var pending = (System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>)typeof(RequestService)
                    .GetField("_scanPending", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(svc)!;

                f.Config.AutoEpisodesEnabled = false;
                var before = svc.List(user, false).Single();
                check(before.State is "searching" or "not_found", "setup: the approved series is still being looked for (" + before.State + ")");
                check(before.Reason == "auto_off", "automatic check off, no one-off check ahead: auto_off");

                pending[request.Id] = 0;
                var ahead = svc.List(user, false).Single();
                check(ahead.Reason != "auto_off", "automatic check off, the one-off check after the scan still ahead: not auto_off yet");

                pending.TryRemove(request.Id, out _);
                check(svc.List(user, false).Single().Reason == "auto_off", "...and auto_off once that check is over");

                f.Config.AutoEpisodesEnabled = true;
                check(svc.List(user, false).Single().Reason != "auto_off", "automatic check on: never auto_off");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }

        // ---- StorageProbe: a path whose earlier probe has not returned is not probed again
        {
            var dir = TempDir();
            Directory.CreateDirectory(dir);
            try
            {
                var probe = new StorageProbe(NullLogger<StorageProbe>.Instance);
                var sample = typeof(StorageProbe).GetNestedType("DriveSample", BindingFlags.NonPublic)!;
                var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(sample))!;
                var task = (Task)source.GetType().GetProperty("Task")!.GetValue(source)!;
                var probes = (System.Collections.IDictionary)typeof(StorageProbe).GetField("_probes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(probe)!;

                var fresh = probe.Describe(new[] { ("media", (string?)dir) });
                check(fresh.Count == 1 && probes[dir] != null, "setup: an existing path is probed and described");

                probes[dir] = task; // an earlier probe of this path is still hanging
                var skipped = probe.Describe(new[] { ("media", (string?)dir) });
                check(skipped.Count == 0 && ReferenceEquals(probes[dir], task), "a path whose earlier probe has not returned: skipped, no new probe started");

                source.GetType().GetMethod("SetResult")!.Invoke(source, new object?[] { null });
                var again = probe.Describe(new[] { ("media", (string?)dir) });
                check(again.Count == 1 && !ReferenceEquals(probes[dir], task), "once the earlier probe has returned, the path is probed again");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }

        await Task.CompletedTask;
    }
}
