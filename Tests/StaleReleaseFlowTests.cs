using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// The stale-release check end to end: a library on a temp folder, a fake engine (TorrServer API), a fake indexer and the
/// real StaleReleaseService on top. Synthetic titles and hosts only.
/// </summary>
public sealed class StaleFixture : HttpMessageHandler, IHttpClientFactory, IDisposable
{
    public sealed class Held
    {
        public string Title = string.Empty;
        public string Category = string.Empty;
        public List<TorrTorrentFile> Files = new();
        public long Size;
        public DateTime Added;
        public List<TorrTrackerStatus>? Trackers;
    }

    public const string Page = "https://tracker.example/t";
    public string Root = Path.Combine(Path.GetTempPath(), "t2j-stale-flow-" + Guid.NewGuid().ToString("N"));
    public DateTime Now = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
    public PluginConfiguration Config;
    public StrmEngine Engine;
    public TorrClientService Client;
    public TorrentSearchService Search;
    public ReleaseOrigins Origins;
    public TorrentGrabMemory Grabs;
    public StaleReleaseService Service;
    public WatchedStateGuard? Guard;
    public IApplicationPaths Paths;
    public string SeriesDir, MoviesRoot;
    public int Downloads, Uploads, Probes, ProbeHookCalls;
    public string? LastProbeBody;
    public List<string> Removed = new();
    public List<object> Offers = new();
    public Dictionary<string, Held> Server = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, byte[]> Bytes = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Playing = new(StringComparer.OrdinalIgnoreCase);
    public Func<string, HttpResponseMessage>? ProbeResponder;
    public Func<HttpResponseMessage>? TorznabResponder;
    public Func<TrackerProbeResult?>? ProbeAnswer;
    public Func<string, TrackerProbeResult?>? ProbeFor;
    public List<string> ProbedHashes = new();
    public List<string> Searches = new();
    /// <summary>The indexer's answer for one search query (default: every offer).</summary>
    public Func<string, List<object>>? Answer;
    /// <summary>Runs inside the engine's upload of a .torrent (a race with the sync happens here).</summary>
    public Func<string, Task>? OnUpload;
    public long EpisodeLength = 1000;
    private readonly Dictionary<string, byte[]> _torrents = new();
    private readonly ILibraryManager _lib;
    private readonly MediaBrowser.Controller.Entities.TV.Series _series;
    private int _seed;

    public const int MovieTmdb = 4242, SeriesTvdb = 77;
    public const string MovieImdb = "tt1234567";

    public HttpClient CreateClient(string name) => new(this, false);

