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
/// Golden test on a real library: the layout of the live server (every file below the media root, 2026-12-26, hashes
/// replaced by stand-ins) and the torrent list TorrServer returned at the same time. Updating the plugin must not move,
/// rename, rewrite or delete a single file of it.
/// </summary>
public static class GoldenLayoutTests
{
    private const string CorpusName = "vps-library-2026-12-26.json";

    public static async Task RunAsync(Action<bool, string> check)
    {
        var corpusPath = FindCorpus();
        if (corpusPath == null)
        {
            Console.WriteLine("SKIP golden layout: corpus " + CorpusName + " is not in Tests/Corpus");
            return;
        }

        using (var f = new GoldenFixture(corpusPath))
        {
            var before = f.Snapshot();
            check(before.Count > 3000, "golden: the real library is staged (" + before.Count + " files)");

            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(report.Failed == 0, "golden: every real torrent syncs (" + report.Synced + " synced, " + report.Failed + " failed)");
            var diff = f.Diff(before);
            check(diff.Count == 0, "golden: the first sync after the update leaves the real library exactly as it was" + Describe(diff));

            var second = await f.Engine.FullSyncAsync(f.Torrents);
            diff = f.Diff(before);
            check(second.Failed == 0 && diff.Count == 0, "golden: a second sync changes nothing either" + Describe(diff));
        }
    }

    private static string Describe(List<string> diff) =>
        diff.Count == 0 ? string.Empty : " — " + diff.Count + " change(s), e.g. " + string.Join(" | ", diff.Take(6));

    private static string? FindCorpus()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir, "Tests", "Corpus", CorpusName);
            if (File.Exists(candidate)) return candidate;
            candidate = Path.Combine(dir, "Corpus", CorpusName);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }
}

public sealed class GoldenFixture : HttpMessageHandler, IHttpClientFactory, IDisposable
{
    public readonly string Root = Path.Combine(Path.GetTempPath(), "t2j-golden-" + Guid.NewGuid().ToString("N"));
    public readonly string Media;
    public readonly PluginConfiguration Config;
    public readonly StrmEngine Engine;
    public readonly List<TorrTorrent> Torrents = new();
    public readonly IApplicationPaths Paths;
    public readonly List<string> Notified = new();

    public HttpClient CreateClient(string name) => new(this, false);

    public GoldenFixture(string corpusPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(corpusPath));
        var corpus = doc.RootElement;
        Media = Path.Combine(Root, "media");
        Directory.CreateDirectory(Media);
        Directory.CreateDirectory(Path.Combine(Root, "data"));
        Directory.CreateDirectory(Path.Combine(Root, "config"));

        Paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)Paths).Handler = (m, _) => m.Name.StartsWith("get_") ? m.Name switch
        {
            "get_DataPath" => Path.Combine(Root, "data"),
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
        // As on the server: the media root is set, and every category has an absolute folder below it.
        Config.MediaRootPath = Media;
        Config.Categories = corpus.GetProperty("categories").EnumerateArray()
            .Select(c => new CategoryMapping(c.GetProperty("name").GetString()!, Path.Combine(Media, c.GetProperty("folder").GetString()!), c.GetProperty("type").GetString()!, new List<int>(), true))
            .ToList();
        Config.MovieFolderTemplate = "{Title} ({Year})";
        Config.MovieFileTemplate = "{Title} ({Year}).strm";
        Config.ShowFolderTemplate = "{Title} ({Year})";
        Config.ShowSeasonFolderTemplate = "Season {Season:00}";
        Config.ShowEpisodeFileTemplate = "{Title} - {EpisodeTag}.strm";
        Config.EnableMovieRenaming = true;
        Config.EnableShowRenaming = true;
        var streamBase = corpus.GetProperty("streamBase").GetString()!;
        Config.ExternalTorrServerUrl = streamBase;
        Config.TorrServerStreamUrl = streamBase;

        var libraryFolders = Config.Categories.Select(c => new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = c.Name, Locations = new[] { c.Folder } }).ToList();
        var lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)lib).Handler = (m, _) => m.Name switch
        {
            "GetItemList" => new List<MediaBrowser.Controller.Entities.BaseItem>(),
            "GetVirtualFolders" => libraryFolders,
            _ => null
        };
        var monitor = DispatchProxy.Create<ILibraryMonitor, Proxy>();
        ((Proxy)(object)monitor).Handler = (m, a) =>
        {
            if (m.Name.StartsWith("ReportFileSystemChange", StringComparison.Ordinal) && a is { Length: > 0 } && a[0] is string p)
            {
                lock (Notified) Notified.Add(p);
            }

            return null;
        };

        var daemon = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, this, Paths);

        // The library as it is on disk: .strm files with the server's exact content (UTF-8 with BOM), the rest as stand-ins.
        var old = DateTime.UtcNow.AddDays(-3);
        foreach (var entry in corpus.GetProperty("layout").EnumerateArray())
        {
            var path = Path.Combine(Media, entry.GetProperty("p").GetString()!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string content;
            if (entry.TryGetProperty("h", out var h))
            {
                content = $"{streamBase}/stream?link={h.GetString()}&index={entry.GetProperty("i").GetInt32()}&play\n";
            }
            else if (entry.TryGetProperty("ph", out var ph))
            {
                content = $"{streamBase}/t2j-placeholder?{ph.GetString()}\n";
            }
            else
            {
                content = "<stand-in/>\n";
            }

            File.WriteAllText(path, content, Encoding.UTF8);
            File.SetLastWriteTimeUtc(path, old);
        }

        // The alternate-streams.json of the server (the registrations of versions and of torrents merged into a series).
        var legacy = new Dictionary<string, object>();
        foreach (var alt in corpus.GetProperty("alternateStreams").EnumerateObject())
        {
            var strm = alt.Value.GetProperty("strmPath").GetString();
            legacy[alt.Name] = new
            {
                targetDir = Path.Combine(Media, alt.Value.GetProperty("targetDir").GetString()!),
                itemId = (Guid?)null,
                strmPath = string.IsNullOrEmpty(strm) ? string.Empty : Path.Combine(Media, strm),
                kind = alt.Value.GetProperty("kind").GetString()
            };
        }

        Directory.CreateDirectory(Path.Combine(Root, "data", "torr2jelly"));
        File.WriteAllText(Path.Combine(Root, "data", "torr2jelly", "alternate-streams.json"), JsonSerializer.Serialize(legacy));

        foreach (var t in corpus.GetProperty("torrents").EnumerateArray())
        {
            Torrents.Add(new TorrTorrent
            {
                Hash = t.GetProperty("hash").GetString()!,
                Title = t.GetProperty("title").GetString()!,
                Category = t.GetProperty("category").GetString()!,
                TorrentSize = t.GetProperty("size").GetInt64(),
                FileStats = t.GetProperty("files").EnumerateArray().Select(x => new TorrTorrentFile
                {
                    Id = x.GetProperty("id").GetInt32(),
                    Path = x.GetProperty("path").GetString()!,
                    Length = x.GetProperty("length").GetInt64()
                }).ToList()
            });
        }

        Engine = new StrmEngine(NullLogger<StrmEngine>.Instance, lib, monitor, Paths, daemon, this);
    }

    /// <summary>Every file below the media root: relative path → SHA-256 of its bytes.</summary>
    public Dictionary<string, string> Snapshot()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Media, "*", SearchOption.AllDirectories))
        {
            map[Path.GetRelativePath(Media, file)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }

        return map;
    }

    public List<string> Diff(Dictionary<string, string> before)
    {
        var now = Snapshot();
        var diff = new List<string>();
        foreach (var (path, sha) in before)
        {
            if (!now.TryGetValue(path, out var current)) diff.Add("deleted " + path);
            else if (current != sha) diff.Add("rewritten " + path);
        }

        foreach (var path in now.Keys.Where(p => !before.ContainsKey(p)))
        {
            diff.Add("created " + path);
        }

        var dirsBefore = before.Keys.Select(Path.GetDirectoryName).ToHashSet();
        foreach (var dir in Directory.EnumerateDirectories(Media, "*", SearchOption.AllDirectories).Select(d => Path.GetRelativePath(Media, d)))
        {
            if (!dirsBefore.Contains(dir) && !dirsBefore.Any(d => d != null && d.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            {
                diff.Add("new folder " + dir);
            }
        }

        return diff;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        throw new Exception("Unexpected network request: " + request.RequestUri);

    protected override void Dispose(bool disposing)
    {
        try { Directory.Delete(Root, recursive: true); } catch { }
        base.Dispose(disposing);
    }
}
