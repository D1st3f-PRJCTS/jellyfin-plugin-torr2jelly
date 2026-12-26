using System.Text.Json.Nodes;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>New episodes of library series: a fake TMDb, indexer and TorrServer around the real engine and service.</summary>
public static class SeriesTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        // ---- what a release name says
        foreach (var (title, seasons, last) in new (string, int[], int?)[]
        {
            ("Show S02E01-07 1080p", new[] { 2 }, 7),
            ("Зала виверни (Сезон 2, серії 1-5 з 8) / Hall of the Wyvern (Season 2) (2024) WEB-DL 1080p", new[] { 2 }, 5),
            ("Show.S03.1080p.WEB-DL", new[] { 3 }, null),
            ("Show S01-S03 BDRip", new[] { 1, 2, 3 }, null),
            ("Show (2 сезон) 6 з 10 WEB-DLRip", new[] { 2 }, 6),
            ("Show S02E04 2160p", new[] { 2 }, 4),
            ("Show 2019 1080p BluRay", Array.Empty<int>(), null),
        })
        {
            var tag = SeasonTag.Parse(title);
            check(tag.Seasons.SequenceEqual(seasons) && tag.LastEpisode == last, "season tag: " + title);
        }

        check(SeasonTag.ReleaseKey("Show S02E01-05 of 8 1080p UKR") == SeasonTag.ReleaseKey("Show S02E01-06 of 8 1080p UKR"), "same release with one more episode has the same key");
        check(SeasonTag.ReleaseKey("Show S02E01-05 1080p UKR") != SeasonTag.ReleaseKey("Show S02E01-05 2160p UKR"), "another picture quality is another release");

        // ---- settings sent by the page
        using (var f = new SeriesFixture())
        {
            var payload = JsonDocument.Parse("{\"AutoEpisodesEnabled\":false,\"AutoEpisodesIntervalMinutes\":1,\"AutoEpisodesFillPlaceholders\":true,\"AutoEpisodesDisabledSeries\":[\"4242\",\" 4242 \",\"x1\",null,\"77\"]}").RootElement;
            var ok = Jellyfin.Plugin.Torr2Jelly.Api.SettingsMerger.TryMerge(f.Config, payload, out var merged, out _);
            check(ok && !merged.AutoEpisodesEnabled && merged.AutoEpisodesFillPlaceholders && merged.AutoEpisodesIntervalMinutes == 15 &&
                merged.AutoEpisodesDisabledSeries.SequenceEqual(new[] { "4242", "77" }) && merged.AutoEpisodesAllowOtherRelease,
                "new-episode settings are saved, cleaned and bounded");
        }

        // ---- a finished series costs no tracker search
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S01 1080p UKR", 1, 1, 8);
            f.Air(1, 8, ended: true);
            var report = await f.Service.RunAsync(false, null, default);
            var state = f.Service.Status().Single();
            check(report.Checked == 1 && report.Searched == 0 && f.Searches.Count == 0 && state.State == "complete", "a complete series is not searched");
            check(state.NextCheckUtc > f.Now.AddDays(13), "an ended, complete series is looked at again in two weeks");
        }

        // ---- the tracker updated the season's release: the new torrent replaces the old one in place
        using (var f = new SeriesFixture())
        {
            var old = await f.Have("A", "Show S02E01-02 of 8 1080p UKR", 2, 1, 2);
            var before = f.Strm();
            f.Air(2, 3);
            var update = f.Offer("B", "Show S02E01-03 of 8 1080p UKR", 2, 1, 3);
            var report = await f.Service.RunAsync(false, null, default);
            var after = f.Strm();
            check(report.Added == 1 && after.Count == 3 && after.Values.All(h => h == update), "the updated release supplies every episode");
            check(before.Keys.All(after.ContainsKey), "old episodes keep their file names (watched state stays)");
            check(!f.Server.ContainsKey(old) && f.Server.ContainsKey(update), "the replaced torrent leaves TorrServer");
            var state = f.Service.Status().Single();
            check(state.State == "added" && state.LastAdded == "S02E03" && state.Missing.Count == 0, "the status names the added episode");
            check(!Directory.GetFiles(f.SeriesDir, "*[*", SearchOption.AllDirectories).Any(), "no duplicate episode files are left");

            // a normal sync afterwards changes nothing
            var sync = await f.Engine.FullSyncFromServerAsync(f.Client, default);
            check(sync.Failed == 0 && f.Strm().Count == 3 && f.Strm().Values.All(h => h == update), "a later sync keeps the replaced season as it is");
        }

        // ---- a release that has nothing new is not added
        using (var f = new SeriesFixture())
        {
            var old = await f.Have("A", "Show S02 WEB-DL 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02 WEB-DL 720p ENG", 2, 1, 2); // no episode count in the name: only the file list tells
            var report = await f.Service.RunAsync(false, null, default);
            var state = f.Service.Status().Single();
            check(report.Added == 0 && f.Uploads == 0 && f.Strm().Values.All(h => h == old), "a release without the missing episode is left alone");
            check(state.State == "missing" && state.Missing.SequenceEqual(new[] { "S02E03" }) && state.NextCheckUtc == f.Now.AddHours(6), "missing episodes are retried in six hours");

            f.Now = f.Now.AddHours(1);
            var searches = f.Searches.Count;
            await f.Service.RunAsync(false, null, default);
            check(f.Searches.Count == searches, "nothing is searched before the retry time");
            f.Now = f.Now.AddDays(8);
            await f.Service.RunAsync(false, null, default);
            check(f.Service.Status().Single().NextCheckUtc == f.Now.AddHours(24), "after a week without a release the search runs daily");
        }

        // ---- a release that says itself it is not ahead is not even downloaded
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 of 8 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-02 of 8 720p UKR", 2, 1, 2);
            await f.Service.RunAsync(false, null, default);
            check(f.Downloads == 0, "a release whose name shows no new episode is not fetched");
        }

        // ---- a release that overlaps what is there is added next to it: shared episodes become second versions
        using (var f = new SeriesFixture())
        {
            var old = await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            var other = f.Offer("B", "Show S02 other 1080p UKR", 2, 2, 3);
            var report = await f.Service.RunAsync(false, null, default);
            var strm = f.Strm();
            check(report.Added == 1 && strm.Count == 4 && strm.Values.Count(h => h == old) == 2 && strm.Values.Count(h => h == other) == 2 && f.Server.ContainsKey(old),
                "a release that partly overlaps is added; the old torrent stays");
            check(strm.Keys.Count(k => k.Contains("S02E02")) == 2 && strm.Keys.Count(k => k.Contains('[')) == 1,
                "the shared episode becomes a second version of the same episode");
            f.Offers.Clear();
            f.Air(2, 4);
            var single = f.Offer("C", "Show S02E04 1080p UKR", 2, 4, 4);
            await f.Service.RunAsync(true, null, default);
            check(f.Strm().Count == 5 && f.Strm().Values.Count(h => h == single) == 1, "a torrent with only the new episode is added next to the others");
        }

        // ---- another release that contains everything is a second version, not a replacement
        using (var f = new SeriesFixture())
        {
            var old = await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            var other = f.Offer("B", "Show S02E01-03 720p ENG", 2, 1, 3);
            await f.Service.RunAsync(false, null, default);
            var strm = f.Strm();
            check(strm.Count == 5 && strm.Values.Count(h => h == old) == 2 && strm.Values.Count(h => h == other) == 3 && f.Server.ContainsKey(old),
                "only the season's own release is replaced; another one is added as versions");
        }

        // ---- a pack of seasons that holds the missing episodes is taken
        using (var f = new SeriesFixture())
        {
            var first = await f.Have("A", "Show S01 1080p UKR", 1, 1, 8);
            f.Air(2, 2);
            var pack = f.OfferPack("P", "Show S01-S02 1080p UKR", (1, 1, 8), (2, 1, 2));
            var report = await f.Service.RunAsync(false, null, default);
            var strm = f.Strm();
            var state = f.Service.Status().Single();
            check(report.Added == 2 && state.LastAdded == "S02E01, S02E02" && state.Missing.Count == 0, "a multi-season pack supplies the new season");
            check(strm.Count == 18 && strm.Values.Count(h => h == first) == 8 && strm.Values.Count(h => h == pack) == 10 && f.Server.ContainsKey(first),
                "the pack's copy of the old season is added as versions, the old season stays");
        }

        // ---- identity: wrong id never, no id only with the exact title
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3, tvdb: 999999);
            f.Offer("C", "Showdown S02E01-03 1080p UKR", 2, 1, 3, tvdb: null);
            await f.Service.RunAsync(false, null, default);
            check(f.Downloads == 0 && f.Strm().Count == 2, "another series' id or a merely similar title is not taken");
            f.Offers.Clear();
            var exact = f.Offer("D", "Шоу / Show (Сезон 2, серії 1-3 з 8) 1080p Ukr", 2, 1, 3, tvdb: null);
            await f.Service.RunAsync(true, null, default);
            check(f.Strm().Values.Count(h => h == exact) == 3 && f.Strm().Count == 5, "a tracker without ids is trusted on the exact title");
        }

        // ---- the search's own rules still apply
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3, freeleech: false);
            await f.Service.RunAsync(false, null, default);
            check(f.Uploads == 0 && f.Service.Status().Single().State == "missing", "a release that is not freeleech is not added");
        }

        // ---- "same release only"
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Config.AutoEpisodesAllowOtherRelease = false;
            f.Offer("B", "Show S02E01-03 BDRip 720p ENG", 2, 1, 3);
            await f.Service.RunAsync(false, null, default);
            check(f.Uploads == 0, "with other releases disallowed only the updated release counts");
            f.Offer("C", "Show S02E01-03 1080p UKR", 2, 1, 3);
            await f.Service.RunAsync(true, null, default);
            check(f.Uploads == 1 && f.Strm().Count == 3, "the updated release is still taken");
        }

        // ---- same release beats more seeders; Ukrainian audio beats seeders among the others
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 2160p ENG", 2, 1, 3, seeders: 500);
            var same = f.Offer("C", "Show S02E01-03 1080p UKR", 2, 1, 3, seeders: 2);
            await f.Service.RunAsync(false, null, default);
            check(f.Strm().Values.All(h => h == same), "the season's own release is preferred over a better-seeded one");
        }

        // ---- a new season is added, the finished one stays
        using (var f = new SeriesFixture())
        {
            var first = await f.Have("A", "Show S01 1080p UKR", 1, 1, 8);
            f.Air(2, 2);
            var second = f.Offer("B", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Offer("C", "Show S01 2160p UKR", 1, 1, 8);
            await f.Service.RunAsync(false, null, default);
            var strm = f.Strm();
            check(strm.Count == 10 && strm.Values.Count(h => h == first) == 8 && strm.Values.Count(h => h == second) == 2, "a new season joins the series, the old season is untouched");
        }

        // ---- placeholders: off by default, on by switch
        using (var f = new SeriesFixture())
        {
            f.Placeholder();
            f.Air(1, 3);
            var pack = f.Offer("B", "Show S01E01-03 1080p UKR", 1, 1, 3);
            await f.Service.RunAsync(false, null, default);
            check(f.Searches.Count == 0 && f.Service.Status().Single().State == "placeholder", "a placeholder series is left alone by default");
            f.Config.AutoEpisodesFillPlaceholders = true;
            await f.Service.RunAsync(true, null, default);
            var strm = f.Strm();
            check(strm.Count == 3 && strm.Values.All(h => h == pack) && !f.AllStrmText().Any(t => t.Contains("t2j-placeholder")), "with the switch on the placeholder becomes real episodes");
        }

        // ---- a switched-off series, and a series without ids
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3);
            f.Config.AutoEpisodesDisabledSeries.Add("4242");
            await f.Service.RunAsync(false, null, default);
            check(f.Searches.Count == 0 && f.Service.Status().Single().State == "disabled", "a switched-off series is not searched");
        }

        using (var f = new SeriesFixture(ids: false))
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            await f.Service.RunAsync(false, null, default);
            check(f.Service.Status().Single().State == "no_id" && f.TmdbCalls == 0, "a series without ids is reported, not guessed");
        }

        // ---- per-run limit
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            await f.AddSecondSeries();
            f.Air(2, 3);
            f.Config.AutoEpisodesMaxSeriesPerRun = 1;
            var report = await f.Service.RunAsync(false, null, default);
            var states = f.Service.Status();
            check(report.Searched == 1 && states.Count(s => s.Message != null && s.Message.Contains("ліміт")) == 1, "only so many series are searched per run; the rest wait their turn");
            report = await f.Service.RunAsync(false, null, default);
            check(report.Searched == 1 && f.Service.Status().All(s => s.Message == null || !s.Message.Contains("ліміт")), "the waiting series is searched on the next run");
        }

        // ---- episodes that come one torrent each are all added in one check
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 5);
            f.Offer("C", "Show S02E03 1080p UKR", 2, 3, 3);
            f.Offer("D", "Show S02E04 1080p UKR", 2, 4, 4);
            f.Offer("E", "Show S02E05 1080p UKR", 2, 5, 5);
            var report = await f.Service.RunAsync(false, null, default);
            check(report.Added == 3 && f.Strm().Count == 5 && f.Service.Status().Single().LastAdded == "S02E03, S02E04, S02E05", "single-episode torrents are collected in one check");
        }

        // ---- a torrent the library already holds elsewhere is never taken, and never cleaned up
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            var other = await f.AddSecondSeries();          // another series holds torrent Z
            f.Air(2, 3);
            f.OfferExisting("Z", "Show S02E01-03 1080p UKR"); // the indexer offers that very torrent for this series
            await f.Service.RunAsync(false, null, default);
            check(f.Server.ContainsKey(other.Hash) && Directory.GetFiles(other.Dir, "*.strm", SearchOption.AllDirectories).Length == 2 && f.Uploads == 0,
                "a torrent already used by another item is left exactly as it was");
        }

        // ---- one series in several folders is one series
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            var twin = await f.AddTwinFolder("T", 2, 3, 3);   // S02E03 lives in a folder of its own
            f.Air(2, 4);
            f.Offer("C", "Show S02E03 1080p UKR", 2, 3, 3);   // already there, in the twin folder
            var fourth = f.Offer("D", "Show S02E04 1080p UKR", 2, 4, 4);
            await f.Service.RunAsync(false, null, default);
            var states = f.Service.Status();
            check(f.Strm().Count == 3 && f.Strm().Values.Contains(fourth) && Directory.GetFiles(twin, "*.strm", SearchOption.AllDirectories).Length == 1,
                "an episode another folder of the series has is not added again; the new one goes to the fuller folder");
            check(states.Count(x => x.State == "duplicate") == 1, "the smaller folder is reported as a duplicate, not searched");
        }

        // ---- TorrServer without a file list: nothing half-done is left
        using (var f = new SeriesFixture())
        {
            var old = await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            var update = f.Offer("B", "Show S02E01-03 1080p UKR", 2, 1, 3);
            f.ServerHidesFiles = true;
            f.Service.PollDelay = TimeSpan.Zero;
            await f.Service.RunAsync(false, null, default);
            check(!f.Server.ContainsKey(update) && f.Strm().Count == 2 && f.Strm().Values.All(h => h == old), "a torrent whose files TorrServer does not list is taken back");
            check(f.Service.Status().Single().NextCheckUtc == f.Now.AddHours(1), "a TorrServer problem is retried within the hour");
        }

        // ---- TMDb down: reported, retried soon, nothing touched
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.TmdbDown = true;
            await f.Service.RunAsync(false, null, default);
            var state = f.Service.Status().Single();
            check(state.State == "error" && state.NextCheckUtc == f.Now.AddHours(1) && f.Strm().Count == 2, "a TMDb failure is a retry, not a change");
        }

        // ---- the status the API hands out is a copy: blanking its paths does not touch the saved state
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            await f.Service.RunAsync(false, null, default);
            foreach (var entry in f.Service.Status()) entry.Key = string.Empty; // what the API does
            f.Now = f.Now.AddHours(7);
            await f.Service.RunAsync(false, null, default); // saves the state again
            var again = f.NewService();
            check(again.Status().Count == 1 && again.Status().Single().Missing.SequenceEqual(new[] { "S02E03" }), "the saved state keeps its keys after the API has shown it");
        }

        // ---- the state survives a restart of the service
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            await f.Service.RunAsync(false, null, default);
            var again = f.NewService();
            check(again.Status().Single().Missing.SequenceEqual(new[] { "S02E03" }), "what is missing is remembered across restarts");
        }
    }
}

