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
        // ---- inherited "watched" on a new episode is taken off; a real playback is kept
        using (var f = new SeriesFixture())
        {
            var alice = new Jellyfin.Data.Entities.User("alice", "default", "default");
            var bob = new Jellyfin.Data.Entities.User("bob", "default", "default");
            var data = new Dictionary<string, UserItemData>
            {
                ["alice"] = new() { Key = "k", Played = true, PlayCount = 0, LastPlayedDate = DateTime.UtcNow },  // inherited
                ["bob"] = new() { Key = "k", Played = true, PlayCount = 2, LastPlayedDate = DateTime.UtcNow },    // really watched
            };
            var saved = new List<(string User, bool Played)>();
            var userData = DispatchProxy.Create<IUserDataManager, Proxy>();
            var calls = new List<string>();
            ((Proxy)(object)userData).Handler = (m, a) =>
            {
                calls.Add(m.Name + "(" + string.Join(",", (a ?? Array.Empty<object?>()).Select(x => x?.GetType().Name)) + ")");
                return m.Name switch
                {
                    "GetUserData" when a![0] is Jellyfin.Data.Entities.User u => data[u.Username],
                    "SaveUserData" when a![0] is Jellyfin.Data.Entities.User u && a[2] is UserItemData d => Record(saved, u.Username, d),
                    "SaveUserData" when a![0] is Guid id && a[2] is UserItemData d => Record(saved, id == alice.Id ? "alice" : "bob", d),
                    _ => null
                };
            };
            var users = DispatchProxy.Create<IUserManager, Proxy>();
            ((Proxy)(object)users).Handler = (m, _) => m.Name == "get_Users" ? new List<Jellyfin.Data.Entities.User> { alice, bob } : null;
            var path = Path.Combine(f.SeriesDir, "Season 02", "Show - S02E05.strm");
            var episode = new Episode { Id = Guid.NewGuid(), Path = path };
            var previous = BaseItem.UserDataManager;
            BaseItem.UserDataManager = userData;
            try
            {
                var library = DispatchProxy.Create<ILibraryManager, Proxy>();
                ((Proxy)(object)library).Handler = (m, a) => m.Name == "GetItemById" && !m.IsGenericMethod ? episode : null;
                var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
                var guard = new WatchedStateGuard(library, userData, users, f.Engine, NullLogger<WatchedStateGuard>.Instance) { Clock = () => now };
                guard.Enqueue(new Episode { Id = Guid.NewGuid(), Path = "/elsewhere/Show - S01E01.strm" });  // not the plugin's folder
                guard.Enqueue(episode);
                check(guard.Process() == 0 && saved.Count == 0, "a new episode is not judged before Jellyfin has attached its user data");
                now = now.AddSeconds(61);
                var cleared = guard.Process();
                check(cleared == 1 && saved.SequenceEqual(new[] { ("alice", false) }), "an inherited mark is taken off; a real playback is kept");
                check(!data["alice"].Played && data["bob"].Played && data["bob"].PlayCount == 2, "only the never-played mark changed");
                now = now.AddMinutes(10);
                data["alice"].Played = true; // re-attached late by Jellyfin
                check(guard.Process() == 1 && guard.Process() == 0, "a mark attached late is caught by the second look, then the episode is done");
            }
            finally
            {
                BaseItem.UserDataManager = previous;
            }
        }

        // ---- placeholder movies get the verified release, then are left alone
        using (var f = new Fixture())
        {
            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Matrix", 1999, "tt0133093", null);
            check(created.Folder != null && f.Engine.ListMoviePlaceholders().Count == 1, "a movie placeholder is listed");
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance) { SearchDelay = TimeSpan.Zero };
            f.FindReturnsMatrix = true;
            var report = await service.RunAsync(false, default);
            var strm = Directory.GetFiles(created.Folder!, "*.strm").Select(File.ReadAllText).ToList();
            check(report.Added == 1 && strm.Any(t => t.Contains("link=" + f.Metadata.Hash)) && !strm.Any(t => t.Contains("t2j-placeholder")), "the placeholder becomes the verified release");
            check(f.Engine.ListMoviePlaceholders().Count == 0 && service.Status().Single().State == "added", "a filled placeholder is no longer waiting");
        }

        using (var f = new Fixture())
        {
            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Matrix", 1999, "tt0133093", null);
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance) { SearchDelay = TimeSpan.Zero, Clock = () => now };
            f.FindReturnsMatrix = true;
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
