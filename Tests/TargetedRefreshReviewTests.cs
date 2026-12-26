using System.Reflection;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Targeted refresh, second part: versions listed with a changed .strm, sidecar names, the transaction's before-change
/// and finished hooks, the library monitor looking away, and the notifier's timer, re-entry, failures and stop.
/// Synthetic data only.
/// </summary>
public static class TargetedRefreshReviewTests
{
    private static readonly Microsoft.Extensions.Logging.ILogger Log = NullLogger.Instance;

    public static async Task RunAsync(Action<bool, string> check)
    {
        VersionTests(check);
        SidecarTests(check);
        await TransactionHookTests(check);
        LookAwayTests(check);
        await TimerTests(check);
    }

    private static bool Same(IEnumerable<string> a, params string[] b) => a.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(b.OrderBy(x => x, StringComparer.Ordinal));

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "t2j-refresh2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void VersionTests(Action<bool, string> check)
    {
        const string movies = "/lib/movies";
        const string shows = "/lib/shows";
        var roots = new[] { new CategoryRoot("Movies", movies), new CategoryRoot("Shows", shows) };
        var film = $"{movies}/Film (2020)";
        var primary = $"{film}/Film (2020).strm";
        var version = $"{film}/Film (2020) [e7e7e7e7].strm";

        check(Same(LibraryChangeNotifier.VersionsOf(version, new[] { primary, version }, folderIsItem: false), primary, version),
            "versions: in a folder that is not an item (a movie) every .strm is a version");

        var season = $"{shows}/Alpha Show (2020)/Season 01";
        var e1 = $"{season}/Alpha Show - S01E01.strm";
        var e1b = $"{season}/Alpha Show - S01E01 [e7e7e7e7].strm";
        var e2 = $"{season}/Alpha Show - S01E02.strm";
        var e10 = $"{season}/Alpha Show - S01E10.strm";
        var folder = new[] { e1, e1b, e2, e10 };
        check(Same(LibraryChangeNotifier.VersionsOf(e1b, folder, folderIsItem: true), e1, e1b), "versions: in a season only the files of the same episode are versions");
        check(Same(LibraryChangeNotifier.VersionsOf($"{season}/Alpha Show - s1e1 [x].strm", folder, folderIsItem: true), e1, e1b), "versions: SxxEyy is matched without case and leading zeros");
        check(!LibraryChangeNotifier.VersionsOf(e1, folder, folderIsItem: true).Contains(e10), "versions: S01E1 is not S01E10");
        check(!LibraryChangeNotifier.VersionsOf($"{season}/Extra clip.strm", folder, folderIsItem: true).Any(), "versions: a file without SxxEyy in a season has no versions");

        // Plan: the new version of a movie lists the primary too, through the library folder.
        Guid rootMovies = Guid.NewGuid(), rootShows = Guid.NewGuid(), seasonId = Guid.NewGuid();
        var (t, u) = LibraryChangeNotifier.Plan(new[] { version }, Array.Empty<string>(), roots,
            p => p == movies ? rootMovies : null,
            d => d == film ? new[] { primary, version } : Array.Empty<string>());
        check(t.Count == 1 && u.Count == 0 && t[0].ItemId == rootMovies && t[0].Paths.Contains(primary) && t[0].Paths.Contains(version),
            "plan: a movie's new version lists the primary version as well");

        // Plan: the new version of an episode lists that episode's other file, not its neighbours.
        (t, u) = LibraryChangeNotifier.Plan(new[] { e1b }, Array.Empty<string>(), roots,
            p => p == shows ? rootShows : p == season ? seasonId : null,
            d => d == season ? folder : Array.Empty<string>());
        check(t.Count == 1 && t[0].ItemId == seasonId && Same(t[0].Paths, e1, e1b), "plan: an episode's new version lists the episode's other version only");
    }

