using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Targeted refresh: which folder items are asked to refresh which paths (Plan), how targets are folded together
/// (Collapse), the folders a transaction created and removed, and the batching in the notifier. Synthetic data only.
/// </summary>
public static class TargetedRefreshTests
{
    private static readonly Microsoft.Extensions.Logging.ILogger Log = NullLogger.Instance;

    private const string Shows = "/lib/shows";
    private const string Movies = "/lib/movies";
    private const string Alpha = "/lib/shows/Alpha Show (2020)";
    private const string Beta = "/lib/shows/Beta Show (2021)";

    public static async Task RunAsync(Action<bool, string> check)
    {
        PlanTests(check);
        CollapseTests(check);
        await TransactionTests(check);
        NotifierBatchTests(check);
        await TargetedRefreshReviewTests.RunAsync(check);
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "t2j-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static readonly CategoryRoot[] Roots = { new("Shows", Shows), new("Movies", Movies) };

    private static (List<RefreshTarget> Targets, List<string> Unresolved) Plan(
        string[] files, string[] dirs, Dictionary<string, Guid> items, Dictionary<string, string[]>? strms = null)
        => LibraryChangeNotifier.Plan(files, dirs, Roots,
            p => items.TryGetValue(p, out var id) ? id : null,
            d => strms != null && strms.TryGetValue(d, out var l) ? l : Array.Empty<string>());

    private static bool Same(IEnumerable<string> a, params string[] b) => a.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(b.OrderBy(x => x, StringComparer.Ordinal));

    private static void PlanTests(Action<bool, string> check)
    {
        Guid rootShows = Guid.NewGuid(), rootMovies = Guid.NewGuid(), alpha = Guid.NewGuid(), season1 = Guid.NewGuid(), beta = Guid.NewGuid();
        var ep1 = $"{Alpha}/Season 01/Alpha Show - S01E01.strm";
        var ep2 = $"{Alpha}/Season 01/Alpha Show - S01E02.strm";

        // A changed .strm in a season folder that is an item.
        var (t, u) = Plan(new[] { ep1 }, Array.Empty<string>(), new() { [Shows] = rootShows, [Alpha] = alpha, [$"{Alpha}/Season 01"] = season1 });
        check(t.Count == 1 && u.Count == 0 && t[0].ItemId == season1 && t[0].AnchorPath == $"{Alpha}/Season 01" && Same(t[0].Paths, ep1),
            "plan: a changed .strm goes to its season folder item, with just its own path");

        // movie.nfo in a movie folder that is not an item: the root is the anchor.
        var film = $"{Movies}/Film (2020)";
        var filmStrm = $"{film}/Film (2020).strm";
        (t, u) = Plan(new[] { $"{film}/movie.nfo" }, Array.Empty<string>(), new() { [Movies] = rootMovies }, new() { [film] = new[] { filmStrm } });
        check(t.Count == 1 && t[0].ItemId == rootMovies && t[0].AnchorPath == Movies, "plan: movie.nfo in a folder without an item is refreshed through the library root");
        check(Same(t[0].Paths, film, filmStrm) && !t[0].Paths.Contains(Movies), "plan: movie.nfo stands for its folder and its .strm files, the root itself is not among the paths");

        // A sidecar stands for the .strm it belongs to only.
        var e1 = $"{Alpha}/Season 01/Alpha Show - S01E01.strm";
        var strmMap = new Dictionary<string, string[]> { [$"{Alpha}/Season 01"] = new[] { ep1, ep2 } };
        var seasonItems = new Dictionary<string, Guid> { [Shows] = rootShows, [$"{Alpha}/Season 01"] = season1 };
        (t, u) = Plan(new[] { $"{Alpha}/Season 01/Alpha Show - S01E01.nfo" }, Array.Empty<string>(), seasonItems, strmMap);
        check(t.Count == 1 && Same(t[0].Paths, e1), "plan: X.nfo beside X.strm and Y.strm refreshes only X.strm");
        (t, u) = Plan(new[] { $"{Alpha}/Season 01/Alpha Show - S01E01-thumb.jpg" }, Array.Empty<string>(), seasonItems, strmMap);
        check(t.Count == 1 && Same(t[0].Paths, e1) && !t[0].Paths.Contains(ep2) && !t[0].Paths.Contains($"{Alpha}/Season 01"), "plan: X-thumb.jpg refreshes only X.strm, neither Y nor the folder");

        // A new series: neither folder has an item yet.
        var s = $"{Alpha}/Season 01";
        (t, u) = Plan(new[] { ep1, ep2 }, new[] { Alpha, s }, new() { [Shows] = rootShows });
        check(t.Count == 1 && t[0].ItemId == rootShows && t[0].AnchorPath == Shows, "plan: a new series is refreshed through the library root, one target");
        check(Same(t[0].Paths, Alpha, s, ep1, ep2), "plan: the new series' folders and files are all listed");

        // A deleted .strm whose season folder was removed.
        var gone = $"{Alpha}/Season 02/Alpha Show - S02E01.strm";
        (t, u) = Plan(new[] { gone }, new[] { $"{Alpha}/Season 02" }, new() { [Shows] = rootShows, [Alpha] = alpha });
        check(t.Count == 1 && t[0].ItemId == alpha && t[0].AnchorPath == Alpha, "plan: a deleted .strm goes to the nearest folder above that has an item");
        check(Same(t[0].Paths, gone, $"{Alpha}/Season 02"), "plan: the folder between the deleted path and its anchor is listed");

        // Deeper: two folders in between.
        var deep = $"{Alpha}/Season 03/Extras/Alpha Show - S03E01.strm";
        (t, u) = Plan(new[] { deep }, Array.Empty<string>(), new() { [Shows] = rootShows, [Alpha] = alpha });
        check(t.Count == 1 && Same(t[0].Paths, deep, $"{Alpha}/Season 03/Extras", $"{Alpha}/Season 03") && !t[0].Paths.Contains(Alpha), "plan: every folder between a path and its anchor is listed, the anchor is not");

        // Category roots in changedDirectories are ignored.
        (t, u) = Plan(Array.Empty<string>(), new[] { Shows, Movies + "/" }, new() { [Shows] = rootShows, [Movies] = rootMovies });
        check(t.Count == 0 && u.Count == 0, "plan: category roots among the changed folders are ignored");

        // No item up to the root.
        (t, u) = Plan(new[] { ep1 }, Array.Empty<string>(), new());
        check(t.Count == 0 && Same(u, ep1), "plan: no folder item up to the root leaves the path unresolved");

        // Two series in one call stay two targets.
        var b1 = $"{Beta}/Season 01/Beta Show - S01E01.strm";
        (t, u) = Plan(new[] { ep1, b1 }, Array.Empty<string>(), new() { [Shows] = rootShows, [Alpha] = alpha, [Beta] = beta });
        check(t.Count == 2 && t[0].AnchorPath == Alpha && t[1].AnchorPath == Beta && t[0].ItemId == alpha && t[1].ItemId == beta, "plan: two series changed at once give two targets, siblings are not merged");

        // Two paths below one item give one target.
        (t, u) = Plan(new[] { ep1, ep2 }, Array.Empty<string>(), new() { [Shows] = rootShows, [Alpha] = alpha });
        check(t.Count == 1 && t[0].ItemId == alpha && t[0].Paths.Contains(ep1) && t[0].Paths.Contains(ep2) && t[0].Paths.Contains($"{Alpha}/Season 01"), "plan: paths below the same item share one target (with the season folder between)");
    }

    private static void CollapseTests(Action<bool, string> check)
    {
        Guid rootId = Guid.NewGuid(), alpha = Guid.NewGuid(), season = Guid.NewGuid(), beta = Guid.NewGuid();
        var ep = $"{Alpha}/Season 01/Alpha Show - S01E01.strm";

        var r = LibraryChangeNotifier.Collapse(new[]
        {
            new RefreshTarget(season, $"{Alpha}/Season 01", new[] { ep }),
            new RefreshTarget(rootId, Shows, new[] { Alpha }),
        });
        check(r.Count == 1 && r[0].ItemId == rootId && r[0].AnchorPath == Shows, "collapse: a target inside another one is folded into the upper one");
        check(Same(r[0].Paths, Alpha, ep, $"{Alpha}/Season 01"), "collapse: the folders between the two anchors are added to the paths");

        r = LibraryChangeNotifier.Collapse(new[]
        {
            new RefreshTarget(alpha, Alpha, new[] { $"{Alpha}/b.strm" }),
            new RefreshTarget(alpha, Alpha, new[] { $"{Alpha}/a.strm", $"{Alpha}/b.strm" }),
        });
        check(r.Count == 1 && r[0].Paths.SequenceEqual(new[] { $"{Alpha}/a.strm", $"{Alpha}/b.strm" }), "collapse: targets of the same item are united, paths distinct and sorted");

        r = LibraryChangeNotifier.Collapse(new[]
        {
            new RefreshTarget(beta, Beta, new[] { $"{Beta}/x.strm" }),
            new RefreshTarget(alpha, Alpha, new[] { $"{Alpha}/x.strm" }),
        });
        check(r.Count == 2 && r[0].AnchorPath == Alpha && r[1].AnchorPath == Beta, "collapse: siblings stay separate, ordered by anchor path");

        // A sibling whose name only starts like the other anchor is not inside it.
        var near = Alpha + " Extra";
        r = LibraryChangeNotifier.Collapse(new[]
        {
            new RefreshTarget(alpha, Alpha, new[] { Alpha }),
            new RefreshTarget(beta, near, new[] { near }),
        });
        check(r.Count == 2, "collapse: a folder that only shares a name prefix is not treated as a child");

        check(LibraryChangeNotifier.Collapse(Array.Empty<RefreshTarget>()).Count == 0, "collapse: nothing in, nothing out");
    }

    private static async Task TransactionTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var jd = Path.Combine(root, "journal");
            var lib = Path.Combine(root, "lib");
            Directory.CreateDirectory(lib);

            using (var tx = new FileTransaction(jd, Log, "mkdir"))
            {
                var deep = Path.Combine(lib, "a", "b", "c");
                tx.EnsureDirectory(deep);
                check(tx.CreatedDirectories.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { Path.Combine(lib, "a"), Path.Combine(lib, "a", "b"), deep }),
                    "tx dirs: a nested new path lists every folder it created");
                check(!tx.CreatedDirectories.Contains(lib), "tx dirs: the parent that already existed is not listed as created");
                check(tx.ChangedDirectories.Contains(lib) && tx.ChangedDirectories.Contains(deep), "tx dirs: ChangedDirectories still holds the parents");
                check(tx.RemovedDirectories.Count == 0, "tx dirs: nothing removed yet");
                tx.Commit();
            }

