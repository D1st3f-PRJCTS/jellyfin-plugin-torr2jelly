using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// A StrmEngine on a temporary folder: a media root with three categories (Movies, Shows, Kids), library locations the
/// test can set, a monitor that records what Jellyfin was told, and no network (every request throws).
/// </summary>
public sealed class LibFixture : HttpMessageHandler, IHttpClientFactory, IDisposable
{
    public readonly string Root = Path.Combine(Path.GetTempPath(), "t2j-libcore-" + Guid.NewGuid().ToString("N"));
    public readonly string Media;
    public readonly string Data;
    public readonly PluginConfiguration Config;
    public readonly IApplicationPaths Paths;
    public readonly ILibraryManager Lib;
    public readonly ILibraryMonitor Monitor;
    public StrmEngine Engine;
    public readonly List<string> LibraryFolders = new();
    public readonly List<string> Notified = new();

    /// <summary>Counts every read of the library locations; the hook is called with the new count.</summary>
    public int LibraryCalls;
    public Action<int>? OnLibraryCall;

    private readonly TorrServerDaemonManager _daemon;

    public const string StreamBase = "http://torrserver.test";

    public HttpClient CreateClient(string name) => new(this, false);

    public LibFixture()
    {
        Media = Path.Combine(Root, "media");
        Data = Path.Combine(Root, "data");
        Directory.CreateDirectory(Media);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Root, "config"));

        Paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)Paths).Handler = (m, _) => m.Name.StartsWith("get_", StringComparison.Ordinal) ? m.Name switch
        {
            "get_DataPath" => Data,
            "get_ConfigurationDirectoryPath" or "get_PluginConfigurationsPath" => Path.Combine(Root, "config"),
            "get_ProgramDataPath" => Path.Combine(Root, "programdata"),
            "get_CachePath" => Path.Combine(Root, "cache"),
            "get_LogDirectoryPath" => Path.Combine(Root, "log"),
            "get_PluginsPath" => Path.Combine(Root, "plugins"),
            _ => Path.Combine(Root, "other")
        } : null;

        var plugin = new Plugin(Paths, DispatchProxy.Create<IXmlSerializer, Proxy>());
        if (plugin.Configuration == null)
        {
            typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .First(fi => fi.FieldType == typeof(PluginConfiguration)).SetValue(plugin, new PluginConfiguration());
        }

        Config = plugin.Configuration!;
        Config.MediaRootPath = Media;
        Config.Categories = new()
        {
            new("Movies", "movies", "movie", new List<int>(), true),
            new("Shows", "shows", "show", new List<int>()),
            new("Kids", "kids", "movie", new List<int>())
        };
        Config.MovieFolderTemplate = "{Title} ({Year})";
        Config.MovieFileTemplate = "{Title} ({Year}).strm";
        Config.ShowFolderTemplate = "{Title} ({Year})";
        Config.ShowSeasonFolderTemplate = "Season {Season:00}";
        Config.ShowEpisodeFileTemplate = "{Title} - {EpisodeTag}.strm";
        Config.EnableMovieRenaming = true;
        Config.EnableShowRenaming = true;
        Config.ExternalTorrServerUrl = StreamBase;
        Config.TorrServerStreamUrl = StreamBase;

        Lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)Lib).Handler = (m, _) =>
        {
            if (m.Name == "GetVirtualFolders")
            {
                var count = Interlocked.Increment(ref LibraryCalls);
                OnLibraryCall?.Invoke(count);
                return LibraryFolders.Select(l => new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = Path.GetFileName(l), Locations = new[] { l } }).ToList();
            }

            return m.Name == "GetItemList" ? new List<MediaBrowser.Controller.Entities.BaseItem>() : null;
        };

        Monitor = DispatchProxy.Create<ILibraryMonitor, Proxy>();
        ((Proxy)(object)Monitor).Handler = (m, a) =>
        {
            if (m.Name == "ReportFileSystemChanged" && a is { Length: > 0 } && a[0] is string p)
            {
                lock (Notified) Notified.Add(p);
            }

            return null;
        };

        _daemon = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, this, Paths);
        Engine = NewEngine();
    }

    /// <summary>A second engine on the same folders: what a restart of Jellyfin sees.</summary>
    public StrmEngine NewEngine() => new(NullLogger<StrmEngine>.Instance, Lib, Monitor, Paths, _daemon, this);

    public string ManifestPath => Path.Combine(Data, "torr2jelly", "library-manifest.json");

    public static string Hash(string seed) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

    public static TorrTorrent Torrent(string hash, string title, string? category, params (int Id, string Path)[] files) => new()
    {
        Hash = hash,
        Title = title,
        Category = category ?? string.Empty,
        TorrentSize = 1000,
        FileStats = files.Select(f => new TorrTorrentFile { Id = f.Id, Path = f.Path, Length = 1000 + f.Id }).ToList()
    };

    /// <summary>Every file below the media root: relative path → SHA-256 of its bytes.</summary>
    public Dictionary<string, string> Snapshot(bool ignoreBom = false)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(Media)) return map;
        foreach (var file in Directory.EnumerateFiles(Media, "*", SearchOption.AllDirectories))
        {
            // The marker of a real category folder is the engine's, not part of the library.
            if (Path.GetFileName(file) == RootPolicy.MarkerName) continue;
            var bytes = File.ReadAllBytes(file);
            if (ignoreBom && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes = bytes[3..];
            map[Path.GetRelativePath(Media, file)] = Convert.ToHexString(SHA256.HashData(bytes));
        }

        return map;
    }

    public List<string> Diff(Dictionary<string, string> before, bool ignoreBom = false)
    {
        var now = Snapshot(ignoreBom);
        var diff = new List<string>();
        foreach (var (path, sha) in before)
        {
            if (!now.TryGetValue(path, out var current)) diff.Add("deleted " + path);
            else if (current != sha) diff.Add("rewritten " + path);
        }

        diff.AddRange(now.Keys.Where(p => !before.ContainsKey(p)).Select(p => "created " + p));
        return diff;
    }

    /// <summary>Every .strm below the media root (and the extra folders) that plays <paramref name="hash"/>.</summary>
    public List<string> StrmsOf(string hash, params string[] extraRoots)
    {
        var list = new List<string>();
        foreach (var root in new[] { Media }.Concat(extraRoots))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*.strm", SearchOption.AllDirectories))
            {
                if (File.ReadAllText(file).Contains("link=" + hash, StringComparison.OrdinalIgnoreCase)) list.Add(file);
            }
        }

        return list.OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    /// <summary>What the fake TorrServer lists.</summary>
    public readonly List<TorrTorrent> ServerList = new();

    private TorrClientService? _client;

    public TorrClientService Client => _client ??= new TorrClientService(NullLogger<TorrClientService>.Instance, this, _daemon, Paths);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.Host == "torrserver.test" && request.Content != null)
        {
            using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.GetProperty("action").GetString() == "list")
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(ServerList), Encoding.UTF8, "application/json") };
            }
        }

        throw new Exception("Unexpected network request: " + request.RequestUri);
    }

    protected override void Dispose(bool disposing)
    {
        try { Directory.Delete(Root, recursive: true); } catch { }
        base.Dispose(disposing);
    }
}
