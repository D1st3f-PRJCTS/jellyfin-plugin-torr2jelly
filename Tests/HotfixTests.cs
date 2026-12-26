using System.Reflection;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>Regression tests of the 1.2.4 hotfix.</summary>
public static partial class HotfixTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await OrphanGuardAsync(check);
        await BackendNameSyncAsync(check);
        await OrphanEndpointsAsync(check);
        await NoGetAsync(check);
        await SettingsPlanAsync(check);
        Secrets(check);
        await UserApiAsync(check);
        await ResolverAsync(check);
        GuardPersistence(check);
        await FetchFailedAsync(check);
    }

    // ---------------------------------------------------------------- 1.2.4.1: a failed .torrent download is not "no metadata"

    private static async Task FetchFailedAsync(Action<bool, string> check)
    {
        var torrent = Fixture.Single("Some.Movie.2020.mkv");
        var cfg = new PluginConfiguration();
        TorrentLinkResolver Make(ScriptedFactory fac) => new(NullLogger<TorrentLinkResolver>.Instance, fac, () => cfg);
        async Task<TorrentLinkResolution> Resolve(Func<Uri, HttpResponseMessage> respond)
            => await Make(new ScriptedFactory { Respond = respond }).ResolveAsync("http://tracker.test/dl/1.torrent");

        check(!(await Resolve(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(torrent) })).FetchFailed, "fetch: a .torrent is no failure");
        check(!(await Resolve(_ => new(HttpStatusCode.OK) { Content = new StringContent("<html>no torrent</html>") })).FetchFailed, "fetch: a 200 without a torrent is no failure (no metadata)");
        check(!(await Resolve(_ => Redirect("magnet:?xt=urn:btih:" + new string('d', 40)))).FetchFailed, "fetch: a redirect to a magnet is no failure");
        check((await Resolve(_ => new(HttpStatusCode.NotFound))).FetchFailed, "fetch: a 404 is a failure");
        check((await Resolve(_ => new(HttpStatusCode.ServiceUnavailable))).FetchFailed, "fetch: a 503 is a failure");
        check((await Resolve(_ => throw new HttpRequestException("connection refused"))).FetchFailed, "fetch: a network error is a failure");
        check((await Resolve(_ => Redirect("ftp://elsewhere.test/f"))).FetchFailed, "fetch: a redirect to another scheme is a failure");
        check((await Resolve(_ => new HttpResponseMessage(HttpStatusCode.Found))).FetchFailed, "fetch: a redirect without Location is a failure");
        check((await Resolve(u => Redirect("http://tracker.test/next" + u.AbsolutePath.Length))).FetchFailed, "fetch: too many redirects is a failure");
        var savedTimeout = TorrentLinkResolver.FetchTimeout;
        TorrentLinkResolver.FetchTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            check((await Resolve(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) })).FetchFailed, "fetch: a timeout is a failure");
        }
        finally
        {
            TorrentLinkResolver.FetchTimeout = savedTimeout;
        }

        // new episodes: a failed download is retried within the hour, not in six hours
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 of 8 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 of 8 1080p UKR", 2, 1, 3);
            f.DownloadFails = true;
            var report = await f.Service.RunAsync(false, null, default);
            var state = f.Service.Status().Single();
            check(report.Added == 0 && f.Uploads == 0 && state.NextCheckUtc == f.Now.AddHours(1), "new episodes: a failed .torrent download is retried in an hour");
            f.DownloadFails = false;
            f.Now = f.Now.AddHours(1);
            report = await f.Service.RunAsync(false, null, default);
            check(report.Added == 1, "new episodes: the retry adds the episode once the download works");
        }

        // discovery: a failed download is metadata_unavailable (retried), a body without a torrent is not
        using (var f = new Fixture())
        {
            f.DownloadFails = true;
            var r = await f.Service.AddAsync(603, default);
            check(r.Status != "stream" && r.Reason == "metadata_unavailable" && f.Uploads == 0, "discovery: a failed .torrent download ends as metadata_unavailable");
        }
        using (var f = new Fixture())
        {
            f.DownloadNotTorrent = true;
            var r = await f.Service.AddAsync(603, default);
            check(r.Status != "stream" && r.Reason != "metadata_unavailable" && f.Uploads == 0, "discovery: a body without a torrent is not a download failure");
        }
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
            await f.Engine.FullSyncFromServerAsync(f.Client, default);
            check(files.All(File.Exists), "F1: a plain sync never deletes on an empty list");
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
            try { await f.Engine.FullSyncFromServerAsync(f.Client, default); } catch (InvalidOperationException) { threw = true; }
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
            await f.Engine.FullSyncFromServerAsync(f.Client, default);
            check(orphans.All(File.Exists), "F1: a plain sync deletes nothing on a mismatched list");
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
            await f.Engine.FullSyncFromServerAsync(f.Client, default);
            check(orphans.All(File.Exists), "F1: a plain sync never deletes over the threshold");
            var (p3, d3) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, orphans, true, default);
            check(p3.Refused == null && d3 == 21 && orphans.All(p => !File.Exists(p)), "F1: over the threshold with force deletes the approved files");
        }
        // ---- threshold: more than 10 % of the library
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 18; i++) Alive(f, i);
            var within = Orphan(f, 100, 2); // 2 of 20 = exactly 10 %
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(!plan.OverThreshold && plan.Files.Count == 2, "F1: exactly 10 % is within the threshold");
            await f.Engine.FullSyncFromServerAsync(f.Client, default);
            check(within.All(File.Exists), "F1: a plain sync never deletes, even within the threshold");
            var (_, d2) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, within, false, default);
            check(d2 == 2 && within.All(p => !File.Exists(p)), "F1: within the threshold a confirmed purge needs no force");
        }
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 18; i++) Alive(f, i);
            var orphans = Orphan(f, 100, 3); // 3 of 21 > 10 %
            var (_, plan) = await f.Engine.SyncAndPlanOrphansAsync(f.Client, default);
            check(plan.OverThreshold && plan.Files.Count == 3, "F1: more than 10 % is over the threshold");
            var (p2, d) = await f.Engine.PurgeConfirmedOrphansAsync(f.Client, orphans, false, default);
            check(p2.Refused == "needs_force" && d == 0, "F1: over 10 % needs force");
            await f.Engine.FullSyncFromServerAsync(f.Client, default);
            check(orphans.All(File.Exists), "F1: a plain sync keeps files over 10 %");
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

    // ---------------------------------------------------------------- F11

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string Full(PluginConfiguration c, int? port = null)
    {
        var o = new JsonObject();
        foreach (var (k, v) in TorrServerSettingsPlan.Desired(c, port)) o[k] = TorrServerSettingsPlan.ToNode(v);
        return o.ToJsonString();
    }

    private sealed class SettingsServer : HttpMessageHandler, IHttpClientFactory
    {
        public JsonObject Current = new();
        public int Sets, Gets;
        public bool IgnoreSet, ThrowOnSet, FailGetAfterSet, TimeoutOnSet;
        public int StatusOnSet; // a non-2xx status answered to a set, nothing applied
        // Fields a set does not change (TorrServer does not keep them).
        public HashSet<string> IgnoreFields = new();
        public JsonObject? LastSet;
        private bool failNextGet;
        // Runs on the first "get" after a set: a change TorrServer makes on its own after its read-back.
        public Action<JsonObject>? AfterSet;
        private Action<JsonObject>? pendingAfterSet;
        public HttpClient CreateClient(string name) => new(this, false);
        private void ApplySet(JsonNode doc)
        {
            if (IgnoreSet) return;
            var next = (JsonObject)doc["sets"]!.DeepClone();
            foreach (var field in IgnoreFields)
            {
                if (Current.ContainsKey(field)) next[field] = Current[field]!.DeepClone(); else next.Remove(field);
            }

            Current = next;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "torrserver.test" || uri.AbsolutePath != "/settings") return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
            var doc = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var action = (string)doc["action"]!;
            if (action == "get")
            {
                Gets++;
                if (failNextGet) { failNextGet = false; return new(HttpStatusCode.ServiceUnavailable); }
                var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Current.ToJsonString(), Encoding.UTF8, "application/json") };
                pendingAfterSet?.Invoke(Current);
                pendingAfterSet = null;
                return answer;
            }
            Sets++;
            LastSet = (JsonObject)doc["sets"]!.DeepClone();
            if (ThrowOnSet) throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
            if (StatusOnSet != 0) return new((HttpStatusCode)StatusOnSet);
            failNextGet = FailGetAfterSet;
            if (TimeoutOnSet) { ApplySet(doc); throw new TaskCanceledException("timed out after the request was sent"); }
            ApplySet(doc);
            pendingAfterSet = AfterSet;
            return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private static async Task SettingsPlanAsync(Action<bool, string> check)
    {
        var c = new PluginConfiguration { CacheSizeMb = 2048, DiskCachePath = "" };
        check(c.DisableDht && c.DisablePex && c.UploadRateLimitKbps == 5120, "F11: defaults DisableDHT/DisablePEX true, UploadRateLimit 5120");
        var d = TorrServerSettingsPlan.Desired(c, null);
        object V(string k) => d.Single(p => p.Key == k).Value;
        check(Equals(V("CacheSize"), 2048L * 1024 * 1024), "F11: CacheSize is CacheSizeMb * 1024 * 1024");
        check(Equals(V("DisableDHT"), true) && Equals(V("DisablePEX"), true) && Equals(V("UploadRateLimit"), 5120L), "F11: DisableDHT, DisablePEX and UploadRateLimit are managed");
        check(!d.Any(p => p.Key == "TorrentsSavePath"), "F11: an empty DiskCachePath is not managed");
        c.DiskCachePath = "   ";
        check(!TorrServerSettingsPlan.Desired(c, null).Any(p => p.Key == "TorrentsSavePath"), "F11: a blank DiskCachePath is not managed");
        c.DiskCachePath = "/cache/t2j";
        check(TorrServerSettingsPlan.Desired(c, null).Any(p => p.Key == "TorrentsSavePath" && (string)p.Value == "/cache/t2j"), "F11: a set DiskCachePath is managed");
        c.DiskCachePath = "";
        check(!d.Any(p => p.Key == "PeersListenPort"), "F11: no port, no PeersListenPort");
        check(TorrServerSettingsPlan.Desired(c, 51413).Any(p => p.Key == "PeersListenPort" && Equals(p.Value, 51413L)), "F11: PeersListenPort when a port is given");

        // identical values (numbers parsed from JSON text) give no mismatch
        var json = Full(c);
        check(TorrServerSettingsPlan.Mismatched(Obj(json), d).Count == 0, "F11: identical values: nothing mismatched");
        var withExtra = Obj(json); withExtra["TorrentsSavePath"] = "/some/other/path"; withExtra["Unmanaged"] = 7;
        check(TorrServerSettingsPlan.Mismatched(withExtra, d).Count == 0, "F11: TorrServer's own save path and unmanaged fields cause no mismatch");
        var parsed = Obj("{\"UseDisk\":true,\"CacheSize\":2147483648,\"PreloadCache\":3,\"ReaderReadAHead\":95,\"TorrentDisconnectTimeout\":86400,\"RemoveCacheOnDrop\":false,\"DisableDHT\":true,\"DisablePEX\":true,\"UploadRateLimit\":5120}");
        check(TorrServerSettingsPlan.Mismatched(parsed, d).Count == 0, "F11: long values parsed from JSON text equal the desired ones");
        var floaty = Obj("{\"CacheSize\":2147483648.0}");
        check(TorrServerSettingsPlan.ValueEquals(floaty["CacheSize"], 2147483648L), "F11: a number written as 2147483648.0 equals the long");

        // a difference
        var diff = Obj(json); diff["CacheSize"] = 1L; diff["DisableDHT"] = false;
        var mm = TorrServerSettingsPlan.Mismatched(diff, d);
        check(mm.Count == 2 && mm.Contains("CacheSize") && mm.Contains("DisableDHT"), "F11: only the differing fields are reported");
        // a missing field differs
        var missing = Obj(json); missing.Remove("UploadRateLimit");
        check(TorrServerSettingsPlan.Mismatched(missing, d).SequenceEqual(new[] { "UploadRateLimit" }), "F11: Mismatched reports a field missing in the answer (the manager leaves such fields out first)");
        var oldServer = Obj(json); oldServer.Remove("DisableDHT"); oldServer.Remove("UploadRateLimit");
        var supported = TorrServerSettingsPlan.SupportedBy(oldServer, d, out var unsupportedFields);
        check(unsupportedFields.SequenceEqual(new[] { "DisableDHT", "UploadRateLimit" }) && supported.Count == d.Count - 2 && TorrServerSettingsPlan.Mismatched(oldServer, supported).Count == 0,
            "unsupported: fields missing from TorrServer's answer are left out and are no mismatch");
        var wrongType = Obj(json); wrongType["UseDisk"] = "true";
        check(TorrServerSettingsPlan.Mismatched(wrongType, d).Contains("UseDisk"), "F11: a value of another JSON type is a mismatch");
        // port
        var withPort = TorrServerSettingsPlan.Desired(c, 51413);
        check(TorrServerSettingsPlan.Mismatched(Obj(json), withPort).SequenceEqual(new[] { "PeersListenPort" }), "F11: a forwarded port the server lacks is a mismatch");
        check(TorrServerSettingsPlan.Mismatched(Obj(Full(c, 51413)), withPort).Count == 0, "F11: the forwarded port matches");
        check(TorrServerSettingsPlan.Fingerprint(d) != TorrServerSettingsPlan.Fingerprint(withPort), "F11: the fingerprint changes with the desired values");
        check(TorrServerSettingsPlan.Fingerprint(d) == TorrServerSettingsPlan.Fingerprint(TorrServerSettingsPlan.Desired(c, null)), "F11: the fingerprint is stable");
        c.UploadRateLimitKbps = -5;
        check(Equals(TorrServerSettingsPlan.Desired(c, null).Single(p => p.Key == "UploadRateLimit").Value, 0L), "F11: a negative upload limit becomes 0");

        // TorrServer's SetBTSets normalisation is mirrored, so a value it changes never looks like a difference
        var n = new PluginConfiguration { CacheSizeMb = 0, TorrentDisconnectTimeout = 0, ReaderReadAHeadPercent = 2, PreloadCachePercent = 150, DiskCachePath = "" };
        var nd = TorrServerSettingsPlan.Desired(n, null);
        object NV(string k) => nd.Single(p => p.Key == k).Value;
        check(Equals(NV("CacheSize"), 64L * 1024 * 1024) && Equals(NV("TorrentDisconnectTimeout"), 30L) && Equals(NV("ReaderReadAHead"), 5L) && Equals(NV("PreloadCache"), 100L),
            "F11: CacheSize 0, DisconnectTimeout 0, ReadAhead < 5 and Preload > 100 are desired as TorrServer stores them");
        n.ReaderReadAHeadPercent = 120;
        check(Equals(TorrServerSettingsPlan.Desired(n, null).Single(p => p.Key == "ReaderReadAHead").Value, 100L), "F11: ReadAhead above 100 is desired as 100");
        var noPath = Obj("{\"TorrentsSavePath\":\"\",\"UseDisk\":false}");
        check(!TorrServerSettingsPlan.Desired(n, null, noPath).Any(p => p.Key == "UseDisk"), "F11: UseDisk is not managed when neither the plugin nor TorrServer has a cache path");
        var hasPath = Obj("{\"TorrentsSavePath\":\"/srv/cache\",\"UseDisk\":false}");
        check(TorrServerSettingsPlan.Desired(n, null, hasPath).Any(p => p.Key == "UseDisk"), "F11: UseDisk is managed when TorrServer has its own cache path");
        n.DiskCachePath = "/cache/t2j";
        check(TorrServerSettingsPlan.Desired(n, null, noPath).Any(p => p.Key == "UseDisk"), "F11: UseDisk is managed together with a managed cache path");
        check(SettingsMerger.TryMerge(new PluginConfiguration(), Js("{\"ReaderReadAHeadPercent\":0,\"CacheSizeMb\":0,\"TorrentDisconnectTimeout\":0}"), out var norm, out _) &&
            norm.ReaderReadAHeadPercent == 5 && norm.CacheSizeMb == 1 && norm.TorrentDisconnectTimeout == 1,
            "F11: saved settings keep ReadAhead >= 5, CacheSizeMb >= 1 and TorrentDisconnectTimeout >= 1");

        // a port file the VPN script has just written: the cycle is skipped
        var portDir = Path.Combine(Path.GetTempPath(), "t2j-port-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(portDir);
        try
        {
            var portFile = Path.Combine(portDir, "forwarded_port");
            File.WriteAllText(portFile, "51413");
            var nowUtc = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(portFile, nowUtc.AddSeconds(-5));
            check(TorrServerDaemonManager.PortFileChangedWithin(Path.Combine(portDir, "missing") + ";" + portFile, TimeSpan.FromSeconds(30), nowUtc), "F11: a port file written 5 s ago counts as a fresh change");
            File.SetLastWriteTimeUtc(portFile, nowUtc.AddMinutes(-2));
            check(!TorrServerDaemonManager.PortFileChangedWithin(portFile, TimeSpan.FromSeconds(30), nowUtc), "F11: a port file written 2 min ago does not");
            check(!TorrServerDaemonManager.PortFileChangedWithin("", TimeSpan.FromSeconds(30), nowUtc) && !TorrServerDaemonManager.PortFileChangedWithin("relative/port", TimeSpan.FromSeconds(30), nowUtc),
                "F11: no or relative port files never skip a cycle");
            File.SetLastWriteTimeUtc(portFile, nowUtc.AddMinutes(5));
            check(!TorrServerDaemonManager.PortFileChangedWithin(portFile, TimeSpan.FromSeconds(30), nowUtc), "port file: a modification time in the future is not a fresh change");
            var serverHasPort = Obj("{\"PeersListenPort\":51413}");
            check(TorrServerDaemonManager.ShouldWaitForPortScript(true, 51414, serverHasPort), "port file: fresh and TorrServer lacks the port: wait for the VPN script");
            check(!TorrServerDaemonManager.ShouldWaitForPortScript(true, 51413, serverHasPort), "port file: fresh but TorrServer already has the port: no wait");
            check(!TorrServerDaemonManager.ShouldWaitForPortScript(false, 51414, serverHasPort), "port file: not fresh: no wait");
            check(!TorrServerDaemonManager.ShouldWaitForPortScript(true, null, serverHasPort), "port file: no readable port: no wait");
        }
        finally { try { Directory.Delete(portDir, true); } catch (IOException) { } }

        // ---- integration through the daemon manager
        var root = Path.Combine(Path.GetTempPath(), "t2j-settings-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data")); Directory.CreateDirectory(Path.Combine(root, "config"));
        try
        {
            var paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
            ((Proxy)(object)paths).Handler = (m, _) => m.Name.StartsWith("get_") ? m.Name switch {
                "get_DataPath" => Path.Combine(root, "data"), "get_ConfigurationDirectoryPath" or "get_PluginConfigurationsPath" => Path.Combine(root, "config"),
                _ => root } : null;
            var plugin = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, Proxy>());
            if (plugin.Configuration == null) typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .First(fi => fi.FieldType == typeof(PluginConfiguration)).SetValue(plugin, new PluginConfiguration());
            var cfg = plugin.Configuration!;
            cfg.ExternalTorrServerUrl = "http://torrserver.test"; cfg.ManageTorrServerSettings = true; cfg.CacheSizeMb = 2048; cfg.DiskCachePath = "";
            var server = new SettingsServer();
            var t0 = DateTime.UtcNow;
            var mgr = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, server, paths) { Clock = () => t0 };

            server.Current = Obj(Full(cfg)); server.Current["TorrentsSavePath"] = "/server/own/path";
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 0 && server.Gets >= 1, "F11: matching settings: no set is sent");
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 0, "F11: still no set on a repeated check");

            server.Current["CacheSize"] = 5L;
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 1 && TorrServerSettingsPlan.Mismatched(server.Current, TorrServerSettingsPlan.Desired(cfg, null)).Count == 0, "F11: a differing value sends exactly one set that is then taken");
            check((string?)server.Current["TorrentsSavePath"] == "/server/own/path", "F11: the set keeps TorrServer's own save path");
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 1, "F11: after a taken set nothing is sent again");

            // TorrServer ignores the set: it is not repeated (an hour later, so the change is not held back as a
            // change by hand right after the last set)
            t0 = t0.AddMinutes(61);
            server.IgnoreSet = true; server.Current["UploadRateLimit"] = 1L;
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 2, "F11: a changed value is set once more");
            await mgr.EnsureCacheSettingsSyncedAsync();
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 2, "F11: a set TorrServer did not keep is not re-sent every cycle");
            cfg.UploadRateLimitKbps = 1000;
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 3, "F11: a changed desired value retries after a stuck set");

            // a set that throws (connection reset, timeout) is not retried every cycle either
            server.IgnoreSet = false; server.ThrowOnSet = true; cfg.UploadRateLimitKbps = 2000;
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 4, "F11: a changed value sends a set, which throws");
            await mgr.EnsureCacheSettingsSyncedAsync();
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 4, "F11: a set that threw is not re-sent every cycle");
            server.ThrowOnSet = false; server.Current["UploadRateLimit"] = 2000L;
            await mgr.EnsureCacheSettingsSyncedAsync();
            server.Current["UploadRateLimit"] = 1L;
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 4, "F11: a change by hand within the hour of the last attempt waits");
            t0 = t0.AddMinutes(61);
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 5, "F11: once TorrServer reported the managed values, a later difference is applied again after the hour");

            // ---- 1.2.4.1: port-file skip only while TorrServer lacks the fresh port; a stuck state lasts an hour
            var portDir2 = Path.Combine(root, "port");
            Directory.CreateDirectory(portDir2);
            var portFile2 = Path.Combine(portDir2, "forwarded_port");
            var now2 = new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var server2 = new SettingsServer();
            var mgr2 = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, server2, paths) { Clock = () => now2 };
            cfg.ForwardedPortFilePath = portFile2; cfg.UploadRateLimitKbps = 5120;
            File.WriteAllText(portFile2, "51413");
            File.SetLastWriteTimeUtc(portFile2, now2.AddSeconds(-5));
            server2.Current = Obj(Full(cfg, 51413)); server2.Current["CacheSize"] = 5L; server2.Current["TorrentsSavePath"] = "/server/own/path";
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 1, "port file: a fresh file whose port TorrServer already has does not hold back a needed set");
            File.WriteAllText(portFile2, "51414");
            File.SetLastWriteTimeUtc(portFile2, now2.AddSeconds(-5));
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 1, "port file: a fresh new port TorrServer lacks: the cycle waits for the VPN script");
            File.SetLastWriteTimeUtc(portFile2, now2.AddSeconds(-40));
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 2 && TorrServerSettingsPlan.ValueEquals(server2.Current["PeersListenPort"], 51414L), "port file: once the file has settled, the plugin sets the port itself");
            File.SetLastWriteTimeUtc(portFile2, now2.AddMinutes(10));
            File.WriteAllText(portFile2, "51415");
            File.SetLastWriteTimeUtc(portFile2, now2.AddMinutes(10));
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 3, "port file: a modification time in the future does not block the cycle");
            await mgr2.EnsureCacheSettingsSyncedAsync(); // a cycle that finds no mismatch clears the state of the last set
            check(server2.Sets == 3, "stuck: a matching cycle sends nothing");

            // TorrServer changes a value on its own after a confirmed read-back (its background ".tsc" search): the
            // set is not sent again in the next cycle
            server2.AfterSet = c => c["TorrentsSavePath"] = "/elsewhere/.tsc";
            cfg.DiskCachePath = "/cache/t2j";
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 4, "stuck: a managed cache path is set");
            await mgr2.EnsureCacheSettingsSyncedAsync();
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 4, "stuck: a value TorrServer changes after a confirmed read-back does not reopen a set every cycle");
            server2.AfterSet = null; cfg.DiskCachePath = ""; server2.Current["TorrentsSavePath"] = "/server/own/path";
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 4, "stuck: back to an unmanaged path: no set");

            // a set that reached TorrServer but whose values it does not keep: not retried, not even after an hour
            // (the change below comes an hour after the last set, so it is no change by hand held back)
            now2 = now2.AddMinutes(61);
            server2.IgnoreSet = true; server2.Current["UploadRateLimit"] = 1L;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 5, "not kept: the set reaches TorrServer, which does not keep the value");
            now2 = now2.AddMinutes(30);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddMinutes(31);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddHours(5);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 5, "not kept: never sent again for the same values, not even hours later");
            cfg.UploadRateLimitKbps = 4000;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 6, "not kept: a change of the plugin's values tries once more");
            var restarted = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, server2, paths) { Clock = () => now2 };
            await restarted.EnsureCacheSettingsSyncedAsync();
            await restarted.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 7, "not kept: after a restart of Jellyfin it is tried once more");

            // a 2xx whose read-back gets no answer, and TorrServer still has all its previous values: not applied,
            // retried once an hour
            cfg.UploadRateLimitKbps = 4050; server2.FailGetAfterSet = true;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 8, "not applied: a set whose read-back gets no answer");
            server2.FailGetAfterSet = false;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddMinutes(30);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 8, "not applied: unchanged values after it are not retried within the hour");
            server2.IgnoreSet = false;
            now2 = now2.AddMinutes(31);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 9 && TorrServerSettingsPlan.ValueEquals(server2.Current["UploadRateLimit"], 4050L), "not applied: retried after an hour, and it gets through");
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 9, "not applied: nothing more after the value arrived");

            // a set that could not be sent (connection refused, before the request went out): tried once per hour
            server2.ThrowOnSet = true; cfg.UploadRateLimitKbps = 4100;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 10, "not sent: the connection is refused");
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddMinutes(30);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 10, "not sent: no retry within the hour");
            now2 = now2.AddMinutes(31);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 11, "not sent: one retry after an hour");
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 11, "not sent: and then again not before the next hour");
            server2.ThrowOnSet = false;
            now2 = now2.AddMinutes(61);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 12 && TorrServerSettingsPlan.ValueEquals(server2.Current["UploadRateLimit"], 4100L), "not sent: the hourly retry gets through once TorrServer is reachable");

            // 4xx: refused, nothing applied: retried once an hour, never marked "not kept"
            server2.StatusOnSet = 400; cfg.UploadRateLimitKbps = 4150;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 13, "not applied: a 400 is not retried within the hour");
            server2.StatusOnSet = 0;
            now2 = now2.AddMinutes(61);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 14 && TorrServerSettingsPlan.ValueEquals(server2.Current["UploadRateLimit"], 4150L), "not applied: after a 400 the value is retried after an hour and gets through");

            // 5xx / 502 from a proxy, TorrServer did not apply anything: the next cycle sees the old values: not applied
            server2.StatusOnSet = 502; cfg.UploadRateLimitKbps = 4200;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 15, "not applied: a 502");
            server2.StatusOnSet = 0;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 15, "not applied: no retry right after the 502");
            now2 = now2.AddMinutes(61);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 16 && TorrServerSettingsPlan.ValueEquals(server2.Current["UploadRateLimit"], 4200L), "not applied: a 502 that applied nothing is retried after an hour");

            // a timeout after the request went out
            server2.TimeoutOnSet = true; cfg.UploadRateLimitKbps = 4300;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            server2.TimeoutOnSet = false;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddHours(2);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 17 && TorrServerSettingsPlan.ValueEquals(server2.Current["UploadRateLimit"], 4300L), "sent: a timeout after TorrServer applied the set: nothing more is sent");
            // every answer is cut by a timeout and TorrServer shows its old values: one retry, then "not kept"
            server2.IgnoreSet = true; server2.TimeoutOnSet = true; cfg.UploadRateLimitKbps = 4400;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 18, "uncertain: a timeout and TorrServer kept its old values: no retry within the hour");
            now2 = now2.AddMinutes(61);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 19, "uncertain: one retry after an hour, which times out again");
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddMinutes(61);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddHours(5);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 19, "uncertain: after the second uncertain attempt that changed nothing the value counts as not kept: no more sets");
            server2.TimeoutOnSet = false; server2.IgnoreSet = false; cfg.UploadRateLimitKbps = 4450;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 20 && TorrServerSettingsPlan.ValueEquals(server2.Current["UploadRateLimit"], 4450L), "uncertain: a new value is tried again and gets through");

            // the same with a 502 every time
            server2.IgnoreSet = true; server2.StatusOnSet = 502; cfg.UploadRateLimitKbps = 4500;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddMinutes(61);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            await mgr2.EnsureCacheSettingsSyncedAsync();
            now2 = now2.AddHours(3);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 22, "uncertain: a 502 every time also stops after the second attempt");
            server2.StatusOnSet = 0; server2.IgnoreSet = false;

            // a 4xx every time keeps its hourly retry (TorrServer refused, nothing was dropped)
            server2.StatusOnSet = 400; cfg.UploadRateLimitKbps = 4600;
            await mgr2.EnsureCacheSettingsSyncedAsync();
            for (var i = 0; i < 3; i++)
            {
                now2 = now2.AddMinutes(61);
                await mgr2.EnsureCacheSettingsSyncedAsync();
                await mgr2.EnsureCacheSettingsSyncedAsync();
            }

            check(server2.Sets == 26, "refused: a 400 every time is still retried once an hour");
            server2.StatusOnSet = 0;
            now2 = now2.AddMinutes(61);
            await mgr2.EnsureCacheSettingsSyncedAsync();
            check(server2.Sets == 27 && TorrServerSettingsPlan.ValueEquals(server2.Current["UploadRateLimit"], 4600L), "refused: and gets through once TorrServer accepts it");

            check(TorrServerDaemonManager.IsNotSent(new HttpRequestException(HttpRequestError.ConnectionError, "refused")) &&
                  TorrServerDaemonManager.IsNotSent(new HttpRequestException(HttpRequestError.NameResolutionError, "no such host")),
                "not sent: a refused connection or an unknown host is a failure before sending");
            check(!TorrServerDaemonManager.IsNotSent(new HttpRequestException("reset")) && !TorrServerDaemonManager.IsNotSent(new TaskCanceledException()) &&
                  !TorrServerDaemonManager.IsNotSent(new HttpRequestException(HttpRequestError.ResponseEnded, "ended")),
                "not sent: a reset, a timeout or a cut answer may have reached TorrServer");
            cfg.ForwardedPortFilePath = "";

            // ---- 1.2.4.2: a value TorrServer does not keep is remembered per field: a flickering port file or a new
            // port does not resend it
            var portDir4 = Path.Combine(root, "port4");
            Directory.CreateDirectory(portDir4);
            var portFile4 = Path.Combine(portDir4, "forwarded_port");
            var now4 = new DateTime(2030, 2, 1, 12, 0, 0, DateTimeKind.Utc);
            var server4 = new SettingsServer { IgnoreFields = new() { "DisableDHT" } };
            var mgr4 = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, server4, paths) { Clock = () => now4 };
            cfg.ForwardedPortFilePath = portFile4; cfg.DisableDht = true; cfg.UploadRateLimitKbps = 5120;
            File.WriteAllText(portFile4, "51413");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            server4.Current = Obj(Full(cfg, 51413)); server4.Current["TorrentsSavePath"] = "/server/own/path"; server4.Current["DisableDHT"] = false;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 1 && Equals((bool?)server4.Current["DisableDHT"], false), "per field: DisableDHT is set once and TorrServer does not keep it");
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 1, "per field: not sent again");
            File.WriteAllText(portFile4, ""); // the VPN script truncates the file with '>' before writing it
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            File.WriteAllText(portFile4, "51413");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 1, "per field: a port file that is empty for a moment does not resend the value TorrServer does not keep");
            server4.Current["PeersListenPort"] = 51414L; // the VPN script set a new port itself
            File.WriteAllText(portFile4, "51414");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 1, "per field: a new port the VPN script already set causes no set");
            File.WriteAllText(portFile4, "51415");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 2 && TorrServerSettingsPlan.ValueEquals(server4.Current["PeersListenPort"], 51415L), "per field: a port only the plugin knows is set");
            var lastSet = server4.LastSet!;
            check(Equals((bool?)lastSet["DisableDHT"], false), "per field: that set leaves TorrServer's own DisableDHT as it is");
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 2, "per field: and nothing more");
            cfg.DisableDht = false;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 2, "per field: wanting TorrServer's own value is no difference");
            cfg.DisableDht = true;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 3, "per field: wanting the value again after another value tries once more");
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 3, "per field: and stops again");

            // TorrServer itself shows the value (set by hand there): it is no longer "not kept", so a later change by
            // hand is corrected again
            server4.Current["DisableDHT"] = true;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 3, "per field: TorrServer showing the wanted value is no difference");
            server4.IgnoreFields.Clear();
            now4 = now4.AddMinutes(61); // past the hour of the last set
            server4.Current["DisableDHT"] = false;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 4 && Equals((bool?)server4.Current["DisableDHT"], true), "per field: a later change by hand is corrected again");

            // a "not kept" port survives a moment in which the port file cannot be read
            server4.IgnoreFields = new() { "PeersListenPort" };
            File.WriteAllText(portFile4, "51420");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 5, "per field: a port TorrServer does not keep is set once");
            File.WriteAllText(portFile4, "");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            File.WriteAllText(portFile4, "51420");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 5, "per field: an unreadable port file for a moment does not forget the port TorrServer does not keep");
            File.WriteAllText(portFile4, "51421");
            File.SetLastWriteTimeUtc(portFile4, now4.AddMinutes(-5));
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 6, "per field: another port is tried");
            server4.IgnoreFields.Clear();
            server4.Current["PeersListenPort"] = 51421L;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 6, "per field: and nothing once TorrServer has it");

            // only TorrentsSavePath changes on its own after a set: another field changed after a confirmed set is a
            // change by hand, corrected at most once an hour
            cfg.UploadRateLimitKbps = 6000;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 7 && TorrServerSettingsPlan.ValueEquals(server4.Current["UploadRateLimit"], 6000L), "by hand: the upload limit is set and confirmed");
            server4.Current["UploadRateLimit"] = 1L; // changed by hand before the next cycle
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 7, "by hand: a change right after the set is not corrected within the hour");
            now4 = now4.AddMinutes(61);
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 8 && TorrServerSettingsPlan.ValueEquals(server4.Current["UploadRateLimit"], 6000L), "by hand: it is not taken for \"not kept\" and is corrected after an hour");
            await mgr4.EnsureCacheSettingsSyncedAsync(); // a cycle without differences
            server4.Current["UploadRateLimit"] = 2L;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 8, "by hand: a later change within the hour of the last set waits");
            now4 = now4.AddMinutes(61);
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 9 && TorrServerSettingsPlan.ValueEquals(server4.Current["UploadRateLimit"], 6000L), "by hand: and is corrected after the hour");
            await mgr4.EnsureCacheSettingsSyncedAsync();
            now4 = now4.AddMinutes(61);
            await mgr4.EnsureCacheSettingsSyncedAsync();
            server4.Current["UploadRateLimit"] = 3L;
            await mgr4.EnsureCacheSettingsSyncedAsync();
            check(server4.Sets == 10, "by hand: a change long after the last set is corrected at once");
            cfg.ForwardedPortFilePath = "";

            // an older TorrServer without DisableDHT / UploadRateLimit: those are not managed and cause no set
            var server3 = new SettingsServer();
            var mgr3 = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, server3, paths) { Clock = () => now2 };
            server3.Current = Obj(Full(cfg)); server3.Current.Remove("DisableDHT"); server3.Current.Remove("UploadRateLimit");
            await mgr3.EnsureCacheSettingsSyncedAsync();
            await mgr3.EnsureCacheSettingsSyncedAsync();
            check(server3.Sets == 0, "unsupported: settings TorrServer does not have never trigger a set");
            server3.Current["CacheSize"] = 5L;
            await mgr3.EnsureCacheSettingsSyncedAsync();
            check(server3.Sets == 1 && !server3.Current.ContainsKey("DisableDHT") && !server3.Current.ContainsKey("UploadRateLimit"),
                "unsupported: a needed set leaves the unsupported fields out");
            await mgr3.EnsureCacheSettingsSyncedAsync();
            check(server3.Sets == 1, "unsupported: and nothing is sent afterwards");

            cfg.ManageTorrServerSettings = false; cfg.CacheSizeMb = 1;
            var before = server.Gets;
            await mgr.EnsureCacheSettingsSyncedAsync();
            check(server.Sets == 5 && server.Gets == before, "F11: nothing is read or set while management is off");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // ---------------------------------------------------------------- F9

    private static JsonElement Js(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static void Secrets(Action<bool, string> check)
    {
        var stored = new PluginConfiguration { ProwlarrApiKey = "prow-secret", TorznabApiKey = "", TmdbApiKey = "tmdb-secret" };
        var view = SettingsMerger.ToPublicView(stored);
        check((string?)view["ProwlarrApiKey"] == "" && (string?)view["TorznabApiKey"] == "" && (string?)view["TmdbApiKey"] == "", "F9: the public view blanks every secret");
        check((bool)view["HasProwlarrApiKey"]! && !(bool)view["HasTorznabApiKey"]! && (bool)view["HasTmdbApiKey"]!, "F9: Has* flags tell which secrets are stored");
        check(!view.ToJsonString().Contains("prow-secret") && !view.ToJsonString().Contains("tmdb-secret"), "F9: no secret value appears anywhere in the public view");
        check(stored.ProwlarrApiKey == "prow-secret", "F9: the public view does not modify the stored configuration");
        var blankSpaces = new PluginConfiguration { TmdbApiKey = "   " };
        check(!(bool)SettingsMerger.ToPublicView(blankSpaces)["HasTmdbApiKey"]!, "F9: a whitespace key counts as not stored");

        bool Merge(string json, out PluginConfiguration m)
        {
            var ok = SettingsMerger.TryMerge(stored, Js(json), out m, out var err);
            return ok;
        }
        check(Merge("{\"ProwlarrApiKey\":\"\",\"TmdbApiKey\":\"\",\"CacheSizeMb\":4096}", out var m1) && m1.ProwlarrApiKey == "prow-secret" && m1.TmdbApiKey == "tmdb-secret" && m1.CacheSizeMb == 4096, "F9: an empty secret keeps the stored one");
        check(Merge("{\"CacheSizeMb\":4096}", out var m2) && m2.ProwlarrApiKey == "prow-secret" && m2.TmdbApiKey == "tmdb-secret", "F9: an absent secret keeps the stored one");
        check(Merge("{\"ProwlarrApiKey\":\"   \"}", out var m3) && m3.ProwlarrApiKey == "prow-secret", "F9: a whitespace secret keeps the stored one");
        check(Merge("{\"ProwlarrApiKey\":null}", out var m4) && m4.ProwlarrApiKey == "prow-secret", "F9: a null secret keeps the stored one");
        check(Merge("{\"ProwlarrApiKey\":\"new-key\"}", out var m5) && m5.ProwlarrApiKey == "new-key" && m5.TmdbApiKey == "tmdb-secret", "F9: a non-empty secret replaces the stored one");
        check(Merge("{\"ClearTmdbApiKey\":true}", out var m6) && m6.TmdbApiKey == "" && m6.ProwlarrApiKey == "prow-secret", "F9: ClearTmdbApiKey clears only that key");
        check(Merge("{\"ClearTmdbApiKey\":false}", out var m7) && m7.TmdbApiKey == "tmdb-secret", "F9: ClearTmdbApiKey=false keeps the key");
        check(Merge("{\"TmdbApiKey\":\"fresh\",\"ClearTmdbApiKey\":true}", out var m8) && m8.TmdbApiKey == "fresh", "F9: a new value wins over Clear in the same payload");
        check(Merge("{\"ClearProwlarrApiKey\":true,\"ClearTorznabApiKey\":true}", out var m9) && m9.ProwlarrApiKey == "" && m9.TorznabApiKey == "" && m9.TmdbApiKey == "tmdb-secret", "F9: several Clear flags in one payload");
        check(Merge("{\"HasProwlarrApiKey\":false,\"HasTmdbApiKey\":false,\"ProwlarrApiKey\":\"\"}", out var m10) && m10.ProwlarrApiKey == "prow-secret" && m10.TmdbApiKey == "tmdb-secret", "F9: Has* fields in the payload are ignored");
        check(Merge("{\"prowlarrapikey\":\"lower\"}", out var m11) && m11.ProwlarrApiKey == "lower", "F9: secret names are matched case-insensitively");
        check(stored.ProwlarrApiKey == "prow-secret" && stored.TmdbApiKey == "tmdb-secret", "F9: a merge never modifies the stored configuration");
        // round trip: what GET returns, sent back as is
        var roundTrip = view.ToJsonString();
        check(SettingsMerger.TryMerge(stored, Js(roundTrip), out var rt, out _) && rt.ProwlarrApiKey == "prow-secret" && rt.TmdbApiKey == "tmdb-secret", "F9: the page can send the public view back without losing a key");

        // ---- ProwlarrLinks
        const string baseUrl = "http://prowlarr.local:9696";
        string R(string url) => ProwlarrLinks.RestoreApiKey(url, baseUrl, "k3y");
        check(R(baseUrl + "/1/download?link=abc&file=x") == baseUrl + "/1/download?link=abc&file=x&apikey=k3y", "F9: the key is added to /1/download?...");
        check(R(baseUrl + "/prowlarr/2/download") == baseUrl + "/prowlarr/2/download?apikey=k3y", "F9: the key is added to /prowlarr/2/download");
        check(R(baseUrl + "/api/v1/indexer/3/download?link=a") == baseUrl + "/api/v1/indexer/3/download?link=a&apikey=k3y", "F9: the key is added to /api/v1/indexer/3/download");
        check(R(baseUrl + "/dl/someindexer/?path=abc&file=f") == baseUrl + "/dl/someindexer/?path=abc&file=f&jackett_apikey=k3y", "F9: Jackett /dl/ gets jackett_apikey");
        foreach (var path in new[] { "/api/v1/system/status", "/api/v1/indexer", "/1/api", "/api/v1/indexer/3", "/1/download/extra", "/x/download" })
            check(R(baseUrl + path) == baseUrl + path, "F9: no key for " + path);
        check(R("http://evil.example:9696/1/download?link=a") == "http://evil.example:9696/1/download?link=a", "F9: no key for a foreign host");
        check(R("http://prowlarr.local:9697/1/download") == "http://prowlarr.local:9697/1/download", "F9: no key for another port");
        check(R("https://prowlarr.local:9696/1/download") == "https://prowlarr.local:9696/1/download", "F9: no key for another scheme");
        check(R(baseUrl + "/1/download/../../api/v1/system/status") == baseUrl + "/1/download/../../api/v1/system/status", "F9: no key for a path with .. that leaves the download link");
        check(R(baseUrl + "/1/download/%2e%2e/%2e%2e/api/v1/system/status") == baseUrl + "/1/download/%2e%2e/%2e%2e/api/v1/system/status", "F9: no key for an encoded .. that leaves the download link");
        check(R(baseUrl + "/1/download?apikey=own") == baseUrl + "/1/download?apikey=own", "F9: an existing key is not duplicated");
        check(R("magnet:?xt=urn:btih:abc") == "magnet:?xt=urn:btih:abc", "F9: magnet links are untouched");
        check(ProwlarrLinks.RestoreApiKey(baseUrl + "/1/download", baseUrl, "") == baseUrl + "/1/download" && ProwlarrLinks.RestoreApiKey(baseUrl + "/1/download", "", "k") == baseUrl + "/1/download", "F9: no key configured, nothing is added");
        check(R(baseUrl + "/1/download?link=a#frag") == baseUrl + "/1/download?link=a&apikey=k3y#frag", "F9: the key goes before the fragment");
        check(ProwlarrLinks.RestoreApiKey(baseUrl + "/1/download", baseUrl, "a b&c") == baseUrl + "/1/download?apikey=a%20b%26c", "F9: the key is escaped");
        check(ProwlarrLinks.IsDownloadPath("/1/download") && ProwlarrLinks.IsDownloadPath("/a/b/12/download") && ProwlarrLinks.IsDownloadPath("/api/v1/indexer/3/download") && ProwlarrLinks.IsDownloadPath("/dl/x/") && ProwlarrLinks.IsDownloadPath("/jackett/dl/x/y"), "F9: IsDownloadPath accepts download links");
        check(!ProwlarrLinks.IsDownloadPath("/api/v1/system/status") && !ProwlarrLinks.IsDownloadPath("/api/v1/indexer") && !ProwlarrLinks.IsDownloadPath("/1/api") && !ProwlarrLinks.IsDownloadPath("/dl") && !ProwlarrLinks.IsDownloadPath("/1/../download") && !ProwlarrLinks.IsDownloadPath("/x/download") && !ProwlarrLinks.IsDownloadPath("") && !ProwlarrLinks.IsDownloadPath(null), "F9: IsDownloadPath rejects other paths");
    }

    // ---------------------------------------------------------------- F7 / S7

    private static Torr2JellyUserApiController UserController(Fixture f, bool admin)
    {
        var c = new Torr2JellyUserApiController(NullLogger<Torr2JellyUserApiController>.Instance, f.Client, f.Engine, f.Search,
            DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>(), new TorrentLinkResolver(NullLogger<TorrentLinkResolver>.Instance, f));
        var identity = new ClaimsIdentity(admin ? new[] { new Claim(ClaimTypes.Role, "Administrator"), new Claim(ClaimTypes.Name, "admin") } : new[] { new Claim(ClaimTypes.Name, "bob") }, "test", ClaimTypes.Name, ClaimTypes.Role);
        c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
        return c;
    }

    private static int Status(IActionResult r) => r switch { ObjectResult o => o.StatusCode ?? 200, StatusCodeResult s => s.StatusCode, _ => -1 };

    private static async Task UserApiAsync(Action<bool, string> check)
    {
        using var f = new Fixture();
        var cfg = Plugin.Instance!.Configuration;
        check(!cfg.AllowNonAdminSearch && !cfg.AllowNonAdminAdd, "F7: non-admin search and add are off by default");

        var admin = UserController(f, true);
        var user = UserController(f, false);

        T Caps<T>(Torr2JellyUserApiController c, string name)
        {
            var ok = (OkObjectResult)c.GetCapabilities();
            return (T)ok.Value!.GetType().GetProperty(name)!.GetValue(ok.Value)!;
        }
        check(Caps<bool>(admin, "IsAdmin") && Caps<bool>(admin, "CanSearch") && Caps<bool>(admin, "CanAdd"), "F7: capabilities of an administrator");
        check(!Caps<bool>(user, "IsAdmin") && !Caps<bool>(user, "CanSearch") && !Caps<bool>(user, "CanAdd"), "F7: capabilities of a user by default");

        var add = new AddTorrentRequestDto { Link = "magnet:?xt=urn:btih:" + new string('a', 40) };
        var uploads = f.Uploads;
        check(Status((await user.Search("matrix", null, null, null, default)).Result!) == 403, "F7: Search is 403 for a user by default");
        check(Status((await user.AddTorrent(add, default)).Result!) == 403, "F7: AddTorrent is 403 for a user by default");
        check(f.Uploads == uploads && f.Searches.Count == 0, "F7: nothing was searched or added for a refused user");

        check(Status((await admin.Search("matrix", null, null, null, default)).Result!) == 200, "F7: Search is allowed for an administrator");
        check(Status((await admin.AddTorrent(add, default)).Result!) != 403, "F7: AddTorrent is not 403 for an administrator");

        cfg.AllowNonAdminSearch = true;
        check(Caps<bool>(user, "CanSearch") && !Caps<bool>(user, "CanAdd"), "F7: capabilities with only search allowed");
        check(Status((await user.AddTorrent(add, default)).Result!) == 403, "F7: AddTorrent stays 403 when only search is allowed");
        var found = (await user.Search("The Quiver", null, null, null, default)).Result as OkObjectResult;
        var list = found?.Value as List<TorrentSearchResult>;
        check(list != null && list.Count > 0, "F7: a user may search when allowed");
        if (list != null)
        {
            check(list.All(r => !r.DownloadUrl.Contains("indexer.test") && !r.MagnetUrl.Contains("magnet:") && !r.DownloadUrl.Contains("apikey")), "S7: a user's results carry no raw links");
            check(list.All(r => r.DownloadUrl.StartsWith("t2j-result:")), "S7: a user's download links are opaque");
        }
        var adminList = ((await admin.Search("The Quiver", null, null, null, default)).Result as OkObjectResult)?.Value as List<TorrentSearchResult>;
        check(adminList != null && adminList.Any(r => r.DownloadUrl.Contains("indexer.test")), "S7: an administrator still gets the real links");

        cfg.AllowNonAdminSearch = false; cfg.AllowNonAdminAdd = true;
        check(!Caps<bool>(user, "CanSearch") && Caps<bool>(user, "CanAdd"), "F7: capabilities with only add allowed");
        check(Status((await user.Search("matrix", null, null, null, default)).Result!) == 403, "F7: Search stays 403 when only add is allowed");
        check(Status((await user.AddTorrent(add, default)).Result!) != 403, "F7: a user may add when allowed");
        cfg.AllowNonAdminAdd = false;

        // ---- UserResultLinks
        var original = new TorrentSearchResult { Id = "tracker:42", Title = "T", DownloadUrl = "http://tracker.test/dl?passkey=SECRET", MagnetUrl = "magnet:?xt=urn:btih:" + new string('b', 40) + "&tr=http://t/announce?passkey=SECRET" };
        var red = UserResultLinks.Redact(original);
        check(original.DownloadUrl == "http://tracker.test/dl?passkey=SECRET" && original.Id == "tracker:42" && original.MagnetUrl.StartsWith("magnet:"), "S7: Redact does not change the original");
        check(!ReferenceEquals(red, original) && red.Title == "T", "S7: Redact returns a copy that keeps the other fields");
        check(red.DownloadUrl.StartsWith("t2j-result:") && red.MagnetUrl.StartsWith("t2j-result:") && red.DownloadUrl != red.MagnetUrl, "S7: both links become distinct opaque ids");
        check(!red.Id.Contains("42") && !red.Id.Contains("tracker") && red.Id.Length > 10, "S7: the result id is hashed");
        check(!JsonSerializer.Serialize(red).Contains("SECRET"), "S7: the redacted result serializes without the passkey");
        check(UserResultLinks.Resolve(red.DownloadUrl) == original.DownloadUrl && UserResultLinks.Resolve(red.MagnetUrl) == original.MagnetUrl, "S7: Resolve returns the original links");
        check(UserResultLinks.Resolve("t2j-result:0000") == null && UserResultLinks.Resolve("http://x") == null && UserResultLinks.Resolve(null) == null, "S7: an unknown token or a plain link resolves to null");
        check(UserResultLinks.IsOpaque(red.DownloadUrl) && !UserResultLinks.IsOpaque("magnet:?x"), "S7: IsOpaque");
        var empty = UserResultLinks.Redact(new TorrentSearchResult { Id = "", DownloadUrl = "", MagnetUrl = "" });
        check(empty.DownloadUrl == "" && empty.MagnetUrl == "" && empty.Id == "", "S7: empty links stay empty");
        // a full store drops its oldest links, never the ones just handed out
        TorrentSearchResult last = red;
        for (var i = 0; i < UserResultLinks.MaxEntries + 10; i++)
        {
            last = UserResultLinks.Redact(new TorrentSearchResult { Id = "x" + i, DownloadUrl = "http://tracker.test/dl/" + i, MagnetUrl = "" });
        }
        var recent = UserResultLinks.Redact(new TorrentSearchResult { Id = "recent", DownloadUrl = "http://tracker.test/recent", MagnetUrl = "" });
        check(UserResultLinks.Resolve(recent.DownloadUrl) == "http://tracker.test/recent" && UserResultLinks.Resolve(last.DownloadUrl) != null,
            "S7: when the store is full the newest links still resolve");
        check(UserResultLinks.Resolve(red.DownloadUrl) == null, "S7: when the store is full the oldest links are dropped");
        // add through an opaque id
        var opaque = new AddTorrentRequestDto { Link = UserResultLinks.Prefix + "ffff" };
        cfg.AllowNonAdminAdd = true;
        var expired = await user.AddTorrent(opaque, default);
        check(Status(expired.Result!) == 400, "S7: an unknown opaque id is a 400, not a fetch");
        var foreign = await user.AddTorrent(new AddTorrentRequestDto { Link = "http://evil.example/x.torrent" }, default);
        check(Status(foreign.Result!) == 400, "S7: a user may not hand the server a link of a foreign host");
        cfg.AllowNonAdminAdd = false;
    }

    // ---------------------------------------------------------------- S1

    private sealed class ScriptedFactory : HttpMessageHandler, IHttpClientFactory
    {
        public List<Uri> Requests = new();
        public Func<Uri, HttpResponseMessage> Respond = _ => new(HttpStatusCode.NotFound);
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(Respond(request.RequestUri!));
        }
    }

    // A body that never delivers a byte: the server sent its headers and then hung.
    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Thread.Sleep(Timeout.Infinite); return 0; }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Found);
        r.Headers.TryAddWithoutValidation("Location", location);
        return r;
    }

    private static async Task ResolverAsync(Action<bool, string> check)
    {
        var torrent = Fixture.Single("Some.Movie.2020.mkv");
        var cfg = new PluginConfiguration();
        TorrentLinkResolver Make(ScriptedFactory fac) => new(NullLogger<TorrentLinkResolver>.Instance, fac, () => cfg);
        HttpResponseMessage Ok(byte[] b) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) };

        var fac = new ScriptedFactory { Respond = _ => Ok(torrent) };
        var res = await Make(fac).ResolveAsync("http://tracker.test/dl/1.torrent");
        check(res.Success && fac.Requests.Count == 1 && res.TorrentFile != null && res.TorrentFile.SequenceEqual(torrent), "S1: a 200 with a valid .torrent: one GET, the file is returned");
        check(res.Link == "http://tracker.test/dl/1.torrent", "S1: the link stays the http link next to the file");

        fac = new ScriptedFactory { Respond = _ => Ok(Encoding.UTF8.GetBytes("<html>login</html>")) };
        res = await Make(fac).ResolveAsync("http://tracker.test/dl/1.torrent");
        check(res.Success && res.TorrentFile == null && fac.Requests.Count == 1 && res.Link == "http://tracker.test/dl/1.torrent", "S1: a 200 that is no torrent: one GET, the link is left to TorrServer");

        fac = new ScriptedFactory { Respond = _ => new(HttpStatusCode.NotFound) };
        res = await Make(fac).ResolveAsync("http://tracker.test/dl/1.torrent");
        check(res.Success && res.TorrentFile == null && fac.Requests.Count == 1, "S1: a 404: one GET, no file");

        var hash = new string('c', 40);
        fac = new ScriptedFactory { Respond = _ => Redirect("magnet:?xt=urn:btih:" + hash + "&dn=x") };
        res = await Make(fac).ResolveAsync("http://tracker.test/dl/2");
        check(res.Success && fac.Requests.Count == 1 && res.Link.StartsWith("magnet:?xt=urn:btih:" + hash) && res.TorrentFile == null, "S1: a 302 to a magnet returns the magnet after one GET");

        fac = new ScriptedFactory { Respond = u => u.AbsolutePath == "/a" ? Redirect("http://cdn.test/b") : Ok(torrent) };
        res = await Make(fac).ResolveAsync("http://tracker.test/a");
        check(fac.Requests.Count == 2 && fac.Requests[1].Host == "cdn.test" && res.TorrentFile != null, "S1: a 302 to http is followed");

        fac = new ScriptedFactory { Respond = u => u.AbsolutePath.StartsWith("/r") && u.AbsolutePath.Length < 5 ? Redirect("/r" + u.AbsolutePath) : Ok(torrent) };
        res = await Make(fac).ResolveAsync("http://tracker.test/r");
        check(fac.Requests.Count == 3 && res.TorrentFile != null, "S1: relative redirects are followed");

        // exactly three redirects, then the file
        int n = 0;
        fac = new ScriptedFactory { Respond = _ => ++n <= 3 ? Redirect("http://tracker.test/hop" + n) : Ok(torrent) };
        res = await Make(fac).ResolveAsync("http://tracker.test/start");
        check(fac.Requests.Count == 4 && res.TorrentFile != null, "S1: three redirects are followed to the file");
        n = 0;
        fac = new ScriptedFactory { Respond = _ => ++n <= 4 ? Redirect("http://tracker.test/hop" + n) : Ok(torrent) };
        res = await Make(fac).ResolveAsync("http://tracker.test/start");
        check(fac.Requests.Count == 4 && res.TorrentFile == null && res.Success, "S1: a fourth redirect is not followed (4 GETs at most)");
        fac = new ScriptedFactory { Respond = _ => Redirect("ftp://tracker.test/x") };
        res = await Make(fac).ResolveAsync("http://tracker.test/start");
        check(fac.Requests.Count == 1 && res.TorrentFile == null, "S1: a redirect to a non-http scheme is not followed");

        fac = new ScriptedFactory();
        await Make(fac).ResolveAsync("magnet:?xt=urn:btih:" + hash);
        await Make(fac).ResolveAsync(hash);
        check(fac.Requests.Count == 0, "S1: magnets and hashes are not fetched");

        cfg.EnableProwlarr = true; cfg.ProwlarrUrl = "http://indexer.test"; cfg.ProwlarrApiKey = "k3y";
        fac = new ScriptedFactory { Respond = _ => Ok(torrent) };
        await Make(fac).ResolveAsync("http://indexer.test/1/download?link=abc");
        check(fac.Requests.Count == 1 && fac.Requests[0].Query.Contains("apikey=k3y"), "S1: the indexer key is attached to the single request");
        fac = new ScriptedFactory { Respond = u => u.Host == "indexer.test" ? Redirect("http://elsewhere.test/f") : Ok(torrent) };
        await Make(fac).ResolveAsync("http://indexer.test/1/download?link=abc");
        check(fac.Requests.Count == 2 && !fac.Requests[1].ToString().Contains("k3y"), "S1: the key is not carried to a redirect target");

        // A server that sends its headers and then hangs must not hold the caller (which may hold a lock) forever.
        var savedTimeout = TorrentLinkResolver.FetchTimeout;
        TorrentLinkResolver.FetchTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            fac = new ScriptedFactory { Respond = _ => new(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) } };
            var hang = Make(fac).ResolveAsync("http://tracker.test/dl/1.torrent", CancellationToken.None);
            var finished = await Task.WhenAny(hang, Task.Delay(TimeSpan.FromSeconds(10))) == hang;
            check(finished && hang.Result.Success && hang.Result.TorrentFile == null && fac.Requests.Count == 1,
                "S1: a body that hangs after the headers times out (CancellationToken.None), the link is left to TorrServer");

            using var cancelled = new CancellationTokenSource();
            fac = new ScriptedFactory { Respond = _ => new(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) } };
            TorrentLinkResolver.FetchTimeout = TimeSpan.FromSeconds(30);
            var pending = Make(fac).ResolveAsync("http://tracker.test/dl/1.torrent", cancelled.Token);
            cancelled.CancelAfter(200);
            var threw = false;
            try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { threw = true; }
            check(threw, "S1: a real cancellation by the caller still propagates");
        }
        finally
        {
            TorrentLinkResolver.FetchTimeout = savedTimeout;
        }
    }

    // ---------------------------------------------------------------- F13

    private static void GuardPersistence(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "t2j-guard-test-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(dir, "sub", "watched-guard.json");
        try
        {
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var path = Path.Combine(dir, "media", "Show", "Season 01", "Show - S01E01.strm");
            var itemId = Guid.NewGuid();
            var episode = new MediaBrowser.Controller.Entities.TV.Episode { Id = itemId, Path = path };
            WatchedStateGuard Make()
            {
                var lib = DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>();
                ((Proxy)(object)lib).Handler = (m, _) => m.Name == "GetItemById" ? episode : null;
                return new WatchedStateGuard(lib, DispatchProxy.Create<MediaBrowser.Controller.Library.IUserDataManager, Proxy>(), DispatchProxy.Create<MediaBrowser.Controller.Library.IUserManager, Proxy>(), NullLogger<WatchedStateGuard>.Instance)
                { Clock = () => now, StatePath = state };
            }
            var freshField = typeof(WatchedStateGuard).GetField("_fresh", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var queueField = typeof(WatchedStateGuard).GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic)!;
            int Fresh(WatchedStateGuard g) => ((System.Collections.IDictionary)freshField.GetValue(g)!).Count;
            int Queue(WatchedStateGuard g) => ((System.Collections.IDictionary)queueField.GetValue(g)!).Count;

            var first = Make();
            first.MarkFresh(new[] { path });
            check(File.Exists(state) && Fresh(first) == 1, "F13: MarkFresh writes the pending file");

            var second = Make();
            second.Load();
            check(Fresh(second) == 1 && Queue(second) == 0, "F13: a new instance restores a file that was not yet an item");

            // the restored entry still works: Jellyfin adds the item after the restart
            second.Enqueue(episode);
            check(Fresh(second) == 0 && Queue(second) == 1, "F13: the restored file is queued when Jellyfin adds the item");
            var third = Make();
            third.Load();
            check(Queue(third) == 1 && Fresh(third) == 0, "F13: a queued item survives another restart");

            // a restored item is checked again 60 s after the restart
            now = now.AddSeconds(30);
            check(third.Process() == 0 && Queue(third) == 1, "F13: nothing is due right after the restart");
            now = now.AddMinutes(11);
            var threw = false;
            try { third.Process(); } catch { threw = true; }
            check(!threw && Queue(third) == 0, "F13: after both checks the restored item leaves the queue");
            var fourth = Make();
            fourth.Load();
            check(Queue(fourth) == 0 && Fresh(fourth) == 0 && !File.Exists(state), "F13: a finished queue leaves no state file");

            // entries older than a day are dropped
            File.WriteAllText(state, JsonSerializer.Serialize(new[] { new { Path = path, ItemId = (Guid?)null, AddedAt = now.AddHours(-25) }, new { Path = path + "2", ItemId = (Guid?)null, AddedAt = now.AddHours(-1) } }));
            var fifth = Make();
            fifth.Load();
            check(Fresh(fifth) == 1, "F13: entries older than 24 h are not restored");
            File.WriteAllText(state, "not json");
            var sixth = Make();
            sixth.Load();
            check(Fresh(sixth) == 0 && Queue(sixth) == 0, "F13: a corrupt state file starts empty");
            var none = Make(); none.StatePath = null; none.MarkFresh(new[] { path });
            check(Fresh(none) == 1, "F13: without a state path everything stays in memory");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // ---------------------------------------------------------------- F1 endpoints

    private static Torr2JellyApiController AdminController(SeriesFixture f) => new(NullLogger<Torr2JellyApiController>.Instance, null!, f.Client, f.Engine, null!, null!, null!, null!, null!);

    private static (int Status, JsonNode? Body) Body(IActionResult r)
    {
        var o = (ObjectResult)r;
        return (o.StatusCode ?? 200, JsonSerializer.SerializeToNode(o.Value));
    }

    private static async Task OrphanEndpointsAsync(Action<bool, string> check)
    {
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 12; i++) Alive(f, i);
            var orphan = Orphan(f, 100, 1);
            var c = AdminController(f);
            var (st, body) = Body(await c.TriggerScan(default));
            var token = (string?)body!["orphans"]!["Token"];
            check(st == 200 && token != null && (int)body["orphans"]!["Count"]! == 1 && File.Exists(orphan[0]), "F1 API: Scan returns the dry run and a token, and deletes nothing");
            check((string?)body["message"] == "Library synced and scan triggered. No files were removed.", "F1 API: the Scan message says nothing was removed");
            (st, _) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = "wrong" }, default));
            check(st == 400 && File.Exists(orphan[0]), "F1 API: a wrong token is refused");
            (st, _) = Body(await c.PurgeOrphans(null, default));
            check(st == 400 && File.Exists(orphan[0]), "F1 API: a missing token is refused");
            f.ServerDown = true;
            (st, _) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = token }, default));
            check(st == 502 && File.Exists(orphan[0]), "F1 API: an unreachable TorrServer at confirmation is a 502 and deletes nothing");
            f.ServerDown = false;
            (st, body) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = token }, default));
            check(st == 200 && (int)body!["deleted"]! == 1 && !File.Exists(orphan[0]), "F1 API: the right token deletes the dry-run files");
            (st, _) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = token }, default));
            check(st == 400, "F1 API: a token works once");
        }
        using (var f = new SeriesFixture())
        {
            Alive(f, 1);
            Orphan(f, 100, 1);
            f.ServerDown = true;
            var (st, _) = Body(await AdminController(f).TriggerScan(default));
            check(st == 502 && Directory.GetFiles(f.SeriesDir, "*.strm", SearchOption.AllDirectories).Length == 2, "F1 API: Scan with TorrServer down is a 502 and deletes nothing");
        }
        using (var f = new SeriesFixture())
        {
            var files = Orphan(f, 100, 2);
            var c = AdminController(f);
            var (st, body) = Body(await c.TriggerScan(default));
            check(st == 200 && (string?)body!["orphans"]!["Refused"] == "server_empty" && body["orphans"]!["Token"] == null, "F1 API: an empty TorrServer list gives no token");
            (st, _) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = "", Force = true }, default));
            check(st == 400 && files.All(File.Exists), "F1 API: an empty token is refused even with Force");
        }
        using (var f = new SeriesFixture())
        {
            for (var i = 1; i <= 40; i++) Alive(f, i);
            var orphans = Orphan(f, 100, 21);
            var c = AdminController(f);
            var (st, body) = Body(await c.TriggerScan(default));
            var token = (string?)body!["orphans"]!["Token"];
            check(st == 200 && token != null && (bool)body["orphans"]!["RequiresForce"]!, "F1 API: an over-threshold dry run requires force");
            (st, body) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = token }, default));
            check(st == 409 && (string?)body!["refused"] == "needs_force" && orphans.All(File.Exists), "F1 API: over the threshold without Force is a 409 and deletes nothing");
            (st, body) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = token, Force = true }, default));
            check(st == 200 && (int)body!["deleted"]! == 21, "F1 API: the same token with Force deletes");
        }
        using (var f = new SeriesFixture())
        {
            // TorrServer changes between the dry run and the confirmation: it now lists almost nothing of the library
            for (var i = 1; i <= 12; i++) Alive(f, i);
            var orphan = Orphan(f, 100, 1);
            var c = AdminController(f);
            var (_, body) = Body(await c.TriggerScan(default));
            var token = (string?)body!["orphans"]!["Token"];
            foreach (var k in f.Server.Keys.Skip(1).ToList()) f.Server.Remove(k);
            var (st, b2) = Body(await c.PurgeOrphans(new Torr2JellyApiController.PurgeOrphansRequest { Token = token, Force = true }, default));
            check(st == 409 && (string?)b2!["refused"] == "server_mismatch" && File.Exists(orphan[0]), "F1 API: a server list that turned suspicious since the dry run deletes nothing, even with Force");
        }
    }
}
