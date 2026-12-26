using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>The inherited-watched guard (fake user data) and the placeholder-movie fill (the discovery fixture).</summary>
public static class GuardAndMovieTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        // ---- a file the plugin just added loses a carried-over "watched" mark; nothing else is touched
        using (var f = new SeriesFixture())
        {
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var alice = new Jellyfin.Data.Entities.User("alice", "default", "default");
            var bob = new Jellyfin.Data.Entities.User("bob", "default", "default");
            var data = new Dictionary<string, UserItemData>
            {
                ["alice"] = new() { Key = "k", Played = true, PlayCount = 3, LastPlayedDate = now.AddDays(-20) }, // carried over (even with plays)
                ["bob"] = new() { Key = "k", Played = false, PlayCount = 0 },
            };
            var saved = new List<(string User, bool Played)>();
            var userData = DispatchProxy.Create<IUserDataManager, Proxy>();
            ((Proxy)(object)userData).Handler = (m, a) => m.Name switch
            {
                "GetUserData" when a![0] is Jellyfin.Data.Entities.User u => data[u.Username],
                "SaveUserData" when a![0] is Jellyfin.Data.Entities.User u && a[2] is UserItemData d => Record(saved, u.Username, d),
                "SaveUserData" when a![0] is Guid id && a[2] is UserItemData d => Record(saved, id == alice.Id ? "alice" : "bob", d),
                _ => null
            };
            var users = DispatchProxy.Create<IUserManager, Proxy>();
            ((Proxy)(object)users).Handler = (m, _) => m.Name == "get_Users" ? new List<Jellyfin.Data.Entities.User> { alice, bob } : null;
            var fresh = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(f.SeriesDir, "Season 02", "Show - S02E05.strm") };
            var old = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(f.SeriesDir, "Season 02", "Show - S02E01.strm") };
            var previous = BaseItem.UserDataManager;
            BaseItem.UserDataManager = userData;
            try
            {
                var library = DispatchProxy.Create<ILibraryManager, Proxy>();
                ((Proxy)(object)library).Handler = (m, a) => m.Name == "GetItemById" && !m.IsGenericMethod ? (a![0] is Guid g && g == old.Id ? old : fresh) : null;
                var guard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { Clock = () => now };
                guard.MarkFresh(new[] { fresh.Path });
                guard.Enqueue(old);   // an item the plugin did not just add: never queued
                guard.Enqueue(fresh);
                check(guard.Process() == 0 && saved.Count == 0, "a new item is not judged before Jellyfin has attached its user data");
                now = now.AddSeconds(61);
                check(guard.Process() == 1 && saved.SequenceEqual(new[] { ("alice", false) }), "a carried-over mark on a file the plugin added is taken off, play count or not");
                check(data["alice"].Played == false, "the mark is gone");
                now = now.AddMinutes(1);
                data["bob"].Played = true; data["bob"].PlayCount = 1; data["bob"].LastPlayedDate = now; // bob watches it right away
                now = now.AddMinutes(10);
                check(guard.Process() == 0 && data["bob"].Played, "a playback after the file was added is kept");
                check(guard.Process() == 0, "after the second look the item is done");
            }
            finally
            {
                BaseItem.UserDataManager = previous;
            }
        }

        // ---- an item Jellyfin created before the plugin registered the file is checked too
        using (var f = new SeriesFixture())
        {
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var carol = new Jellyfin.Data.Entities.User("carol", "default", "default");
            var data = new UserItemData { Key = "k", Played = true, PlayCount = 1, LastPlayedDate = now.AddDays(-60) };
            var userData = DispatchProxy.Create<IUserDataManager, Proxy>();
            ((Proxy)(object)userData).Handler = (m, a) => m.Name == "GetUserData" ? data : null;
            var users = DispatchProxy.Create<IUserManager, Proxy>();
            ((Proxy)(object)users).Handler = (m, _) => m.Name == "get_Users" ? new List<Jellyfin.Data.Entities.User> { carol } : null;
            var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = Path.Combine(f.Config.MediaRootPath, "movies", "Film (2017)", "Film (2017).strm") };
            var library = DispatchProxy.Create<ILibraryManager, Proxy>();
            ((Proxy)(object)library).Handler = (m, a) => m.Name switch
            {
                "FindByPath" when a![0] is string path && path == movie.Path => movie,
                "GetItemById" when !m.IsGenericMethod => movie,
                _ => null
            };
            var previous = BaseItem.UserDataManager;
            BaseItem.UserDataManager = userData;
            try
            {
                var guard = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { Clock = () => now };
                guard.MarkFresh(new[] { movie.Path }); // the item exists already: no ItemAdded will come
                now = now.AddSeconds(61);
                check(guard.Process() == 1 && !data.Played, "an item Jellyfin created before the plugin registered it loses the carried-over mark too");
            }
            finally
            {
                BaseItem.UserDataManager = previous;
            }
        }

        // ---- a file the plugin added whose item Jellyfin created while the plugin was not running: found after the restart
        using (var f = new SeriesFixture())
        {
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var dave = new Jellyfin.Data.Entities.User("dave", "default", "default");
            var data = new UserItemData { Key = "k", Played = true, PlayCount = 1, LastPlayedDate = now.AddDays(-30) };
            var userData = DispatchProxy.Create<IUserDataManager, Proxy>();
            ((Proxy)(object)userData).Handler = (m, a) => m.Name == "GetUserData" ? data : null;
            var users = DispatchProxy.Create<IUserManager, Proxy>();
            ((Proxy)(object)users).Handler = (m, _) => m.Name == "get_Users" ? new List<Jellyfin.Data.Entities.User> { dave } : null;
            var episode = new Episode { Id = Guid.NewGuid(), Path = Path.Combine(f.SeriesDir, "Season 02", "Show - S02E07.strm") };
            var created = false;
            var library = DispatchProxy.Create<ILibraryManager, Proxy>();
            ((Proxy)(object)library).Handler = (m, a) => m.Name switch
            {
                "FindByPath" when created && a![0] is string path && path == episode.Path => episode,
                "GetItemById" when !m.IsGenericMethod && created => episode,
                _ => null
            };
            var previous = BaseItem.UserDataManager;
            BaseItem.UserDataManager = userData;
            var state = Path.Combine(f.Root, "guard-restart", "watched-guard.json");
            try
            {
                var before = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = state, Clock = () => now };
                before.MarkFresh(new[] { episode.Path }); // no item yet: remembered by its path
                created = true;                          // Jellyfin creates it while the plugin is not running
                var after = new WatchedStateGuard(library, userData, users, NullLogger<WatchedStateGuard>.Instance) { StatePath = state, Clock = () => now };
                after.Load();
                after.Process();
                now = now.AddSeconds(61);
                check(after.Process() == 1 && !data.Played, "an item Jellyfin created while the plugin was not running loses the carried-over mark after the restart");
            }
            finally
            {
                BaseItem.UserDataManager = previous;
            }
        }

        // ---- the new-episode service registers exactly the episodes it brought in, not the ones it replaced
        using (var f = new SeriesFixture())
        {
            var guard = new WatchedStateGuard(DispatchProxy.Create<ILibraryManager, Proxy>(), DispatchProxy.Create<IUserDataManager, Proxy>(), DispatchProxy.Create<IUserManager, Proxy>(), NullLogger<WatchedStateGuard>.Instance);
            var service = f.NewService(guard);
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3); // the season's own release, one episode more: replaces A in place
            await service.RunAsync(false, null, default);
            var fresh = ((System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(WatchedStateGuard)
                .GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(guard)!).Keys.Select(Path.GetFileName).ToList();
            check(fresh.Count == 1 && fresh[0]!.Contains("S02E03"), "only the episode that was not there before is treated as new");
        }

        // ---- placeholder movies get the verified release, then are left alone
        using (var f = new Fixture())
        {
            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Quiver", 1999, "tt0700603", null);
            check(created.Folder != null && f.Engine.ListMoviePlaceholders().Count == 1, "a movie placeholder is listed");
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance) { SearchDelay = TimeSpan.Zero };
            f.FindReturnsQuiver = true;
            var report = await service.RunAsync(false, default);
            var strm = Directory.GetFiles(created.Folder!, "*.strm").Select(File.ReadAllText).ToList();
            check(report.Added == 1 && strm.Any(t => t.Contains("link=" + f.Metadata.Hash)) && !strm.Any(t => t.Contains("t2j-placeholder")), "the placeholder becomes the verified release");
            check(f.Engine.ListMoviePlaceholders().Count == 0 && service.Status().Single().State == "added", "a filled placeholder is no longer waiting");
        }

        using (var f = new Fixture())
        {
            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Quiver", 1999, "tt0700603", null);
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance) { SearchDelay = TimeSpan.Zero, Clock = () => now };
            f.FindReturnsQuiver = true;
            f.MissingIds = true; // only releases without ids: not proof enough
            await service.RunAsync(false, default);
            var state = service.Status().Single();
            check(state.State == "waiting" && state.Message!.Contains("без id") && state.NextCheckUtc == now.AddHours(24), "a movie without a verified release waits a day and says why");
            var searches = f.Searches.Count;
            await service.RunAsync(false, default);
            check(f.Searches.Count == searches, "it is not searched again before its time");
            check(Directory.GetFiles(created.Folder!, "*.strm").All(p => File.ReadAllText(p).Contains("t2j-placeholder")), "the placeholder stays as it was");
        }
    }

    private static object? Record(List<(string, bool)> saved, string user, UserItemData data)
    {
        saved.Add((user, data.Played));
        return null;
    }
}