    private static void SidecarTests(Action<bool, string> check)
    {
        check(LibraryChangeNotifier.IsSidecarOf("Alpha Show - S01E01", "Alpha Show - S01E01"), "sidecar: the same name belongs to the .strm");
        check(LibraryChangeNotifier.IsSidecarOf("Alpha Show - S01E01-thumb", "Alpha Show - S01E01"), "sidecar: name-thumb belongs to the .strm");
        check(LibraryChangeNotifier.IsSidecarOf("alpha show - s01e01.en", "Alpha Show - S01E01"), "sidecar: name.en (a subtitle) belongs to it, without case");
        check(!LibraryChangeNotifier.IsSidecarOf("Alpha Show - S01E10", "Alpha Show - S01E1"), "sidecar: S01E10 does not belong to S01E1");
        check(!LibraryChangeNotifier.IsSidecarOf("Alpha Show - S01E01x", "Alpha Show - S01E01"), "sidecar: a longer name without a separator does not belong to it");

        const string shows = "/lib/shows";
        var season = $"{shows}/Alpha Show (2020)/Season 01";
        var e1 = $"{season}/Alpha Show - S01E1.strm";
        var e10 = $"{season}/Alpha Show - S01E10.strm";
        var seasonId = Guid.NewGuid();
        var (t, _) = LibraryChangeNotifier.Plan(new[] { $"{season}/Alpha Show - S01E10.nfo" }, Array.Empty<string>(), new[] { new CategoryRoot("Shows", shows) },
            p => p == season ? seasonId : null,
            d => d == season ? new[] { e1, e10 } : Array.Empty<string>());
        check(t.Count == 1 && Same(t[0].Paths, e10), "plan: S01E10.nfo refreshes S01E10.strm only, not S01E1.strm");
    }

    private static async Task TransactionHookTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var jd = Path.Combine(root, "journal");
            var lib = Path.Combine(root, "lib");
            var a = Path.Combine(lib, "a");
            Directory.CreateDirectory(a);

            var before = new List<string>();
            var finished = new List<IReadOnlyCollection<string>>();
            using (var tx = new FileTransaction(jd, Log, "hooks") { BeforeChange = before.Add, Finished = finished.Add })
            {
                await tx.WriteTextIfChangedAsync(Path.Combine(a, "x.strm"), "http://x/1\n", CancellationToken.None);
                check(before.SequenceEqual(new[] { a }), "tx hooks: the folder is reported before its first change");
                await tx.WriteTextIfChangedAsync(Path.Combine(a, "y.strm"), "http://x/2\n", CancellationToken.None);
                var made = Path.Combine(lib, "b");
                tx.EnsureDirectory(made);
                check(before.Count == 2 && before[1] == made, "tx hooks: a second file in the same folder adds nothing, a new folder is reported itself");
                check(finished.Count == 0, "tx hooks: nothing finished before the commit");
                tx.Commit();
                check(finished.Count == 1 && Same(finished[0], a, made), "tx hooks: the commit reports every folder once");
            }

            check(finished.Count == 1, "tx hooks: disposing a committed transaction does not report again");

            before.Clear();
            finished.Clear();
            using (var tx = new FileTransaction(jd, Log, "taken back") { BeforeChange = before.Add, Finished = finished.Add })
            {
                await tx.WriteTextIfChangedAsync(Path.Combine(a, "z.strm"), "http://x/3\n", CancellationToken.None);
                tx.Rollback();
                check(finished.Count == 1 && Same(finished[0], a), "tx hooks: a transaction taken back reports its folders too");
            }

            check(finished.Count == 1 && !File.Exists(Path.Combine(a, "z.strm")), "tx hooks: reported once, and the rollback itself still happened");

            using (var tx = new FileTransaction(jd, Log, "throwing") { BeforeChange = _ => throw new InvalidOperationException("synthetic"), Finished = _ => throw new InvalidOperationException("synthetic") })
            {
                await tx.WriteTextIfChangedAsync(Path.Combine(a, "w.strm"), "http://x/4\n", CancellationToken.None);
                tx.Commit();
            }

            check(File.Exists(Path.Combine(a, "w.strm")), "tx hooks: handlers that throw do not stop the transaction");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class Rig
    {
        public readonly List<(string Method, string Path, bool Refresh)> Monitor = new();
        public readonly List<string[]> Queued = new();
        public ILibraryManager Library = null!;
        public ILibraryMonitor MonitorProxy = null!;
        public IProviderManager Providers = null!;
        public IFileSystem Fs = null!;
        public Func<MethodInfo, object?[]?, object?>? OnQueue;
        public bool MonitorThrows;
        public bool ScanThrows;
        public int Scans;
    }