public sealed class SeriesFixture : HttpMessageHandler, IHttpClientFactory, IDisposable
{
    public string Root = Path.Combine(Path.GetTempPath(), "t2j-series-test-" + Guid.NewGuid().ToString("N"));
    public DateTime Now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
    public PluginConfiguration Config;
    public StrmEngine Engine;
    public TorrClientService Client;
    public NewEpisodesService Service;
    public string SeriesDir;
    public List<string> Searches = new();
    public int Uploads, Downloads, TmdbCalls, Gets;
    public bool ServerHidesFiles, TmdbDown, ServerDown, DownloadFails;
    /// <summary>The size of every episode file the fixture's torrents hold (default: about a kilobyte).</summary>
    public long? EpisodeLength;
    /// <summary>The seasons TMDb lists (season_number, name, air_date, episode_count), by language ("uk-UA", "en-US") or for every one.</summary>
    public List<object>? TmdbSeasons;
    public Dictionary<string, List<object>> TmdbSeasonsByLanguage = new();
    public string? TmdbOverview;
    public int EnglishNameCalls;

    // TorrServer: hash -> (title, files)
    public Dictionary<string, (string Title, List<TorrTorrentFile> Files)> Server = new(StringComparer.OrdinalIgnoreCase);

    // The indexer's answer and the .torrent behind every download link.
    public List<object> Offers = new();
    private readonly Dictionary<string, byte[]> _torrents = new();
    private readonly List<BaseItem> _series = new();
    private readonly IApplicationPaths _paths;
    private readonly ILibraryManager _lib;
    private readonly TmdbClient _tmdb;
    private readonly TorrentSearchService _search;
    private int _lastSeason = 1, _lastEpisode = 1;
    private bool _ended;