    public StaleFixture()
    {
        Directory.CreateDirectory(Root);
        Paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)Paths).Handler = (m, _) => m.Name.StartsWith("get_") ? m.Name switch
        {
            "get_DataPath" => Path.Combine(Root, "data"),
            "get_ConfigurationDirectoryPath" or "get_PluginConfigurationsPath" => Path.Combine(Root, "config"),
            _ => Root
        } : null;
        Directory.CreateDirectory(Path.Combine(Root, "data")); Directory.CreateDirectory(Path.Combine(Root, "config"));
        var plugin = new Plugin(Paths, DispatchProxy.Create<IXmlSerializer, Proxy>());
        if (plugin.Configuration == null) typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .First(f => f.FieldType == typeof(PluginConfiguration)).SetValue(plugin, new PluginConfiguration());
        Config = plugin.Configuration!;
        Config.MediaRootPath = Path.Combine(Root, "media"); Directory.CreateDirectory(Config.MediaRootPath);
        Config.Categories = new() { new("Shows", "shows", "show", new() { 5000 }, true), new("Movies", "movies", "movie", new() { 2000 }, true) };
        Config.TmdbApiKey = "test-key"; Config.EnableProwlarr = true; Config.EnableTorznab = false;
        Config.ProwlarrUrl = "http://indexer.test"; Config.ProwlarrApiKey = "private-test-key";
        Config.ExternalTorrServerUrl = "http://torrserver.test"; Config.TorrServerStreamUrl = "http://torrserver.test";
        MoviesRoot = Path.Combine(Config.MediaRootPath, "movies");
        SeriesDir = Path.Combine(Config.MediaRootPath, "shows", "Example Show (2026)");
        Directory.CreateDirectory(SeriesDir);
        _series = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Name = "Example Show", Path = SeriesDir, ProductionYear = 2026 };
        MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(_series, MediaBrowser.Model.Entities.MetadataProvider.Tvdb, SeriesTvdb.ToString());

        _lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)_lib).Handler = (m, _) => m.Name switch { "GetItemList" => new List<BaseItem>(), "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo>(), _ => null };
        var daemon = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, this, Paths);
        Engine = new StrmEngine(NullLogger<StrmEngine>.Instance, _lib, DispatchProxy.Create<ILibraryMonitor, Proxy>(), Paths, daemon, this);
        Search = new TorrentSearchService(NullLogger<TorrentSearchService>.Instance, new ProwlarrSearchProvider(NullLogger<ProwlarrSearchProvider>.Instance, this), new TorznabSearchProvider(NullLogger<TorznabSearchProvider>.Instance, this));
        Client = new TorrClientService(NullLogger<TorrClientService>.Instance, this, daemon, Paths);
        Origins = new ReleaseOrigins(Paths, NullLogger<ReleaseOrigins>.Instance) { Clock = () => Now };
        Grabs = new TorrentGrabMemory(Paths, NullLogger<TorrentGrabMemory>.Instance, Origins) { Clock = () => Now };
        Service = NewService();
    }

    public StaleReleaseService NewService() => new(Engine, Search, Client, new TorrentLinkResolver(NullLogger<TorrentLinkResolver>.Instance, this), _lib, Paths, NullLogger<StaleReleaseService>.Instance, Origins, Grabs, Guard)
    {
        SearchDelay = TimeSpan.Zero,
        PollDelay = TimeSpan.FromMilliseconds(1),
        Clock = () => Now,
        FindItem = FindItem,
        PlayingHashes = () => Playing,
        Probe = (hash, _) =>
        {
            ProbeHookCalls++;
            ProbedHashes.Add(hash);
            var result = ProbeFor != null ? ProbeFor(hash) : ProbeAnswer != null ? ProbeAnswer() : new TrackerProbeResult { Supported = true, Probed = false, Note = "no info" };
            return Task.FromResult(result);
        }
    };

    private BaseItem? FindItem(string path, bool folder)
    {
        if (folder)
        {
            return path.StartsWith(Path.Combine(Config.MediaRootPath, "shows"), StringComparison.Ordinal) ? _series : null;
        }

        if (!path.StartsWith(MoviesRoot, StringComparison.Ordinal))
        {
            return null;
        }

        var name = Path.GetFileName(Path.GetDirectoryName(path)) ?? "Movie";
        var year = System.Text.RegularExpressions.Regex.Match(name, @"\((\d{4})\)");
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Id = Guid.NewGuid(),
            Name = year.Success ? name[..year.Index].Trim() : name,
            Path = path,
            ProductionYear = year.Success ? int.Parse(year.Groups[1].Value) : null
        };
        MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(movie, MediaBrowser.Model.Entities.MetadataProvider.Imdb, MovieImdb);
        MediaBrowser.Model.Entities.ProviderIdsExtensions.SetProviderId(movie, MediaBrowser.Model.Entities.MetadataProvider.Tmdb, MovieTmdb.ToString());
        return movie;
    }

    public long Unix(DateTime at) => new DateTimeOffset(at, TimeSpan.Zero).ToUnixTimeSeconds();

    public static string Hash(string seed) => TorrentMetadata.Read(Encoding.UTF8.GetBytes("d4:infod6:lengthi1e4:name" + seed.Length + ":" + seed + "ee"))!.Hash;

    /// <summary>The tracker said "no" for the first time seven hours ago (state written before the run), so that the list's answer of now is the second one.</summary>
    public void PreFail(string hash)
    {
        var path = Path.Combine(Root, "data", "torr2jelly-stale.json");
        var items = new List<StaleEntryDto>();
        if (File.Exists(path)) items = JsonSerializer.Deserialize<StateShell>(File.ReadAllText(path))!.Items;
        items.Add(new StaleEntryDto { Hash = hash, State = "ok", TrackerVerdict = "unregistered", TrackerFails = 1, TrackerFirstFailUtc = Now.AddHours(-7), TrackerAtUtc = Now.AddHours(-7) });
        File.WriteAllText(path, JsonSerializer.Serialize(new StateShell { Items = items }));
    }

    private sealed class StateShell { public List<StaleEntryDto> Items { get; set; } = new(); }

    public TorrTrackerStatus Tracker(int fails, string error = "Torrent not registered with this tracker.", DateTime? at = null) =>
        new() { Host = "tracker.example", Ok = false, Error = error, Fails = fails, At = Unix(at ?? Now) };

    // ------------------------------------------------------------------------------------------------ the library

    public static byte[] MovieBytes(string fileName, long length) =>
        Encoding.UTF8.GetBytes("d4:infod6:lengthi" + length + "e4:name" + Encoding.UTF8.GetByteCount(fileName) + ":" + fileName + "ee");

    /// <summary>A single-file movie torrent, in the engine and in the library. The torrent was added three days ago.</summary>
    public async Task<(string Hash, string Strm)> AddMovie(string fileName, long length, string title)
    {
        var bytes = MovieBytes(fileName, length);
        var meta = TorrentMetadata.Read(bytes)!;
        Bytes[meta.Hash] = bytes;
        Server[meta.Hash] = new Held { Title = title, Category = "Movies", Files = meta.Files, Size = length, Added = Now.AddDays(-3) };
        var result = await Engine.SyncTorrentAsync(Torrent(meta.Hash), "Movies", forceCategory: true);
        if (!result.Success) throw new Exception("fixture: the movie was not placed: " + result.ErrorMessage);
        return (meta.Hash, Engine.GetManifestEntry(meta.Hash)!.AllFiles().Single());
    }

    /// <summary>A torrent of several files placed as movies (a pack), for the engine's refusal.</summary>
    public async Task<string> AddMoviePack(string title, params (string Name, long Length)[] files)
    {
        var sb = new StringBuilder();
        foreach (var (name, length) in files) sb.Append("d6:lengthi").Append(length).Append("e4:pathl").Append(name.Length).Append(':').Append(name).Append("ee");
        var bytes = Encoding.UTF8.GetBytes("d4:infod5:filesl" + sb + "e4:name" + title.Length + ":" + title + "ee");
        var meta = TorrentMetadata.Read(bytes)!;
        Bytes[meta.Hash] = bytes;
        Server[meta.Hash] = new Held { Title = title, Category = "Movies", Files = meta.Files, Size = files.Sum(f => f.Length), Added = Now.AddDays(-3) };
        var result = await Engine.SyncTorrentAsync(Torrent(meta.Hash), "Movies", forceCategory: true);
        if (!result.Success) throw new Exception("fixture: the pack was not placed: " + result.ErrorMessage);
        return meta.Hash;
    }

    /// <summary>A series torrent in the engine and in the series folder. Returns its hash.</summary>
    public async Task<string> HaveSeries(string seed, string title, int season, int from, int to, long size = 1_000_000_000)
    {
        var bytes = SeriesBytes(seed, (season, from, to));
        var meta = TorrentMetadata.Read(bytes)!;
        Bytes[meta.Hash] = bytes;
        Server[meta.Hash] = new Held { Title = title, Category = "Shows", Files = meta.Files, Size = size, Added = Now.AddDays(-3) };
        var added = await Engine.AddTorrentToSeriesAsync(SeriesDir, Torrent(meta.Hash));
        if (!added.Success) throw new Exception("fixture: the series torrent was not written");
        return meta.Hash;
    }

    public byte[] SeriesBytes(string seed, params (int Season, int From, int To)[] parts)
    {
        var files = new StringBuilder();
        foreach (var (season, from, to) in parts)
        {
            for (var e = from; e <= to; e++)
            {
                var file = $"Show.S{season:D2}E{e:D2}.mkv";
                files.Append("d6:lengthi").Append(EpisodeLength + e).Append("e4:pathl").Append(file.Length).Append(':').Append(file).Append("ee");
            }
        }

        var name = "Show." + seed;
        return Encoding.UTF8.GetBytes("d4:infod5:filesl" + files + "e4:name" + name.Length + ":" + name + "ee");
    }

    /// <summary>Episode file (relative to the series folder) -> the hash it plays.</summary>
    public Dictionary<string, string> Strm() => Directory.GetFiles(SeriesDir, "*.strm", SearchOption.AllDirectories)
        .Where(p => TorrentHash.TryExtractFromStrm(File.ReadAllText(p), out _))
        .ToDictionary(p => Path.GetRelativePath(SeriesDir, p), p => { TorrentHash.TryExtractFromStrm(File.ReadAllText(p), out var h); return h; });

    public static string? HashOf(string strm) => File.Exists(strm) && TorrentHash.TryExtractFromStrm(File.ReadAllText(strm), out var h) ? TorrentHash.Normalize(h) : null;

    public IEnumerable<string> AllStrms() => Directory.GetFiles(Config.MediaRootPath, "*.strm", SearchOption.AllDirectories);

    /// <summary>What the plugin does when it downloads a .torrent from a search: remembers the release's page.</summary>
    public void Grab(string hash, string page, string title, long size, string indexer = "Example")
    {
        var release = new TorrentSearchResult { Indexer = indexer, DetailsUrl = page, Title = title, Size = size, Id = page, IdIsGenerated = false };
        Grabs.Remember(release, TorrentMetadata.Read(Bytes[hash])!, null, size);
    }

    // ------------------------------------------------------------------------------------------------ the indexer

    /// <summary>A release on the indexer; its .torrent is behind the download link. Returns the torrent's hash.</summary>
    public string OfferMovie(string fileName, long fileLength, string title, string? page, long? listedSize = null, bool withHash = false, bool freeleech = true, int seeders = 5, DateTime? published = null, string indexer = "Example", bool ids = true)
        => Offer(MovieBytes(fileName, fileLength), title, page, listedSize ?? fileLength, withHash, freeleech, seeders, published, indexer, ids ? (long?)1234567 : null, ids ? (int?)MovieTmdb : null, null);

    public string OfferSeries(string seed, string title, int season, int from, int to, string? page, long listedSize, bool withHash = false, int seeders = 5, DateTime? published = null, string indexer = "Example")
        => Offer(SeriesBytes(seed, (season, from, to)), title, page, listedSize, withHash, true, seeders, published, indexer, null, null, SeriesTvdb);

    public string OfferSeriesParts(string seed, string title, string? page, long listedSize, DateTime? published, params (int Season, int From, int To)[] parts)
        => Offer(SeriesBytes(seed, parts), title, page, listedSize, false, true, 5, published, "Example", null, null, SeriesTvdb);

    /// <summary>A release of some other title on the same indexer (the answer then shows the indexer is answering).</summary>
    public void OfferFiller(string page, string indexer = "Example")
    {
        var seed = "filler" + _seed++;
        Offers.Add(new { title = "Unrelated Sample (2019) 1080p", size = 1000, seeders = 3, protocol = "torrent", indexer, infoHash = "", downloadUrl = "http://indexer.test/download/" + seed, infoUrl = page, publishDate = Now.AddDays(-400), indexerFlags = new[] { "freeleech" } });
    }

    private string Offer(byte[] bytes, string title, string? page, long size, bool withHash, bool freeleech, int seeders, DateTime? published, string indexer, long? imdb, int? tmdb, int? tvdb)
    {
        var seed = "offer" + _seed++;
        var hash = TorrentMetadata.Read(bytes)!.Hash;
        _torrents[seed] = bytes;
        Offers.Add(new { title, size, seeders, protocol = "torrent", indexer, infoHash = withHash ? hash : "", downloadUrl = "http://indexer.test/download/" + seed, infoUrl = page, publishDate = published, imdbId = imdb, tmdbId = tmdb, tvdbId = tvdb, indexerFlags = freeleech ? new[] { "freeleech" } : Array.Empty<string>() });
        return hash;
    }

    // ------------------------------------------------------------------------------------------------ the engine

    public TorrTorrent Torrent(string hash) => new()
    {
        Hash = hash,
        Title = Server[hash].Title,
        Category = Server[hash].Category,
        Timestamp = Unix(Server[hash].Added),
        TorrentSize = Server[hash].Size,
        FileStats = Server[hash].Files,
        Trackers = Server[hash].Trackers
    };

    public async Task<StaleRunReport> Run(bool force = false) => await Service.RunAsync(force, default);

    public StaleEntryDto Entry(string hash) => Service.Status(all: true).Single(e => TorrentHash.Equal(e.Hash, hash));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri.Host == "indexer.test")
        {
            if (uri.AbsolutePath.StartsWith("/download/"))
            {
                Downloads++;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(_torrents[uri.AbsolutePath["/download/".Length..]]) };
            }

            var query = Uri.UnescapeDataString(uri.Query);
            lock (Searches) Searches.Add(query);
            return Json(Answer != null ? Answer(query) : Offers);
        }

        if (uri.Host == "torznab.example")
        {
            return TorznabResponder?.Invoke() ?? new(HttpStatusCode.ServiceUnavailable);
        }

        if (uri.Host == "torrserver.test")
        {
            if (uri.AbsolutePath == "/torrent/upload")
            {
                Uploads++;
                var form = (MultipartFormDataContent)request.Content!;
                string? Part(string name) => form.FirstOrDefault(p => p.Headers.ContentDisposition?.Name?.Trim('"') == name) is { } part ? part.ReadAsStringAsync(ct).Result : null;
                var file = form.First(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "file");
                var meta = TorrentMetadata.Read(await file.ReadAsByteArrayAsync(ct))!;
                Server[meta.Hash] = new Held { Title = Part("title") ?? meta.Name, Category = Part("category") ?? string.Empty, Files = meta.Files, Size = meta.Files.Sum(f => f.Length), Added = Now };
                if (OnUpload != null) await OnUpload(meta.Hash);
                return Json(Torrent(meta.Hash));
            }

            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var action = doc.RootElement.GetProperty("action").GetString();
            var hash = doc.RootElement.TryGetProperty("hash", out var h) ? h.GetString() ?? "" : "";
            switch (action)
            {
                case "list": return Json(Server.Keys.Select(Torrent).ToArray());
                case "get": return Server.ContainsKey(hash) ? Json(Torrent(hash)) : new(HttpStatusCode.NotFound);
                case "rem": Removed.Add(hash); Server.Remove(hash); return Json(new { });
                case "probe":
                    Probes++;
                    LastProbeBody = doc.RootElement.GetRawText();
                    return ProbeResponder?.Invoke(hash) ?? new(HttpStatusCode.BadRequest) { Content = new StringContent("unknown action: probe") };
                default: return Json(new { });
            }
        }

        throw new Exception("Unexpected network request: " + uri.Host);
    }

    public static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}

