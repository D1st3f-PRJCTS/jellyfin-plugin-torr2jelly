using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>Regression tests of the 1.2.4 hotfix.</summary>
public static partial class HotfixTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await OrphanGuardAsync(check);
        await NoGetAsync(check);
    }

    private static string H(int n) => "ab" + n.ToString("x38");

    /// <summary>A library file (.strm) of a torrent; old enough to leave the grace period.</summary>
    private static string Lib(SeriesFixture f, string hash, int index, bool old = true)
    {
        var dir = Path.Combine(f.SeriesDir, "Season 09");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, hash[^8..] + "-" + index + ".strm");
        File.WriteAllText(path, "http://torrserver.test/stream?link=" + hash + "&index=" + (index + 1) + "&play");
        if (old) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        return path;
    }

    /// <summary>The torrent is listed by TorrServer and has library files.</summary>
    private static List<string> Alive(SeriesFixture f, int n, int files = 1)
    {
        var paths = new List<string>();
        var hash = H(n);
        f.Server[hash] = ("alive " + n, new());
        for (var i = 0; i < files; i++) paths.Add(Lib(f, hash, i));
        return paths;
    }

    private static List<string> Orphan(SeriesFixture f, int n, int files = 1, bool old = true)
        => Enumerable.Range(0, files).Select(i => Lib(f, H(n), i, old)).ToList();

    private static async Task OrphanGuardAsync(Action<bool, string> check)
    {
        // ---- dry run: nothing is deleted, the list is returned
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 12; i++) Alive(f, i);
            var orphan = Orphan(f, 100, 1);
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Refused == null && !plan.OverThreshold && plan.Files.Count == 1 && plan.Files[0].Path == orphan[0] && plan.Files[0].Hash == H(100), "F1: the dry run lists the orphan file");
            check(File.Exists(orphan[0]), "F1: the dry run deletes nothing");
            check(plan.LibraryFiles == 13 && plan.LibraryTorrents == 13 && plan.ServerTorrents == 12 && plan.OrphanTorrents == 1, "F1: the dry run counts the library and the server");

            // ---- confirmed purge deletes exactly the approved, still orphaned file
            var (p2, deleted) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, new[] { orphan[0] }, false, default);
            check(p2.Refused == null && deleted == 1 && !File.Exists(orphan[0]), "F1: a confirmed purge inside the threshold deletes the orphan");
        }

        // ---- the server list is empty
        using (var f = new SeriesFixture())
        {
            var files = Orphan(f, 1, 2);
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Refused == OrphanPlan.RefusedServerEmpty && plan.Files.Count == 0 && files.All(File.Exists), "F1: an empty TorrServer list is refused (dry run)");
            var (p2, d) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, files, true, default);
            check(p2.Refused == "server_empty" && d == 0 && files.All(File.Exists), "F1: an empty TorrServer list deletes nothing even with force");
            var sync = await f.Engine.FullSyncFromServerAsync(f.Client, true, default);
            check(sync.OrphansDeleted == 0 && files.All(File.Exists), "F1: FullSync with purge never purges on an empty list");
        }

        // ---- TorrServer is down
        using (var f = new SeriesFixture())
        {
            Alive(f, 1);
            var files = Orphan(f, 2, 1);
            f.ServerDown = true;
            var threw = false;
            try { await f.Engine.SyncAndPlanOrphansAsync(f.Client, default); } catch (InvalidOperationException) { threw = true; }
            check(threw && files.All(File.Exists), "F1: an unreachable TorrServer fails the dry run and deletes nothing");
            threw = false;
            try { await f.Engine.PurgeConfirmedOrphansAsync(f.Client, files, true, default); } catch (InvalidOperationException) { threw = true; }
            check(threw && files.All(File.Exists), "F1: an unreachable TorrServer fails the purge and deletes nothing");
            threw = false;
            try { await f.Engine.FullSyncFromServerAsync(f.Client, true, default); } catch (InvalidOperationException) { threw = true; }
            check(threw && files.All(File.Exists), "F1: an unreachable TorrServer fails FullSyncFromServer and deletes nothing");
        }

        // ---- another or reset TorrServer: more than half of >= 10 library torrents are missing
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 4; i++) Alive(f, i);
            var orphans = new List<string>();
            for (var i = 11; i <= 16; i++) orphans.AddRange(Orphan(f, i));
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Refused == OrphanPlan.RefusedServerMismatch && plan.Files.Count == 0, "F1: 6 of 10 torrents missing is refused as server_mismatch");
            var (p2, d) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, orphans, true, default);
            check(p2.Refused == "server_mismatch" && d == 0 && orphans.All(File.Exists), "F1: server_mismatch deletes nothing even with force");
            var sync = await f.Engine.FullSyncFromServerAsync(f.Client, true, default);
            check(sync.OrphansDeleted == 0 && orphans.All(File.Exists), "F1: FullSync with purge respects server_mismatch");
        }
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 5; i++) Alive(f, i);
            var orphans = new List<string>();
            for (var i = 11; i <= 15; i++) orphans.AddRange(Orphan(f, i));
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Refused != OrphanPlan.RefusedServerMismatch && plan.Files.Count == 5, "F1: exactly half missing is not a mismatch");
        }
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 2; i++) Alive(f, i);
            var orphans = new List<string>();
            for (var i = 11; i <= 17; i++) orphans.AddRange(Orphan(f, i));
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Refused != OrphanPlan.RefusedServerMismatch && plan.LibraryTorrents == 9, "F1: a library of fewer than 10 torrents is exempt from the mismatch rule");
        }

        // ---- threshold: more than 20 files
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 40; i++) Alive(f, i);
            var orphans = Orphan(f, 100, 21);
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Refused == null && plan.OverThreshold && plan.Files.Count == 21, "F1: 21 files are over the threshold");
            var (p2, d) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, orphans, false, default);
            check(p2.Refused == OrphanPlan.RefusedNeedsForce && d == 0 && orphans.All(File.Exists), "F1: over the threshold without force: needs_force, nothing deleted");
            var sync = await f.Engine.FullSyncFromServerAsync(f.Client, true, default);
            check(sync.OrphansDeleted == 0 && orphans.All(File.Exists), "F1: FullSync with purge never deletes over the threshold");
            var (p3, d3) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, orphans, true, default);
            check(p3.Refused == null && d3 == 21 && orphans.All(p => !File.Exists(p)), "F1: over the threshold with force deletes the approved files");
        }
        // ---- threshold: more than 10 % of the library
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 18; i++) Alive(f, i);
            Orphan(f, 100, 2); // 2 of 20 = exactly 10 %
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(!plan.OverThreshold && plan.Files.Count == 2, "F1: exactly 10 % is within the threshold");
            var sync = await f.Engine.FullSyncFromServerAsync(f.Client, true, default);
            check(sync.OrphansDeleted == 2, "F1: FullSync with purge deletes within the threshold");
        }
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 18; i++) Alive(f, i);
            var orphans = Orphan(f, 100, 3); // 3 of 21 > 10 %
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.OverThreshold && plan.Files.Count == 3, "F1: more than 10 % is over the threshold");
            var (p2, d) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, orphans, false, default);
            check(p2.Refused == "needs_force" && d == 0, "F1: over 10 % needs force");
            var sync = await f.Engine.FullSyncFromServerAsync(f.Client, true, default);
            check(sync.OrphansDeleted == 0 && orphans.All(File.Exists), "F1: FullSync with purge keeps files over 10 %");
        }
        check(StrmEngine.IsOverThreshold(20, 1000) == false && StrmEngine.IsOverThreshold(21, 1000) && StrmEngine.IsOverThreshold(0, 0) == false, "F1: IsOverThreshold boundaries");

        // ---- only approved, still orphaned files go
        using (var f = new SeriesFixture())
        {
            var alive = new List<string>();
            for (var i = 1; i <= 20; i++) alive.AddRange(Alive(f, i));
            var a = Orphan(f, 101); var b = Orphan(f, 102); var c = Orphan(f, 103);
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Files.Count == 3, "F1: three orphans are planned");
            // c returns to TorrServer between the dry run and the confirmation
            f.Server[H(103)] = ("back", new());
            var approved = new[] { a[0], c[0], alive[0], Path.Combine(f.SeriesDir, "elsewhere.strm") };
            var (p2, d) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, approved, false, default);
            check(d == 1 && !File.Exists(a[0]), "F1: the approved orphan is deleted");
            check(File.Exists(b[0]), "F1: an orphan outside the approved list stays");
            check(File.Exists(c[0]), "F1: a torrent that came back to TorrServer is not touched");
            check(File.Exists(alive[0]), "F1: an approved path of a live torrent is not touched");
        }

        // ---- grace period
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 12; i++) Alive(f, i);
            var fresh = Orphan(f, 100, 1, old: false);
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Files.Count == 0 && plan.OrphanTorrents == 1, "F1: a file younger than two minutes is not planned");
            var (_, d) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, fresh, true, default);
            check(d == 0 && File.Exists(fresh[0]), "F1: a file younger than two minutes is not deleted even if approved");
            File.SetLastWriteTimeUtc(fresh[0], DateTime.UtcNow.AddMinutes(-3));
            (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.Files.Count == 1, "F1: the same file is planned once it is older than two minutes");
        }
    }

    private static async Task NoGetAsync(Action<bool, string> check)
    {
        // ---- the new-episode check reads titles from the list: no "get" for an existing torrent
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 of 8 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 of 8 1080p UKR", 2, 1, 3);
            var before = f.Gets;
            var report = await f.Service.RunAsync(false, null, default);
            check(report.Added == 1 && f.Uploads == 1, "F3: the fixture adds the new torrent");
            check(f.Gets - before <= 1, "F3: the check sends at most one get (the added torrent)");
        }
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 of 8 1080p UKR", 2, 1, 2);
            await f.Have("C", "Show S03E01-02 of 8 1080p UKR", 3, 1, 2);
            f.Air(3, 2);
            var before = f.Gets;
            await f.Service.RunAsync(false, null, default);
            check(f.Gets == before, "F3: a check that adds nothing sends no get for the series' existing torrents");
        }
        // ---- the category backfill reads the list, not the torrent
        using (var f = new Fixture())
        {
            await f.Service.AddAsync(603, default);
            f.Gets = 0;
            await f.BackfillAsync("Movies");
            check(f.Gets == 0, "F3: the category backfill sends no get");
        }
    }
}