    public HttpClient CreateClient(string name) => new(this, false);

    public SeriesFixture(bool ids = true)
    {
        Directory.CreateDirectory(Root);
        _paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)_paths).Handler = (m, _) => m.Name.StartsWith("get_") ? m.Name switch {
            "get_DataPath" => Path.Combine(Root, "data"), "get_ConfigurationDirectoryPath" or "get_PluginConfigurationsPath" => Path.Combine(Root, "config"),
            _ => Root } : null;
        Directory.CreateDirectory(Path.Combine(Root, "data")); Directory.CreateDirectory(Path.Combine(Root, "config"));
        var plugin = new Plugin(_paths, DispatchProxy.Create<IXmlSerializer, Proxy>());
        if (plugin.Configuration == null) typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .First(f => f.FieldType == typeof(PluginConfiguration)).SetValue(plugin, new PluginConfiguration());
        Config = plugin.Configuration!;
        Config.MediaRootPath = Path.Combine(Root, "media"); Directory.CreateDirectory(Config.MediaRootPath);
        Config.Categories = new() { new("Shows", "shows", "show", new() { 5000 }, true) };
        Config.TmdbApiKey = "test-key"; Config.PreferredAudioLanguage = "uk"; Config.EnableProwlarr = true; Config.EnableTorznab = false;
        Config.ProwlarrUrl = "http://indexer.test"; Config.ProwlarrApiKey = "private-test-key";
        Config.ExternalTorrServerUrl = "http://torrserver.test"; Config.TorrServerStreamUrl = "http://torrserver.test";
        _lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)_lib).Handler = (m, _) => m.Name switch { "GetItemList" => new List<BaseItem>(_series), "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo>(), _ => null };
        var daemon = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, this, _paths);
        Engine = new StrmEngine(NullLogger<StrmEngine>.Instance, _lib, DispatchProxy.Create<ILibraryMonitor, Proxy>(), _paths, daemon, this);
        _tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, this);
        _search = new TorrentSearchService(NullLogger<TorrentSearchService>.Instance, new ProwlarrSearchProvider(NullLogger<ProwlarrSearchProvider>.Instance, this), new TorznabSearchProvider(NullLogger<TorznabSearchProvider>.Instance, this));
        Client = new TorrClientService(NullLogger<TorrClientService>.Instance, this, daemon, _paths);
        SeriesDir = AddSeries("Show (2024)", "Show", ids ? 4242 : null, ids ? 77 : null);
        Service = NewService();
    }

    public IApplicationPaths Paths => _paths;
    public TmdbClient Tmdb => _tmdb;
    public ILibraryManager Library => _lib;

    public NewEpisodesService NewService(WatchedStateGuard? guard = null, Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier? notifier = null, AudioUpgradeService? ukr = null, TorrentGrabMemory? grabs = null, RequestStore? requests = null, ItemRefresher? refresher = null) => new(_tmdb, Engine, _search, Client, new TorrentLinkResolver(NullLogger<TorrentLinkResolver>.Instance, this), this, _lib, _paths, NullLogger<NewEpisodesService>.Instance, guard, notifier, ukr, grabs, requests: requests, refresher: refresher)
    {
        SearchDelay = TimeSpan.Zero, PollDelay = TimeSpan.FromMilliseconds(1), Clock = () => Now
    };

    public AudioUpgradeService NewUpgrade(WatchedStateGuard? guard = null, Jellyfin.Plugin.Torr2Jelly.Engine.Notifications.Notifier? notifier = null, TorrentGrabMemory? grabs = null, IUserManager? users = null, IUserDataManager? userData = null) => new(Engine, _search, Client, new TorrentLinkResolver(NullLogger<TorrentLinkResolver>.Instance, this), this, _lib, _paths, NullLogger<AudioUpgradeService>.Instance, guard, notifier, grabs, users, userData)
    {
        SearchDelay = TimeSpan.Zero, PollDelay = TimeSpan.FromMilliseconds(1), Clock = () => Now
    };

    /// <summary>Every search answer carries a new random <c>link=</c> in the download links.</summary>
    public bool UnstableLinks;
    /// <summary>With unstable links: the releases carry a stable guid (the release page).</summary>
    public bool LinksHaveGuid = true;

    public IApplicationPaths AppPaths => _paths;

    private string AddSeries(string folder, string name, int? tmdb, int? tvdb)
    {
        var dir = Path.Combine(Config.MediaRootPath, "shows", folder);
        Directory.CreateDirectory(dir);
        var item = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Name = name, Path = dir, ProductionYear = 2024 };
        if (tmdb != null) MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Tmdb, tmdb.Value.ToString());
        if (tvdb != null) MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Tvdb, tvdb.Value.ToString());
        _series.Add(item);
        return dir;
    }

    public async Task<(string Dir, string Hash)> AddSecondSeries()
    {
        var dir = AddSeries("Other (2023)", "Other", 4343, 78);
        var hash = Put("Z", "Other S02E01-02 1080p UKR", 2, 1, 2, out var bytes);
        _torrents["Z"] = bytes;
        await Engine.AddTorrentToSeriesAsync(dir, Torrent(hash));
        return (dir, hash);
    }

    /// <summary>Another library folder of the same series (same ids), holding one torrent.</summary>
    public async Task<string> AddTwinFolder(string seed, int season, int from, int to)
    {
        var dir = AddSeries("Show E03 (2024)", "Show", 4242, 77);
        var hash = Put(seed, "Show extra", season, from, to, out _);
        await Engine.AddTorrentToSeriesAsync(dir, Torrent(hash));
        return dir;
    }

    /// <summary>The indexer offers a torrent that is already in TorrServer.</summary>
    public void OfferExisting(string seed, string title)
    {
        var hash = TorrentMetadata.Read(_torrents[seed])!.Hash;
        Offers.Add(new { title, size = 1000, seeders = 5, protocol = "torrent", indexer = "Test", infoHash = hash, downloadUrl = "http://indexer.test/download/" + seed, tvdbId = 77, indexerFlags = new[] { "freeleech" } });
    }

    /// <summary>TMDb says the series has aired up to this episode.</summary>
    public void Air(int season, int episode, bool ended = false) { _lastSeason = season; _lastEpisode = episode; _ended = ended; }

    /// <summary>A torrent already in TorrServer and in the series folder.</summary>
    public async Task<string> Have(string seed, string title, int season, int from, int to)
    {
        var hash = Put(seed, title, season, from, to, out _);
        var added = await Engine.AddTorrentToSeriesAsync(SeriesDir, Torrent(hash));
        if (!added.Success || added.EpisodesWritten != to - from + 1) throw new Exception("fixture: series torrent was not written");
        _lastSeason = season; _lastEpisode = to;
        return hash;
    }

    /// <summary>A release the indexer returns. Returns its hash.</summary>
    public string Offer(string seed, string title, int season, int from, int to, int? tvdb = 77, bool freeleech = true, int seeders = 5, long size = 1000, bool withHash = true)
    {
        var bytes = Build(seed, title, season, from, to);
        var hash = TorrentMetadata.Read(bytes)!.Hash;
        _torrents[seed] = bytes;
        Offers.Add(new { title, size, seeders, protocol = "torrent", indexer = "Test", infoHash = withHash ? hash : "", downloadUrl = "http://indexer.test/download/" + seed, tvdbId = tvdb, indexerFlags = freeleech ? new[] { "freeleech" } : Array.Empty<string>() });
        return hash;
    }

    /// <summary>A release whose torrent holds exactly these files (path, length); returns its hash.</summary>
    public string OfferFiles(string seed, string title, (string Path, long Length)[] files, int? tvdb = 77, int seeders = 5)
    {
        var sb = new StringBuilder();
        foreach (var (path, length) in files) sb.Append("d6:lengthi").Append(length).Append("e4:pathl").Append(path.Length).Append(':').Append(path).Append("ee");
        var name = "Show." + seed;
        var bytes = Encoding.UTF8.GetBytes("d4:infod5:filesl" + sb + "e4:name" + name.Length + ":" + name + "ee");
        var hash = TorrentMetadata.Read(bytes)!.Hash;
        _torrents[seed] = bytes;
        Offers.Add(new { title, size = 1000, seeders, protocol = "torrent", indexer = "Test", infoHash = hash, downloadUrl = "http://indexer.test/download/" + seed, tvdbId = tvdb, indexerFlags = new[] { "freeleech" } });
        return hash;
    }

    public void Placeholder()
    {
        var season = Path.Combine(SeriesDir, "Season 01");
        Directory.CreateDirectory(season);
        File.WriteAllText(Path.Combine(season, "Show - S01E01.strm"), "http://torrserver.test/t2j-placeholder?tmdb=4242&kind=tv\n");
    }

    /// <summary>Episode file (relative to the series folder) -> hash it plays.</summary>
    public Dictionary<string, string> Strm() => Directory.GetFiles(SeriesDir, "*.strm", SearchOption.AllDirectories)
        .Where(p => TorrentHash.TryExtractFromStrm(File.ReadAllText(p), out _))
        .ToDictionary(p => Path.GetRelativePath(SeriesDir, p), p => { TorrentHash.TryExtractFromStrm(File.ReadAllText(p), out var h); return h; });

    public IEnumerable<string> AllStrmText() => Directory.GetFiles(SeriesDir, "*.strm", SearchOption.AllDirectories).Select(File.ReadAllText);

    private byte[] Build(string seed, string title, int season, int from, int to) => Build(seed, (season, from, to));

    private byte[] Build(string seed, params (int Season, int From, int To)[] parts)
    {
        var name = "Show." + seed;
        var files = new StringBuilder();
        foreach (var (season, from, to) in parts)
        {
            for (var e = from; e <= to; e++)
            {
                var file = $"Show.S{season:D2}E{e:D2}.mkv";
                files.Append("d6:lengthi").Append(EpisodeLength ?? 1000 + e).Append("e4:pathl").Append(file.Length).Append(':').Append(file).Append("ee");
            }
        }

        return Encoding.UTF8.GetBytes("d4:infod5:filesl" + files + "e4:name" + name.Length + ":" + name + "ee");
    }

    /// <summary>A release of several seasons the indexer returns. Returns its hash.</summary>
    public string OfferPack(string seed, string title, params (int Season, int From, int To)[] parts)
    {
        var bytes = Build(seed, parts);
        var hash = TorrentMetadata.Read(bytes)!.Hash;
        _torrents[seed] = bytes;
        Offers.Add(new { title, size = 1000, seeders = 5, protocol = "torrent", indexer = "Test", infoHash = hash, downloadUrl = "http://indexer.test/download/" + seed, tvdbId = (int?)77, indexerFlags = new[] { "freeleech" } });
        return hash;
    }

    private string Put(string seed, string title, int season, int from, int to, out byte[] bytes)
    {
        bytes = Build(seed, title, season, from, to);
        var meta = TorrentMetadata.Read(bytes)!;
        Server[meta.Hash] = (title, meta.Files);
        return meta.Hash;
    }

    private TorrTorrent Torrent(string hash) => new() { Hash = hash, Title = Server[hash].Title, Category = "Shows", FileStats = ServerHidesFiles ? new() : Server[hash].Files };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri.Host == "api.themoviedb.org")
        {
            TmdbCalls++;
            if (TmdbDown) return new(HttpStatusCode.ServiceUnavailable);
            var language = Uri.UnescapeDataString(uri.Query).Split('&').Select(q => q.TrimStart('?')).Where(q => q.StartsWith("language=")).Select(q => q["language=".Length..]).FirstOrDefault();
            if (language == "en-US" && uri.AbsolutePath.EndsWith("/tv/4242")) EnglishNameCalls++;
            object seasons = Enumerable.Range(1, _lastSeason).Select(n => new { season_number = n, episode_count = 8 }).Prepend(new { season_number = 0, episode_count = 3 });
            if (language != null && TmdbSeasonsByLanguage.TryGetValue(language, out var byLanguage)) seasons = byLanguage;
            else if (TmdbSeasons != null) seasons = TmdbSeasons;
            return Json(new { id = 4242, name = "Шоу", original_name = "Show", overview = TmdbOverview, first_air_date = "2024-01-05", status = _ended ? "Ended" : "Returning Series", last_episode_to_air = new { season_number = _lastSeason, episode_number = _lastEpisode }, seasons });
        }

        if (uri.Host == "indexer.test")
        {
            if (uri.AbsolutePath.StartsWith("/download/"))
            {
                Downloads++;
                if (DownloadFails) return new(HttpStatusCode.ServiceUnavailable);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(_torrents[uri.AbsolutePath["/download/".Length..]]) };
            }

            lock (Searches) Searches.Add(uri.AbsolutePath + Uri.UnescapeDataString(uri.Query));
            if (UnstableLinks)
            {
                // Prowlarr's proxied links: the encrypted part differs in every answer, the guid is the release page.
                var arr = JsonNode.Parse(JsonSerializer.Serialize(Offers))!.AsArray();
                foreach (var o in arr)
                {
                    var url = o!["downloadUrl"]!.GetValue<string>();
                    o["downloadUrl"] = url + "?apikey=private-test-key&link=" + Guid.NewGuid().ToString("N") + "&file=x";
                    if (LinksHaveGuid) o["guid"] = "http://tracker.test/details/" + url[(url.LastIndexOf('/') + 1)..];
                }

                return Json(arr);
            }

            return Json(Offers);
        }

        if (uri.Host == "torrserver.test")
        {
            if (ServerDown) return new(HttpStatusCode.ServiceUnavailable);
            if (uri.AbsolutePath == "/torrent/upload")
            {
                Uploads++;
                var part = ((MultipartFormDataContent)request.Content!).First(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "file");
                var title = ((MultipartFormDataContent)request.Content!).FirstOrDefault(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "title");
                var meta = TorrentMetadata.Read(await part.ReadAsByteArrayAsync(ct))!;
                Server[meta.Hash] = (title == null ? meta.Name : await title.ReadAsStringAsync(ct), meta.Files);
                return Json(Torrent(meta.Hash));
            }

            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var action = doc.RootElement.GetProperty("action").GetString();
            var hash = doc.RootElement.TryGetProperty("hash", out var h) ? h.GetString() ?? "" : "";
            if (action == "list") return Json(Server.Keys.Select(Torrent).ToArray());
            if (action == "get") Gets++;
            if (action == "get") return Server.ContainsKey(hash) ? Json(Torrent(hash)) : new(HttpStatusCode.NotFound);
            if (action == "rem") { Server.Remove(hash); return Json(new { }); }
            return Json(new { });
        }

        throw new Exception("Unexpected network request: " + uri.Host);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}