    private static Rig MakeRig(Dictionary<string, Guid> ids)
    {
        var rig = new Rig();
        rig.Library = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)rig.Library).Handler = (m, a) =>
        {
            if (m.Name == "FindByPath" && a![0] is string p)
            {
                return ids.TryGetValue(p, out var id) ? new Folder { Id = id, Path = p } : null;
            }

            if (m.Name == "QueueLibraryScan")
            {
                rig.Scans++;
                if (rig.ScanThrows) throw new InvalidOperationException("synthetic scan failure");
            }

            return null;
        };
        rig.MonitorProxy = DispatchProxy.Create<ILibraryMonitor, Proxy>();
        ((Proxy)(object)rig.MonitorProxy).Handler = (m, a) =>
        {
            if (m.Name.StartsWith("ReportFileSystemChange", StringComparison.Ordinal))
            {
                lock (rig.Monitor) rig.Monitor.Add((m.Name, (string)a![0]!, a.Length > 1 && a[1] is true));
                if (rig.MonitorThrows) throw new InvalidOperationException("synthetic monitor failure");
            }

            return null;
        };
        rig.Providers = DispatchProxy.Create<IProviderManager, Proxy>();
        ((Proxy)(object)rig.Providers).Handler = (m, a) =>
        {
            if (m.Name == "QueueRefresh")
            {
                lock (rig.Queued) rig.Queued.Add(a!.OfType<MetadataRefreshOptions>().Single().RefreshPaths.ToArray());
                return rig.OnQueue?.Invoke(m, a);
            }

            return null;
        };
        rig.Fs = DispatchProxy.Create<IFileSystem, Proxy>();
        return rig;
    }

    private static void LookAwayTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var shows = Path.Combine(root, "shows");
            var orphanRoot = Path.Combine(root, "other");
            Directory.CreateDirectory(Path.Combine(orphanRoot, "Gamma"));
            Directory.CreateDirectory(shows);
            var roots = new[] { new CategoryRoot("Other", orphanRoot) };
            var rig = MakeRig(new Dictionary<string, Guid> { [shows] = Guid.NewGuid() });
            var none = Array.Empty<string>();

            using var notifier = new LibraryChangeNotifier(rig.MonitorProxy, rig.Library, Log, rig.Providers, rig.Fs) { Delay = TimeSpan.FromMinutes(10), MaxDelay = TimeSpan.FromMinutes(10) };
            check(notifier.LookAway(shows), "look away: with targeted refresh available the monitor is told to look away");
            check(rig.Monitor.SequenceEqual(new[] { ("ReportFileSystemChangeBeginning", shows, false) }), "look away: ReportFileSystemChangeBeginning for the folder");

            // While the monitor looks away, a fallback report goes out with the 45-second pair instead of directly.
            var gamma = Path.Combine(orphanRoot, "Gamma");
            rig.Monitor.Clear();
            notifier.NotifyChanges(new[] { Path.Combine(gamma, "g.strm") }, none, none, none, roots);
            check(rig.Monitor.SequenceEqual(new[] { ("ReportFileSystemChangeComplete", gamma, true) }), "look away: a fallback report waits for the monitor (complete with refresh), no direct report");

            rig.Monitor.Clear();
            notifier.LookBack(new[] { shows, Path.Combine(root, "never-looked-away") });
            check(rig.Monitor.SequenceEqual(new[] { ("ReportFileSystemChangeComplete", shows, false) }), "look back: complete without a refresh, only for folders it looked away from");

            // Without IProviderManager nothing looks away, and the fallback is the direct report.
            var plainRig = MakeRig(new Dictionary<string, Guid>());
            using var plain = new LibraryChangeNotifier(plainRig.MonitorProxy, plainRig.Library, Log);
            check(!plain.LookAway(shows) && plainRig.Monitor.Count == 0, "look away: without targeted refresh the monitor is left alone");
            plain.NotifyChanges(new[] { Path.Combine(gamma, "g.strm") }, none, none, new[] { gamma }, roots);
            check(plainRig.Monitor.SequenceEqual(new[] { ("ReportFileSystemChanged", gamma, false) }), "look away: without it the fallback reports directly");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }

        return condition();
    }

    private static async Task TimerTests(Action<bool, string> check)
    {
        var root = TempDir();
        try
        {
            var shows = Path.Combine(root, "shows");
            var alpha = Path.Combine(shows, "Alpha Show (2020)");
            Directory.CreateDirectory(Path.Combine(alpha, "Season 01"));
            var roots = new[] { new CategoryRoot("Shows", shows) };
            var ids = new Dictionary<string, Guid> { [shows] = Guid.NewGuid(), [alpha] = Guid.NewGuid() };
            var none = Array.Empty<string>();
            string Ep(int n) => Path.Combine(alpha, "Season 01", $"Alpha Show - S01E{n:00}.strm");

            // The delay: one change is queued shortly after, by the timer.
            var rig = MakeRig(ids);
            using (var notifier = new LibraryChangeNotifier(rig.MonitorProxy, rig.Library, Log, rig.Providers, rig.Fs) { Delay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromSeconds(5) })
            {
                notifier.NotifyChanges(new[] { Ep(1) }, none, none, none, roots);
                check(rig.Queued.Count == 0, "timer: not queued at once");
                check(await WaitFor(() => rig.Queued.Count == 1, 3000), "timer: queued by the timer after the delay");
            }

            // MaxDelay: a steady stream of changes (each restarting the delay) is still queued once MaxDelay has passed.
            rig = MakeRig(ids);
            using (var notifier = new LibraryChangeNotifier(rig.MonitorProxy, rig.Library, Log, rig.Providers, rig.Fs) { Delay = TimeSpan.FromMilliseconds(300), MaxDelay = TimeSpan.FromMilliseconds(600) })
            {
                var started = DateTime.UtcNow;
                var firstAt = TimeSpan.Zero;
                for (var i = 1; i <= 30 && firstAt == TimeSpan.Zero; i++)
                {
                    notifier.NotifyChanges(new[] { Ep(i) }, none, none, none, roots);
                    await Task.Delay(100);
                    lock (rig.Queued)
                    {
                        if (rig.Queued.Count > 0) firstAt = DateTime.UtcNow - started;
                    }
                }

                check(firstAt > TimeSpan.Zero && firstAt < TimeSpan.FromMilliseconds(2000), "timer: changes every 100 ms (delay 300 ms) are queued once MaxDelay (600 ms) has passed, not after the stream ends");
                check(rig.Queued.Count == 1 && rig.Queued[0].Length > 2, "timer: the changes up to then went out as one refresh");
            }

            // A change reported while a flush is queueing (re-entry from Jellyfin's side) is kept for the next flush.
            rig = MakeRig(ids);
            using (var notifier = new LibraryChangeNotifier(rig.MonitorProxy, rig.Library, Log, rig.Providers, rig.Fs) { Delay = TimeSpan.FromMinutes(10), MaxDelay = TimeSpan.FromMinutes(10) })
            {
                var reentered = false;
                rig.OnQueue = (_, _) =>
                {
                    if (!reentered)
                    {
                        reentered = true;
                        notifier.NotifyChanges(new[] { Ep(2) }, none, none, none, roots);
                    }

                    return null;
                };
                notifier.NotifyChanges(new[] { Ep(1) }, none, none, none, roots);
                notifier.Flush();
                check(rig.Queued.Count == 1 && rig.Queued[0].Contains(Ep(1)) && !rig.Queued[0].Contains(Ep(2)), "re-entry: a change made during a flush does not join the batch being queued");
                notifier.Flush();
                check(rig.Queued.Count == 2 && rig.Queued[1].Contains(Ep(2)), "re-entry: it is queued by the next flush");
            }

            // Stop: what is pending is queued when the notifier is disposed; later changes go out at once.
            rig = MakeRig(ids);
            var stopping = new LibraryChangeNotifier(rig.MonitorProxy, rig.Library, Log, rig.Providers, rig.Fs) { Delay = TimeSpan.FromMinutes(10), MaxDelay = TimeSpan.FromMinutes(10) };
            stopping.NotifyChanges(new[] { Ep(3) }, none, none, none, roots);
            stopping.Dispose();
            check(rig.Queued.Count == 1 && rig.Queued[0].Contains(Ep(3)), "stop: pending refreshes are queued on Dispose");
            stopping.NotifyChanges(new[] { Ep(4) }, none, none, none, roots);
            check(rig.Queued.Count == 2 && rig.Queued[1].Contains(Ep(4)), "stop: a change after Dispose is queued at once, without a timer");
            stopping.Dispose();
            check(rig.Queued.Count == 2, "stop: a second Dispose queues nothing again");

            // Failures: a refresh that throws, a monitor that throws and a scan that throws end in neither Flush nor the timer.
            rig = MakeRig(ids);
            rig.OnQueue = (_, _) => throw new InvalidOperationException("synthetic queue failure");
            rig.MonitorThrows = true;
            rig.ScanThrows = true;
            using (var notifier = new LibraryChangeNotifier(rig.MonitorProxy, rig.Library, Log, rig.Providers, rig.Fs) { Delay = TimeSpan.FromMinutes(10), MaxDelay = TimeSpan.FromMinutes(10) })
            {
                notifier.NotifyChanges(new[] { Ep(5) }, none, none, none, roots);
                var threw = false;
                try { notifier.Flush(); } catch { threw = true; }
                check(!threw && rig.Scans == 1, "failures: a failing queue falls back to the monitor, then to a scan, and Flush does not throw");

                notifier.Delay = TimeSpan.FromMilliseconds(50);
                notifier.NotifyChanges(new[] { Ep(6) }, none, none, none, roots);
                check(await WaitFor(() => rig.Scans == 2, 3000), "failures: the timer's flush runs through the same failures without ending the process");
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