            var empty = Path.Combine(lib, "empty");
            Directory.CreateDirectory(empty);
            using (var tx = new FileTransaction(jd, Log, "rmdir"))
            {
                check(tx.DeleteEmptyDirectory(empty), "tx dirs: an empty folder is removed");
                check(tx.RemovedDirectories.SequenceEqual(new[] { empty }) && tx.CreatedDirectories.Count == 0, "tx dirs: the removed folder is listed, nothing created");
                check(tx.ChangedDirectories.Contains(empty) && tx.ChangedDirectories.Contains(lib), "tx dirs: a removed folder and its parent are in ChangedDirectories");
                tx.Commit();
            }

            using (var tx = new FileTransaction(jd, Log, "files"))
            {
                await tx.WriteTextIfChangedAsync(Path.Combine(lib, "a", "x.strm"), "http://x/1\n", CancellationToken.None);
                check(tx.CreatedDirectories.Count == 0 && tx.RemovedDirectories.Count == 0, "tx dirs: a transaction that only writes files lists no created or removed folder");
                tx.Commit();
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private sealed record Queued(Guid Id, string[] Paths, RefreshPriority Priority);

    private static void NotifierBatchTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var shows = Path.Combine(root, "shows");
            var alphaDir = Path.Combine(shows, "Alpha Show (2020)");
            var betaDir = Path.Combine(shows, "Beta Show (2021)");
            foreach (var d in new[] { alphaDir, betaDir })
            {
                Directory.CreateDirectory(Path.Combine(d, "Season 01"));
            }

            var roots = new[] { new CategoryRoot("Shows", shows) };
            var ids = new Dictionary<string, Guid>(StringComparer.Ordinal)
            {
                [shows] = Guid.NewGuid(),
                [alphaDir] = Guid.NewGuid(),
                [betaDir] = Guid.NewGuid(),
            };

            var queued = new List<Queued>();
            var reported = new List<string>();
            var asked = new List<string>();

            var library = DispatchProxy.Create<ILibraryManager, Proxy>();
            ((Proxy)(object)library).Handler = (m, a) =>
            {
                if (m.Name == "FindByPath" && a![0] is string p)
                {
                    asked.Add(p);
                    return ids.TryGetValue(p, out var id) ? new Folder { Id = id, Path = p } : null;
                }

                return null;
            };
            var monitor = DispatchProxy.Create<ILibraryMonitor, Proxy>();
            ((Proxy)(object)monitor).Handler = (m, a) =>
            {
                if (m.Name == "ReportFileSystemChanged") reported.Add((string)a![0]!);
                return null;
            };
            var providers = DispatchProxy.Create<IProviderManager, Proxy>();
            ((Proxy)(object)providers).Handler = (m, a) =>
            {
                if (m.Name == "QueueRefresh")
                {
                    var options = a!.OfType<MetadataRefreshOptions>().Single();
                    queued.Add(new Queued(a.OfType<Guid>().Single(), options.RefreshPaths.ToArray(), a.OfType<RefreshPriority>().Single()));
                }

                return null;
            };
            var fs = DispatchProxy.Create<IFileSystem, Proxy>();

            var notifier = new LibraryChangeNotifier(monitor, library, Log, providers, fs) { Delay = TimeSpan.FromMinutes(10), MaxDelay = TimeSpan.FromMinutes(10) };
            var a1 = Path.Combine(alphaDir, "Season 01", "Alpha Show - S01E01.strm");
            var a2 = Path.Combine(alphaDir, "Season 01", "Alpha Show - S01E02.strm");
            var b1 = Path.Combine(betaDir, "Season 01", "Beta Show - S01E01.strm");
            var none = Array.Empty<string>();

            notifier.NotifyChanges(new[] { a1 }, none, none, none, roots);
            notifier.NotifyChanges(new[] { a2, b1 }, none, none, none, roots);
            check(queued.Count == 0, "notifier: nothing is queued before the delay has passed");
            notifier.Flush();
            check(queued.Count == 2 && queued.All(q => q.Priority == RefreshPriority.High), "notifier: two calls give the collapsed targets, each queued once, with High priority");
            var qa = queued.FirstOrDefault(q => q.Id == ids[alphaDir]);
            var qb = queued.FirstOrDefault(q => q.Id == ids[betaDir]);
            check(qa != null && qa.Paths.Contains(a1) && qa.Paths.Contains(a2) && qb != null && qb.Paths.Contains(b1) && !qb.Paths.Contains(a1), "notifier: each series gets its own paths, both calls' paths are merged");
            check(reported.Count == 0, "notifier: a queued refresh is not also reported to the library monitor");
            notifier.Flush();
            check(queued.Count == 2, "notifier: a second Flush queues nothing again");

            // Whole-folder refresh lists the .strm files below the folder.
            queued.Clear();
            File.WriteAllText(a1, "http://x/1\n");
            notifier.NotifyFolders(new[] { alphaDir }, roots);
            notifier.Flush();
            check(queued.Count == 1 && queued[0].Id == ids[alphaDir] && queued[0].Paths.Contains(a1) && queued[0].Paths.Contains(Path.Combine(alphaDir, "Season 01")),
                "notifier: NotifyFolders lists the .strm files and the folders below the folder");

            // A path with no folder item at all falls back to the folder-level report.
            queued.Clear();
            var orphanRoot = Path.Combine(root, "other");
            Directory.CreateDirectory(Path.Combine(orphanRoot, "Gamma"));
            var orphanRoots = new[] { new CategoryRoot("Other", orphanRoot) };
            notifier.NotifyChanges(new[] { Path.Combine(orphanRoot, "Gamma", "g.strm") }, none, none, none, orphanRoots);
            check(queued.Count == 0 && reported.SequenceEqual(new[] { Path.Combine(orphanRoot, "Gamma") }), "notifier: a path without a folder item is reported through its existing folder instead");

            // No provider manager: the changed folders go to the library monitor as before.
            reported.Clear();
            var plain = new LibraryChangeNotifier(monitor, library, Log);
            plain.NotifyChanges(new[] { a1 }, none, none, new[] { Path.Combine(alphaDir, "Season 01"), alphaDir }, roots);
            check(reported.SequenceEqual(new[] { alphaDir }) && queued.Count == 0, "notifier: without IProviderManager the changed folders are reported to the monitor (nested ones folded), nothing is queued");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