public static class StaleReleaseFlowTests
{
    private const string OldMovie = "Sample Movie (2020) 1080p WEB-DL";
    private const string OldFile = "Sample.Movie.2020.1080p.WEB-DL.mkv";
    private const long Gb = 1_000_000_000;

    public static async Task RunAsync(Action<bool, string> check)
    {
        await SeasonReuploaded(check);
        await MovieReuploaded(check);
        await LowerResolutionVersion(check);
        await WorseOnly(check);
        await NoReplacement(check);
        await PlayingAndLimits(check);
        await Probing(check);
        await PageStillThere(check);
        await FreeleechOnlyDrops(check);
        await WatchedByAll(check);
        await EngineReplaceMovie(check);
        await ProbeClient(check);
        await SearchLinks(check);
        await StaleReleaseReviewTests.RunAsync(check);
    }

    // ---------------------------------------------------------------- 3a. a season topic re-uploaded
    private static async Task SeasonReuploaded(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var oldHash = await f.HaveSeries("A", "Example Show (S2E1) (2026) WEB-DL 1080p", 2, 1, 1);
        var e01 = f.Strm().Single().Key;
        var e01Path = Path.Combine(f.SeriesDir, e01);
        var newHash = f.OfferSeries("N", "Example Show (S2E1-3) (2026) WEB-DL 1080p", 2, 1, 3, "https://forum.example/serial-example-show-s2e1-3-2026-t=234567.html", 3 * Gb, published: f.Now.AddDays(-1));

        var first = await f.Run();
        var entry = f.Entry(oldHash);
        check(entry.State == "suspect" && entry.Origin == "known" && entry.ReplacedCount == 1 && !entry.ReplacedExact && !entry.Signals.Contains("tracker_unregistered"), "stale/season: the first run recognises the topic by its name and only suspects");
        check(f.Origins.Get(oldHash) is { Source: ReleaseOrigin.SourceBootstrap } origin && origin.Topics.Single().Key == "forum.example/234567" && origin.Topics[0].Size == f.Server[oldHash].Size, "stale/season: the page is recorded with the torrent's own size");
        check(f.Downloads == 0 && f.Server.ContainsKey(oldHash) && first.Replaced == 0 && StaleFixture.HashOf(e01Path) == oldHash, "stale/season: nothing is downloaded or removed on a suspicion");
        var restarted = f.NewService().Status(all: true).Single();
        check(restarted.State == "suspect" && restarted.ReplacedCount == 1 && restarted.NextCheckUtc == f.Now.AddHours(24), "stale/season: the suspicion survives a restart (state file)");

        f.Now = f.Now.AddHours(25);
        var second = await f.Run();
        entry = f.Entry(oldHash);
        check(entry.State == "replaced" && entry.NewHash == newHash && second.Replaced == 1 && entry.ReplacedUtc == f.Now, "stale/season: the second run, a day later, replaces it");
        check(File.Exists(e01Path) && StaleFixture.HashOf(e01Path) == newHash, "stale/season: the episode's file is the same path, now playing the new hash");
        check(f.Strm().Count == 3 && f.Strm().Values.All(h => h == newHash), "stale/season: the new torrent's other episodes are written too");
        check(!f.Server.ContainsKey(oldHash) && f.Removed.Contains(oldHash, StringComparer.OrdinalIgnoreCase) && f.Server.ContainsKey(newHash), "stale/season: the old torrent is removed from the engine, the new one stays");
        check(f.Downloads == 1 && f.Origins.Get(newHash)?.Topics.Single().Key == "forum.example/234567", "stale/season: one .torrent downloaded, its page recorded for the new torrent");
    }

    // ---------------------------------------------------------------- 3b. a movie's page lists another info-hash
    private static async Task MovieReuploaded(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (oldHash, strm) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
        f.Grab(oldHash, StaleFixture.Page + "200", OldMovie, 4 * Gb);
        check(f.Origins.Get(oldHash) is { Source: ReleaseOrigin.SourceGrab }, "stale/movie: the page was recorded when the torrent was grabbed");
        var newHash = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 50_000_000, OldMovie, StaleFixture.Page + "200", withHash: true, published: f.Now.AddHours(-5));
        var before = f.AllStrms().ToList();
        var oldBefore = f.Engine.GetManifestEntry(oldHash)!;

        var report = await f.Run();
        var entry = f.Entry(oldHash);
        check(entry.State == "replaced" && entry.NewHash == newHash && report.Replaced == 1 && entry.ReplacedExact, "stale/movie: one run is enough when the page lists another info-hash");
        check(File.Exists(strm) && StaleFixture.HashOf(strm) == newHash && f.AllStrms().Count() == before.Count, "stale/movie: the same .strm plays the new hash, no second file");
        var manifest = f.Engine.GetManifestEntry(newHash);
        check(manifest != null && oldBefore.Kind == ManifestEntry.KindMovie && manifest.Kind == oldBefore.Kind && manifest.Dir == oldBefore.Dir && manifest.StrmPath == oldBefore.StrmPath && manifest.AddedBy == StrmEngine.AddedByStaleReplace && f.Engine.GetManifestEntry(oldHash) == null,
            "stale/movie: the new hash takes over the old placement with its kind (a movie stays a movie), the old one is forgotten");
        check(!f.Server.ContainsKey(oldHash) && f.Removed.Contains(oldHash, StringComparer.OrdinalIgnoreCase) && f.Server.ContainsKey(newHash), "stale/movie: the old torrent is removed from the engine");
        check(f.Origins.Get(newHash)?.Topics.Single().Key == "tracker.example/200", "stale/movie: the new torrent keeps the page");
    }

    // ---------------------------------------------------------------- 3c. a lower resolution is one more version
    private static async Task LowerResolutionVersion(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.2160p.WEB-DL.mkv", 9 * Gb, "Sample Movie (2020) 2160p WEB-DL");
        f.Server[oldHash].Trackers = new() { f.Tracker(1, at: f.Now.AddHours(-7)) };
        var lower = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.UKR.mkv", 3 * Gb, "Sample Movie (2020) 1080p WEB-DL UKR", StaleFixture.Page + "300", withHash: true);
        f.ProbeAnswer = () => new TrackerProbeResult { Supported = true, Probed = true, Trackers = new() { f.Tracker(2) } };

        var report = await f.Run();
        var entry = f.Entry(oldHash);
        check(f.ProbeHookCalls == 1 && report.Probed == 1 && entry.TrackerVerdict == "unregistered" && entry.TrackerFails == 2, "stale/version: the tracker said it once, the probe confirms it");
        check(entry.State == "version_added" && entry.NewHash == lower && report.VersionsAdded == 1, "stale/version: a lower resolution with Ukrainian audio is added as a version");
        check(f.Server.ContainsKey(oldHash) && f.Server.ContainsKey(lower) && StaleFixture.HashOf(strm) == oldHash && f.Removed.Count == 0, "stale/version: the old torrent stays while the new version is not yet seen by the engine's list");
        check(f.Engine.GetManifestEntry(lower) is { } added && added.Kind == ManifestEntry.KindAlternate && added.AllFiles().All(File.Exists) && f.Engine.GetManifestEntry(oldHash) != null, "stale/version: the version is registered next to the old one");

        f.Now = f.Now.AddHours(25);
        var again = await f.Run();
        entry = f.Entry(oldHash);
        check(f.ProbeHookCalls == 2 && entry.State == "replaced" && again.Replaced == 1, "stale/version: the next run, the probe still says unregistered (fails 2), retires the old version");
        check(!File.Exists(strm) && f.Engine.GetManifestEntry(oldHash) == null && !f.Server.ContainsKey(oldHash) && f.Removed.Contains(oldHash, StringComparer.OrdinalIgnoreCase), "stale/version: the old version's file and torrent are gone");
        check(f.Server.ContainsKey(lower) && f.Engine.GetManifestEntry(lower)!.AllFiles().All(File.Exists), "stale/version: the new version stays");
    }

    // ---------------------------------------------------------------- 3d. the audio language is not weighed
    private static async Task WorseOnly(Action<bool, string> check)
    {
        // The old torrent had Ukrainian audio, the replacement does not: it is taken in place when the picture is as good,
        // whatever the profile's language setting says.
        using (var f = new StaleFixture())
        {
            f.Config.PreferredAudioLanguage = "uk"; f.Config.PreferredAudioMode = "required";
            var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.UKR.mkv", 4 * Gb, OldMovie + " UKR");
            f.PreFail(oldHash);
            f.Server[oldHash].Trackers = new() { f.Tracker(2) };
            var other = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.ENG.mkv", 4 * Gb, OldMovie + " ENG", StaleFixture.Page + "400", withHash: true);

            await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "replaced" && entry.NewHash == other && StaleFixture.HashOf(strm) == other, "stale/language: a replacement without Ukrainian audio takes the place of one with it (even with 'required' in the settings)");
            check(!f.Server.ContainsKey(oldHash) && f.Server.ContainsKey(other) && !entry.Candidates.Any(c => c.Rejection is "worse_no_ukrainian" or "no_preferred_audio"), "stale/language: the language is no reason to refuse a candidate");
        }

        // A worse picture is a version next to it, language or not.
        using (var f = new StaleFixture())
        {
            var (oldHash, strm) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.UKR.mkv", 4 * Gb, OldMovie + " UKR");
            f.PreFail(oldHash);
            f.Server[oldHash].Trackers = new() { f.Tracker(2) };
            var lower = f.OfferMovie("Sample.Movie.2020.720p.WEB-DL.mkv", 2 * Gb, "Sample Movie (2020) 720p WEB-DL", StaleFixture.Page + "401", withHash: true);
            await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "version_added" && entry.NewHash == lower && StaleFixture.HashOf(strm) == oldHash && f.Removed.Count == 0, "stale/language: a worse picture without Ukrainian audio is added as a version, the old one stays");
        }

        // A candidate with Ukrainian audio has no advantage over the same one without: the seeders decide.
        using (var f = new StaleFixture())
        {
            var (oldHash, _) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
            f.PreFail(oldHash);
            f.Server[oldHash].Trackers = new() { f.Tracker(2) };
            var ukr = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.UKR.mkv", 4 * Gb + 10, OldMovie + " UKR", StaleFixture.Page + "402", withHash: true, seeders: 5);
            var plain = f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.ENG.mkv", 4 * Gb + 20, OldMovie + " ENG", StaleFixture.Page + "403", withHash: true, seeders: 9);
            await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "replaced" && entry.NewHash == plain && f.Downloads == 1, "stale/language: the same picture with Ukrainian audio does not beat one with more seeders");
            var scores = entry.Candidates.ToDictionary(c => c.Title, c => c.Score ?? 0);
            check(Math.Abs(scores[OldMovie + " UKR"] - scores[OldMovie + " ENG"]) < 50, "stale/language: the scores differ by no language bonus (the normal profile adds 100)");
        }

        // A state kept by the earlier build is looked for again.
        using (var f = new StaleFixture())
        {
            var hash = StaleFixture.Hash("kept");
            File.WriteAllText(Path.Combine(f.Root, "data", "torr2jelly-stale.json"), "{\"Items\":[{\"Hash\":\"" + hash + "\",\"Name\":\"Sample Movie\",\"State\":\"worse_only\"},{\"Hash\":\"" + StaleFixture.Hash("other") + "\",\"State\":\"stale\"}]}");
            var states = f.NewService().Status(all: true).ToDictionary(e => e.Hash, e => e.State);
            check(states[hash] == "no_replacement" && states[StaleFixture.Hash("other")] == "stale", "stale/language: a stored 'worse_only' becomes 'no_replacement' when the state is loaded");
        }

        // The profile without the language keeps the rest.
        var cfg = new PluginConfiguration { PreferredAudioLanguage = "uk", PreferredAudioMode = "required", QualityMaxResolution = 1080, QualityHdrPreference = "prefer", QualityRejectDolbyVisionWithoutHdr = true, QualityMinMovieSizeMb = 100, QualityMaxMovieSizeMb = 5000, QualityMaxEpisodeSizeMb = 800 };
        var profile = QualityProfile.FromConfig(cfg);
        var bare = profile.WithoutLanguage();
        check(bare.AudioLanguage == "" && bare.MaxResolution == profile.MaxResolution && bare.Hdr == profile.Hdr && bare.RejectDolbyVisionWithoutHdr == profile.RejectDolbyVisionWithoutHdr
              && bare.MinMovieBytes == profile.MinMovieBytes && bare.MaxMovieBytes == profile.MaxMovieBytes && bare.MaxEpisodeBytes == profile.MaxEpisodeBytes && profile.AudioMode == "required" && profile.AudioLanguage == "uk",
            "WithoutLanguage: only the language is dropped, every other field is copied, the original is untouched");
        TorrentSearchResult R(string title, long size = 0) => new() { Title = title, Size = size, Seeders = 5, DownloadUrl = "http://x/y", IsFreeleech = true };
        check(!profile.Evaluate(R("Sample Movie 1080p"), false).Accepted && bare.Evaluate(R("Sample Movie 1080p"), false).Accepted, "WithoutLanguage: 'required' no longer refuses a release without Ukrainian audio");
        check(bare.Evaluate(R("Sample Movie 2160p UKR"), false).Rejection == "resolution_too_high" && bare.Evaluate(R("Sample Movie 1080p DV"), false).Rejection == "dv_without_hdr" && bare.Evaluate(R("Sample Movie 1080p", 9000L * 1024 * 1024), false).Rejection == "too_large", "WithoutLanguage: the picture rules still apply");
        double Score(QualityProfile p, string title) { var r = R(title); return p.Score(r, ReleaseLabels.Parse(r)); }
        check(Score(bare, "Sample Movie 1080p UKR") == Score(bare, "Sample Movie 1080p") && Score(QualityProfile.FromConfig(new PluginConfiguration { PreferredAudioLanguage = "uk" }), "Sample Movie 1080p UKR") > Score(QualityProfile.FromConfig(new PluginConfiguration { PreferredAudioLanguage = "uk" }), "Sample Movie 1080p") + 50,
            "WithoutLanguage: Ukrainian audio adds nothing to the score (the normal profile gives it a large bonus)");
    }

    // ---------------------------------------------------------------- 3e. nothing to replace it with
    private static async Task NoReplacement(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (oldHash, strm) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
        f.PreFail(oldHash);
        f.Server[oldHash].Trackers = new() { f.Tracker(3, "Torrent frozen and cannot be downloaded") };

        await f.Run();
        var entry = f.Entry(oldHash);
        check(entry.State == "no_replacement" && entry.TrackerVerdict == "frozen" && entry.Signals.Contains("tracker_frozen"), "stale/none: no candidates is no_replacement");
        check(f.Downloads == 0 && f.Removed.Count == 0 && File.Exists(strm) && f.Server.ContainsKey(oldHash) && f.Engine.GetManifestEntry(oldHash) != null, "stale/none: nothing is deleted");
        check(entry.NextCheckUtc == f.Now.AddHours(24), "stale/none: it is looked at again in a day");
    }

    // ---------------------------------------------------------------- 3f, 3g. playing, limits
    private static async Task PlayingAndLimits(Action<bool, string> check)
    {
        using (var f = new StaleFixture())
        {
            var (oldHash, strm) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
            f.PreFail(oldHash);
            f.Server[oldHash].Trackers = new() { f.Tracker(2) };
            f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 1, OldMovie, StaleFixture.Page + "500", withHash: true);
            f.Playing.Add(oldHash);
            await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "stale" && entry.Message!.Contains("відтворюється") && f.Downloads == 0 && f.Removed.Count == 0 && StaleFixture.HashOf(strm) == oldHash, "stale/playing: a torrent that is being played is not replaced");
            check(f.ProbeHookCalls == 0, "stale/playing: nor probed");
            f.Playing.Clear();
            f.Now = f.Now.AddHours(2);
            await f.Run();
            check(f.Entry(oldHash).State == "replaced" && f.Downloads == 1, "stale/playing: replaced in a later run once it is not played");
        }

        using (var f = new StaleFixture())
        {
            f.Config.StaleReplacementsPerRun = 0;
            var (oldHash, strm) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
            f.PreFail(oldHash);
            f.Server[oldHash].Trackers = new() { f.Tracker(2) };
            f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 1, OldMovie, StaleFixture.Page + "500", withHash: true);
            await f.Run();
            var entry = f.Entry(oldHash);
            check(entry.State == "stale" && entry.Message!.Contains("вимкнено") && f.Downloads == 0 && f.Removed.Count == 0 && StaleFixture.HashOf(strm) == oldHash, "stale/limit: with zero replacements per run it only notices");
        }

        using (var f = new StaleFixture())
        {
            f.Config.StaleReplacementsPerRun = 1;
            var (a, strmA) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
            var (b, strmB) = await f.AddMovie("Second.Sample.2021.1080p.WEB-DL.mkv", 3 * Gb, "Second Sample (2021) 1080p WEB-DL");
            f.PreFail(a);
            f.Server[a].Trackers = new() { f.Tracker(2) };
            f.PreFail(b);
            f.Server[b].Trackers = new() { f.Tracker(2) };
            f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 1, OldMovie, StaleFixture.Page + "500", withHash: true);
            f.OfferMovie("Second.Sample.2021.1080p.WEB-DL.v2.mkv", 3 * Gb + 1, "Second Sample (2021) 1080p WEB-DL", StaleFixture.Page + "501", withHash: true);
            await f.Run();
            var states = new[] { f.Entry(a).State, f.Entry(b).State };
            check(states.Count(s => s == "replaced") == 1 && f.Downloads <= 2, "stale/limit: one replacement per run at most (" + string.Join(",", states) + ")");
        }
    }

    // ---------------------------------------------------------------- 3h. the engine's probe
    private static async Task Probing(Action<bool, string> check)
    {
        async Task<(StaleFixture F, string A, string B)> Setup()
        {
            var f = new StaleFixture();
            var (a, _) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
            var (b, _) = await f.AddMovie("Second.Sample.2021.1080p.WEB-DL.mkv", 3 * Gb, "Second Sample (2021) 1080p WEB-DL");
            f.Server[a].Trackers = new() { f.Tracker(1) };
            f.Server[b].Trackers = new() { f.Tracker(1) };
            return (f, a, b);
        }

        {
            var (f, a, b) = await Setup();
            using (f)
            {
                f.ProbeAnswer = () => new TrackerProbeResult { Supported = false };
                await f.Run();
                check(f.ProbeHookCalls == 1, "probe: an engine that does not know the probe is asked once in a run");
                f.Now = f.Now.AddHours(2);
                await f.Run();
                check(f.ProbeHookCalls == 1, "probe: and not again for a day");
                f.Now = f.Now.AddHours(25);
                await f.Run();
                check(f.ProbeHookCalls == 2, "probe: after a day it is asked once more");
                check(f.Entry(a).State == "suspect" && f.Entry(b).State == "suspect", "probe: without the probe a single tracker answer stays a suspicion");
            }
        }

        {
            var (f, a, b) = await Setup();
            using (f)
            {
                f.ProbeAnswer = () => new TrackerProbeResult { Supported = true, Note = "network down" };
                await f.Run();
                check(f.ProbeHookCalls == 1 && f.Entry(a).LastProbeUtc == null && f.Entry(b).LastProbeUtc == null, "probe: 'network down' stops the probing of the run and records nothing");
            }
        }

        {
            var (f, a, b) = await Setup();
            using (f)
            {
                f.ProbeAnswer = () => new TrackerProbeResult { Supported = true, Note = "active" };
                await f.Run();
                check(f.ProbeHookCalls == 2 && f.Entry(a).LastProbeUtc == null && f.Entry(a).TrackerFails == 1, "probe: a torrent that is active is skipped, the next one is probed");
            }
        }

        {
            var (f, a, b) = await Setup();
            using (f)
            {
                f.ProbeAnswer = () => new TrackerProbeResult { Supported = true, NotFound = true };
                await f.Run();
                check(f.ProbeHookCalls == 2, "probe: a torrent the engine does not have is skipped too");
            }
        }

        {
            var (f, a, _) = await Setup();
            using (f)
            {
                f.ProbeAnswer = () => null;
                await f.Run();
                check(f.ProbeHookCalls == 1, "probe: an engine that cannot be asked ends the probing of the run");
            }
        }
    }

    // ---------------------------------------------------------------- 3i. the page is there
    private static async Task PageStillThere(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (hash, _) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
        f.Grab(hash, StaleFixture.Page + "600", OldMovie, 4 * Gb);
        f.OfferFiller("https://tracker.example/t9001");

        await f.Run();
        var entry = f.Entry(hash);
        check(entry.State == "suspect" && entry.MissingCount == 1 && entry.MissingSinceUtc == f.Now && entry.Signals.Contains("missing"), "stale/page: a page missing from an answer that would show it is one weak signal");

        f.Now = f.Now.AddHours(25);
        f.Offers.Clear();
        f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb, OldMovie, StaleFixture.Page + "600", seeders: 4);
        await f.Run();
        entry = f.Entry(hash);
        check(entry.State == "ok" && entry.MissingCount == 0 && entry.MissingSinceUtc == null && entry.ReplacedCount == 0 && entry.LastSeenSeeders == 4 && entry.LastSeenUtc == f.Now && entry.Message == null, "stale/page: the page lists the same torrent again: ok, the counters are reset");
        check(f.Downloads == 0 && f.Removed.Count == 0, "stale/page: nothing is touched");
    }

    // ---------------------------------------------------------------- 3j. a page that is no longer freeleech
    private static async Task FreeleechOnlyDrops(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        f.Config.FreeleechOnly = true;
        var (hash, _) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
        f.Grab(hash, StaleFixture.Page + "700", OldMovie, 4 * Gb);
        f.OfferFiller("https://tracker.example/t9002");
        f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.mkv", 4 * Gb, OldMovie, StaleFixture.Page + "700", freeleech: false, seeders: 6);

        await f.Run();
        var entry = f.Entry(hash);
        check(entry.MissingCount == 0 && entry.State == "ok" && entry.LastSeenUtc == f.Now && entry.LastSeenSeeders == 6, "stale/freeleech: a page that is only listed as not freeleech is seen, not missing");
        f.Now = f.Now.AddHours(25);
        await f.Run();
        check(f.Entry(hash).MissingCount == 0 && f.Entry(hash).State == "ok", "stale/freeleech: and so on the next run");
    }

    private static async Task WatchedByAll(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        f.Service.IsPlayedByAll = _ => true;
        var (hash, strm) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
        f.PreFail(hash);
        f.Server[hash].Trackers = new() { f.Tracker(2) };
        f.OfferMovie("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 4 * Gb + 1, OldMovie, StaleFixture.Page + "800", withHash: true);
        await f.Run();
        var entry = f.Entry(hash);
        check(entry.State == "watched" && f.Downloads == 0 && f.Removed.Count == 0 && StaleFixture.HashOf(strm) == hash && entry.NextCheckUtc == f.Now.AddDays(7), "stale/watched: a stale torrent everybody watched is not replaced; looked at again in a week");
    }

    // ---------------------------------------------------------------- 4. StrmEngine.ReplaceMovieStreamAsync
    private static async Task EngineReplaceMovie(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var (oldHash, strm) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
        var oldEntryJson = JsonSerializer.Serialize(f.Engine.GetManifestEntry(oldHash));
        var oldText = File.ReadAllText(strm);
        var oldBefore = f.Engine.GetManifestEntry(oldHash)!;

        TorrTorrent Fresh(string file, long length, out string hash)
        {
            var bytes = StaleFixture.MovieBytes(file, length);
            var meta = TorrentMetadata.Read(bytes)!;
            hash = meta.Hash;
            return new TorrTorrent { Hash = meta.Hash, Title = file, FileStats = meta.Files };
        }

        // refusals leave everything as it was
        var twoFiles = await f.AddMoviePack("Sample Pack 2005", ("Film.A.2005.mkv", Gb), ("Film.B.2006.mkv", Gb));
        var packFiles = f.Engine.GetManifestEntry(twoFiles)!.AllFiles().ToList();
        var packBefore = packFiles.ToDictionary(p => p, File.ReadAllText);
        var other = Fresh("Sample.Movie.2020.1080p.WEB-DL.v2.mkv", 5 * Gb, out var otherHash);
        var refusal = await f.Engine.ReplaceMovieStreamAsync(twoFiles, other, other.FileStats![0].Id, "x");
        check(packFiles.Count == 2 && !refusal.Success && refusal.ErrorMessage!.Contains("more than one file") && packBefore.All(kv => File.ReadAllText(kv.Key) == kv.Value) && f.Engine.GetManifestEntry(twoFiles) != null && f.Engine.GetManifestEntry(otherHash) == null,
            "replace movie: refused when the old torrent plays several files, nothing changed");

        var (placedHash, _) = await f.AddMovie("Sample.Movie.2020.1080p.WEB-DL.v3.mkv", 6 * Gb, OldMovie + " v3");
        var placed = f.Server[placedHash];
        var refused = await f.Engine.ReplaceMovieStreamAsync(oldHash, f.Torrent(placedHash), placed.Files[0].Id, "x");
        check(!refused.Success && refused.ErrorMessage!.Contains("already placed") && File.ReadAllText(strm) == oldText && JsonSerializer.Serialize(f.Engine.GetManifestEntry(oldHash)) == oldEntryJson, "replace movie: refused when the new torrent is already in the library, nothing changed");

        var same = await f.Engine.ReplaceMovieStreamAsync(oldHash, f.Torrent(oldHash), f.Server[oldHash].Files[0].Id, "x");
        check(!same.Success && same.ErrorMessage == "invalid torrent hash", "replace movie: refused for the same hash");
        var missingFile = await f.Engine.ReplaceMovieStreamAsync(oldHash, other, 99, "x");
        check(!missingFile.Success && missingFile.ErrorMessage!.Contains("file list") && File.ReadAllText(strm) == oldText, "replace movie: refused when the movie file is not in the new torrent");
        var unknown = await f.Engine.ReplaceMovieStreamAsync(StaleFixture.Hash("unknown"), other, other.FileStats![0].Id, "x");
        check(!unknown.Success && unknown.ErrorMessage!.Contains("not placed as a movie"), "replace movie: refused for a torrent the library does not hold");
        var seriesHash = await f.HaveSeries("S", "Example Show (S1E1) (2026) WEB-DL 1080p", 1, 1, 1);
        var series = await f.Engine.ReplaceMovieStreamAsync(seriesHash, other, other.FileStats![0].Id, "x");
        check(!series.Success && series.ErrorMessage!.Contains("not placed as a movie") && f.Engine.GetManifestEntry(otherHash) == null, "replace movie: refused for a series torrent");

        var strmsBefore = f.AllStrms().OrderBy(x => x).ToList();
        var done = await f.Engine.ReplaceMovieStreamAsync(oldHash, other, other.FileStats![0].Id, "Sample Movie (2020) 1080p WEB-DL v2", default, "test-by");
        var after = f.Engine.GetManifestEntry(otherHash);
        check(done.Success && done.StrmFilePath == strm && done.TorrentHash == otherHash, "replace movie: success reports the same .strm");
        check(File.Exists(strm) && File.ReadAllText(strm).Contains(otherHash, StringComparison.OrdinalIgnoreCase) && File.ReadAllText(strm).Contains("index=" + other.FileStats![0].Id) && !File.ReadAllText(strm).Contains(oldHash, StringComparison.OrdinalIgnoreCase), "replace movie: the file is rewritten in place for the new hash and file");
        check(after != null && oldBefore.Kind == ManifestEntry.KindMovie && after.Kind == oldBefore.Kind && after.StrmPath == oldBefore.StrmPath && after.Dir == oldBefore.Dir && after.Category == oldBefore.Category && after.ItemId == oldBefore.ItemId
              && after.TmdbId == oldBefore.TmdbId && after.ImdbId == oldBefore.ImdbId && after.AddedBy == "test-by" && after.Title == "Sample Movie (2020) 1080p WEB-DL v2" && after.AllFiles().Single() == strm,
            "replace movie: the manifest holds the new hash with the old placement's kind, dir, category and ids; the title, AddedBy and file are the new ones");
        check(after!.Files.Keys.Single() == other.FileStats![0].Id.ToString() && after.Sources.Values.Single() == other.FileStats[0].Path, "replace movie: Files and Sources are the new torrent's");
        check(f.Engine.GetManifestEntry(oldHash) == null && f.Server.ContainsKey(oldHash), "replace movie: the old placement is forgotten; the engine's torrent is the caller's to remove");
        check(f.AllStrms().OrderBy(x => x).SequenceEqual(strmsBefore), "replace movie: no .strm is added or removed");
    }

    // ---------------------------------------------------------------- 5. the engine's probe client
    private static async Task ProbeClient(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        var hash = StaleFixture.Hash("client");
        HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        f.ProbeResponder = _ => Reply(HttpStatusCode.BadRequest, "{\"error\":\"unknown action: probe\"}");
        var unsupported = await f.Client.ProbeTrackersAsync(hash);
        check(unsupported is { Supported: false, NotFound: false } && f.LastProbeBody!.Contains("\"action\":\"probe\"") && f.LastProbeBody.Contains(hash), "probe client: 400 'unknown action' is an engine without the probe; the request is {action:probe, hash}");
        f.ProbeResponder = _ => Reply(HttpStatusCode.NotFound, "");
        check(await f.Client.ProbeTrackersAsync(hash) is { NotFound: true, Supported: true }, "probe client: 404 is a torrent the engine does not have");
        f.ProbeResponder = _ => Reply(HttpStatusCode.BadRequest, "{\"error\":\"bad hash\"}");
        check(await f.Client.ProbeTrackersAsync(hash) == null, "probe client: another 400 is an engine in trouble (null)");
        f.ProbeResponder = _ => Reply(HttpStatusCode.InternalServerError, "oops");
        check(await f.Client.ProbeTrackersAsync(hash) == null, "probe client: 500 is null");

        f.ProbeResponder = _ => Reply(HttpStatusCode.OK, "{\"probed\":true,\"retry_after\":0,\"note\":\"\",\"trackers\":[{\"host\":\"tracker.example\",\"tier\":0,\"ok\":false,\"error\":\"Torrent not registered with this tracker.\",\"at\":1700000000,\"fails\":2,\"seeders\":0,\"leechers\":0,\"lastOk\":1699990000},{\"host\":\"other.example\",\"ok\":true,\"at\":1700000001,\"seeders\":4,\"leechers\":1}]}");
        var ok = await f.Client.ProbeTrackersAsync(hash);
        check(ok is { Supported: true, NotFound: false, Probed: true } && ok.Trackers!.Count == 2, "probe client: 200 parses probed and the trackers");
        var first = ok!.Trackers![0];
        check(first.Host == "tracker.example" && !first.Ok && first.Error == "Torrent not registered with this tracker." && first.At == 1700000000 && first.Fails == 2 && first.LastOk == 1699990000 && ok.Trackers[1].Ok && ok.Trackers[1].Seeders == 4, "probe client: each tracker's fields are read");
        f.ProbeResponder = _ => Reply(HttpStatusCode.OK, "{\"probed\":false,\"retry_after\":120,\"note\":\"too soon\"}");
        var soon = await f.Client.ProbeTrackersAsync(hash);
        check(soon is { Probed: false, RetryAfter: 120, Note: "too soon" } && soon.Trackers == null, "probe client: retry_after and note are read");
        f.ProbeResponder = _ => Reply(HttpStatusCode.OK, "{\"probed\":false,\"note\":\"active\"}");
        check((await f.Client.ProbeTrackersAsync(hash))?.Note == "active", "probe client: note 'active'");

        // trackers in the list
        var (listed, _) = await f.AddMovie(OldFile, 4 * Gb, OldMovie);
        f.Server[listed].Trackers = new() { f.Tracker(2, at: new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc)) };
        var (plain, _) = await f.AddMovie("Second.Sample.2021.1080p.WEB-DL.mkv", 3 * Gb, "Second Sample (2021) 1080p WEB-DL");
        var list = await f.Client.ListTorrentsAsync(default);
        var withTrackers = list!.Single(t => TorrentHash.Equal(t.Hash, listed));
        check(withTrackers.Trackers is { Count: 1 } && withTrackers.Trackers[0].Host == "tracker.example" && withTrackers.Trackers[0].Fails == 2 && withTrackers.Trackers[0].Error!.Contains("not registered") && withTrackers.Trackers[0].At == f.Unix(new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc)),
            "list: the 'trackers' field is read into TorrTorrent.Trackers");
        check(list!.Single(t => TorrentHash.Equal(t.Hash, plain)).Trackers == null, "list: a torrent without the field has no trackers (TorrServer)");
    }

    // ---------------------------------------------------------------- 6. what the search gives
    private static async Task SearchLinks(Action<bool, string> check)
    {
        using var f = new StaleFixture();
        f.Offers.Add(new { title = "Example Show (S2E1) (2026) WEB-DL 1080p", size = Gb, seeders = 4, protocol = "torrent", indexer = "Example", infoHash = "", downloadUrl = "http://indexer.test/download/x", guid = "http://indexer.test/guid/1", infoUrl = "https://tracker.example/t123456?apikey=SECRETKEY&passkey=SECRETPASS#post", indexerFlags = new[] { "freeleech" } });
        f.Offers.Add(new { title = "Sample Movie (2020) 1080p", size = Gb, seeders = 4, protocol = "torrent", indexer = "Example", infoHash = "", downloadUrl = "http://indexer.test/download/y", infoUrl = (string?)null, indexerFlags = new[] { "freeleech" } });
        var prowlarr = await new ProwlarrSearchProvider(NullLogger<ProwlarrSearchProvider>.Instance, f).SearchAsync("Example Show");
        var withLink = prowlarr.Single(r => r.Title.StartsWith("Example Show", StringComparison.Ordinal));
        check(withLink.DetailsUrl == "https://tracker.example/t123456", "search/prowlarr: infoUrl becomes DetailsUrl, cleaned of keys and fragment");
        check(prowlarr.Single(r => r.Title.StartsWith("Sample Movie", StringComparison.Ordinal)).DetailsUrl == null, "search/prowlarr: no infoUrl, no DetailsUrl");
        var json = JsonSerializer.Serialize(withLink);
        check(!json.Contains("DetailsUrl", StringComparison.OrdinalIgnoreCase) && !json.Contains("tracker.example") && !json.Contains("SECRET"), "search: DetailsUrl is never serialised");

        f.Config.EnableProwlarr = false; f.Config.EnableTorznab = true;
        f.Config.TorznabUrl = "http://torznab.example/api"; f.Config.TorznabApiKey = "test";
        f.TorznabResponder = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent("<rss xmlns:torznab='http://torznab.com/schemas/2015/feed'><channel><item><title>Example Show (S2E1) (2026) WEB-DL 1080p</title><comments>https://tracker.example/t123456?passkey=SECRETPASS#c</comments><enclosure url='http://torznab.example/dl/1' length='1000000000' type='application/x-bittorrent'/><torznab:attr name='seeders' value='4'/><torznab:attr name='downloadvolumefactor' value='0'/></item></channel></rss>", Encoding.UTF8, "application/xml")
        };
        var torznab = await new TorznabSearchProvider(NullLogger<TorznabSearchProvider>.Instance, f).SearchAsync("Example Show");
        check(torznab.Count == 1 && torznab[0].DetailsUrl == "https://tracker.example/t123456", "search/torznab: <comments> becomes DetailsUrl, cleaned");
        check(ReleaseOrigins.TopicKeyOf(torznab[0]) == "tracker.example/123456" && ReleaseOrigins.TopicKeyOf(withLink) == ReleaseOrigins.TopicKeyOf(torznab[0]), "search: both providers give the same page key");
    }
}
