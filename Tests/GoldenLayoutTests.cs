using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Golden test on a real library: the layout of a live server (every file below the media root, hashes replaced by
/// stand-ins) and the torrent list TorrServer returned at the same time. Updating the plugin must not move, rename,
/// rewrite or delete a single file of it. The snapshot is private (it lists what someone watches) and lives outside the
/// repository; the test is skipped without it.
/// </summary>
public static class GoldenLayoutTests
{
    private const string CorpusName = "vps-library-2026-12-26.json";

    public static async Task RunAsync(Action<bool, string> check)
    {
        var corpusPath = FindCorpus();
        if (corpusPath == null)
        {
            Console.WriteLine("SKIP golden layout: set T2J_CORPUS to a library snapshot (" + CorpusName + "), see tools/corpus/README.md");
            return;
        }

        RealNames(check, corpusPath);

        using (var f = new GoldenFixture(corpusPath))
        {
            var before = f.Snapshot();
            check(before.Count > 3000, "golden: the real library is staged (" + before.Count + " files)");

            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(report.Failed == 0, "golden: every real torrent syncs (" + report.Synced + " synced, " + report.Failed + " failed)");
            var diff = f.Diff(before);
            check(diff.Count == 0, "golden: the first sync after the update leaves the real library exactly as it was" + Describe(diff));
            check(Directory.EnumerateDirectories(f.Media).All(d => File.Exists(Path.Combine(d, RootPolicy.MarkerName))),
                "golden: every category folder holding the library is marked as real after the adoption");

            var manifestPath = Path.Combine(f.Root, "data", "torr2jelly", "library-manifest.json");
            var savedManifest = File.ReadAllBytes(manifestPath);
            File.SetLastWriteTimeUtc(manifestPath, DateTime.UtcNow.AddHours(-1));
            var manifestTime = File.GetLastWriteTimeUtc(manifestPath);
            var second = await f.Engine.FullSyncAsync(f.Torrents);
            diff = f.Diff(before);
            check(second.Failed == 0 && diff.Count == 0, "golden: a second sync changes nothing either" + Describe(diff));
            check(File.GetLastWriteTimeUtc(manifestPath) == manifestTime && File.ReadAllBytes(manifestPath).SequenceEqual(savedManifest),
                "golden: a sync that changes nothing does not rewrite the manifest");

            // The manifest now records every .strm of the library exactly where it is.
            var entries = f.Engine.GetManifestEntries();
            var recorded = entries.Values.SelectMany(e => e.AllFiles()).Select(p => Path.GetRelativePath(f.Media, p)).ToHashSet();
            var unrecorded = f.HashedStrms.Where(p => !recorded.Contains(p)).ToList();
            check(File.Exists(manifestPath) && unrecorded.Count == f.DuplicateCopies,
                $"golden: the manifest records every .strm where it is ({recorded.Count} recorded; unrecorded: {string.Join(", ", unrecorded.Take(3))})");
            check(entries.Values.Count(e => e.IsSeries) == f.LegacySeries && entries.Values.Count(e => e.IsAlternate) >= f.LegacyAlternates,
                "golden: every series release and version of alternate-streams.json keeps its kind");
            check(File.Exists(Path.Combine(f.Root, "data", "torr2jelly", "alternate-streams.json")),
                "golden: alternate-streams.json is still written for a downgrade");

            // Changing every naming template moves nothing: templates only name what is added from now on.
            var templates = (f.Config.MovieFolderTemplate, f.Config.MovieFileTemplate, f.Config.ShowFolderTemplate, f.Config.ShowSeasonFolderTemplate, f.Config.ShowEpisodeFileTemplate);
            f.Config.MovieFolderTemplate = "{Title} [{Year}]";
            f.Config.MovieFileTemplate = "{Title}.strm";
            f.Config.ShowFolderTemplate = "{Title}";
            f.Config.ShowSeasonFolderTemplate = "S{Season:00}";
            f.Config.ShowEpisodeFileTemplate = "{EpisodeTag} {Title}.strm";
            var renamed = await f.Engine.FullSyncAsync(f.Torrents);
            diff = f.Diff(before);
            check(renamed.Failed == 0 && diff.Count == 0, "golden: new naming templates leave the existing library where it is" + Describe(diff));
            (f.Config.MovieFolderTemplate, f.Config.MovieFileTemplate, f.Config.ShowFolderTemplate, f.Config.ShowSeasonFolderTemplate, f.Config.ShowEpisodeFileTemplate) = templates;

            // A new stream address rewrites the lines in place; nothing is created, moved or deleted.
            var beforeText = f.Snapshot(ignoreBom: true);
            var oldBase = f.Config.TorrServerStreamUrl!;
            f.Config.TorrServerStreamUrl = f.Config.ExternalTorrServerUrl = "http://127.0.0.1:8091";
            await f.Engine.FullSyncAsync(f.Torrents);
            diff = f.Diff(before);
            check(diff.Count > 0 && diff.All(d => d.StartsWith("rewritten ", StringComparison.Ordinal)), "golden: a new stream address only rewrites .strm lines in place");
            var rewritten = await f.Engine.RewriteStreamBaseAsync(new[] { oldBase }, "http://127.0.0.1:8091");
            check(rewritten > 0 && f.HashedStrms.Concat(f.PlaceholderStrms).All(p => File.ReadAllText(Path.Combine(f.Media, p)).StartsWith("http://127.0.0.1:8091/", StringComparison.Ordinal)),
                "golden: rewriting the stream base reaches versions, placeholders and orphans too (" + rewritten + " rewritten)");
            await f.Engine.RewriteStreamBaseAsync(new[] { "http://127.0.0.1:8091" }, oldBase);
            f.Config.TorrServerStreamUrl = f.Config.ExternalTorrServerUrl = oldBase;
            await f.Engine.FullSyncAsync(f.Torrents);
            // A rewritten .strm loses the BOM earlier releases wrote (since 1.6.2 a .strm has none); its text is back as it was.
            diff = f.Diff(beforeText, ignoreBom: true);
            check(diff.Count == 0, "golden: switching the stream address back restores every file's text" + Describe(diff));
        }

        // A damaged manifest: read from its backup, nothing moves.
        using (var f = new GoldenFixture(corpusPath))
        {
            var before = f.Snapshot();
            await f.Engine.FullSyncAsync(f.Torrents);
            var manifestPath = Path.Combine(f.Root, "data", "torr2jelly", "library-manifest.json");
            var count = f.Engine.GetManifestEntries().Count;
            File.WriteAllText(manifestPath, "{ \"schema\": 1, \"entries\": { broken");
            var restarted = f.NewEngine();
            var report = await restarted.FullSyncAsync(f.Torrents);
            var diff = f.Diff(before);
            check(report.Failed == 0 && diff.Count == 0 && restarted.GetManifestEntries().Count == count && Directory.GetFiles(Path.GetDirectoryName(manifestPath)!, "library-manifest.json.corrupt-*").Length == 1,
                "golden: a damaged manifest is restored from its backup and the library stays where it is" + Describe(diff));

            // Manifest, backup and alternate-streams.json all lost: rebuilt from the files on disk, nothing moves.
            File.Delete(manifestPath);
            File.Delete(manifestPath + ".bak");
            File.Delete(Path.Combine(f.Root, "data", "torr2jelly", "alternate-streams.json"));
            var rebuilt = f.NewEngine();
            report = await rebuilt.FullSyncAsync(f.Torrents);
            diff = f.Diff(before);
            // What cannot be known any more is which torrents were versions that use only one file of a pack (here the
            // trilogy that plays only its first film in its folder): the rest of such a pack may be written next to it.
            // Nothing is ever moved, rewritten or deleted.
            check(report.Failed == 0 && diff.Count <= 4 && diff.All(d => d.StartsWith("created ", StringComparison.Ordinal)),
                "golden: with every record lost the library is adopted from disk: nothing is moved, rewritten or deleted" + Describe(diff));
        }

        // Review: the first start after the update while the shows disk is not mounted (no manifest yet).
        using (var f = new GoldenFixture(corpusPath))
        {
            var before = f.Snapshot();
            var shows = Path.Combine(f.Media, "shows");
            var real = Path.Combine(f.Root, "shows-real");
            Directory.Move(shows, real);
            Directory.CreateDirectory(shows);
            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(!Directory.EnumerateFileSystemEntries(shows).Any(), $"golden review: the first start with the shows disk unmounted writes nothing into the mount point ({report.Failed} torrents waiting)");
            Directory.Delete(shows);
            Directory.Move(real, shows);
            report = await f.Engine.FullSyncAsync(f.Torrents);
            var diff = f.Diff(before);
            check(report.Failed == 0 && diff.Count == 0, "golden review: ...and once it is mounted the library is as it was" + Describe(diff));
        }

        // Review: every series folder holding a merged release renamed, with the releases first and last in the list.
        foreach (var releasesFirst in new[] { true, false })
        {
            using var f = new GoldenFixture(corpusPath);
            await f.Engine.FullSyncAsync(f.Torrents);
            var series = f.Engine.GetManifestEntries().Where(e => e.Value.IsSeries && Directory.Exists(e.Value.Dir)).ToList();
            var renamed = series.Select(e => e.Value.Dir).Distinct().ToList();
            foreach (var dir in renamed)
            {
                Directory.Move(dir, dir + " renamed");
            }

            // Standalone shows and movies renamed too.
            var standalone = f.Engine.GetManifestEntries().Values.Where(e => e.IsStandalone && Directory.Exists(e.Dir) && !renamed.Contains(e.Dir)).Select(e => e.Dir).Distinct().Take(20).ToList();
            foreach (var dir in standalone)
            {
                Directory.Move(dir, dir + " renamed");
            }

            var before = f.Snapshot();
            var hashes = series.Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ordered = f.Torrents.OrderBy(t => hashes.Contains(t.Hash) == releasesFirst ? 0 : 1).ToList();
            var report = await f.Engine.FullSyncAsync(ordered);
            var diff = f.Diff(before);
            check(report.Failed == 0 && diff.Count == 0,
                $"golden review: {renamed.Count} renamed series folders ({series.Count} merged releases, {(releasesFirst ? "listed first" : "listed last")}) and {standalone.Count} renamed item folders change nothing" + Describe(diff));
        }

        // Review: an interrupted update older than the replay window, while a disk is not mounted, is never replayed.
        using (var f = new GoldenFixture(corpusPath))
        {
            await f.Engine.FullSyncAsync(f.Torrents);
            var victim = Directory.EnumerateFiles(Path.Combine(f.Media, "movies"), "*.strm", SearchOption.AllDirectories).First();
            var journalDir = Path.Combine(f.Root, "data", "torr2jelly", "journal");
            Directory.CreateDirectory(journalDir);
            var journal = Path.Combine(journalDir, "20260101000000000-old.jsonl");
            File.WriteAllLines(journal, new[]
            {
                "{\"op\":\"create\",\"path\":" + JsonSerializer.Serialize(victim) + ",\"new\":\"" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(victim))) + "\"}",
                "{\"op\":\"rmdir\",\"path\":" + JsonSerializer.Serialize(Path.Combine(f.Media, "shows", "Ghost (2001)")) + "}",
            });
            File.SetLastWriteTimeUtc(journal, DateTime.UtcNow.AddDays(-3));
            var before = f.Snapshot();
            var shows = Path.Combine(f.Media, "shows");
            Directory.Move(shows, Path.Combine(f.Root, "shows-away"));
            await f.NewEngine().FullSyncAsync(f.Torrents.Where(t => t.Category != "Shows").ToList());
            check(!Directory.Exists(shows) && File.Exists(victim) && File.Exists(journal[..^".jsonl".Length] + ".stale"),
                "golden review: an old journal is set aside, nothing is deleted or created, nothing appears on the unmounted disk");
            Directory.Move(Path.Combine(f.Root, "shows-away"), shows);
            var diff = f.Diff(before);
            check(diff.Count == 0, "golden review: ...the library is as it was" + Describe(diff));
        }

        // The shows disk is not mounted: nothing is written anywhere, and nothing moves once it is back.
        using (var f = new GoldenFixture(corpusPath))
        {
            var before = f.Snapshot();
            await f.Engine.FullSyncAsync(f.Torrents);
            var shows = Path.Combine(f.Media, "shows");
            var away = Path.Combine(f.Root, "shows-unmounted");
            Directory.Move(shows, away);
            var report = await f.Engine.FullSyncAsync(f.Torrents);
            check(!Directory.Exists(shows) && report.Failed > 0 && f.Diff(before).All(d => d.StartsWith("deleted shows", StringComparison.Ordinal)),
                "golden: a missing shows folder is not recreated and no show moves elsewhere (" + report.Failed + " torrents waiting)");
            Directory.CreateDirectory(shows);
            report = await f.Engine.FullSyncAsync(f.Torrents);
            check(!Directory.EnumerateFileSystemEntries(shows).Any(), "golden: an empty mount point is not filled with a second copy of the library");
            Directory.Delete(shows);
            Directory.Move(away, shows);
            report = await f.Engine.FullSyncAsync(f.Torrents);
            var diff = f.Diff(before);
            check(report.Failed == 0 && diff.Count == 0, "golden: once the disk is back, the library is exactly as it was" + Describe(diff));
        }
    }

    /// <summary>
    /// The parsers on every real release name and file of the snapshot: nothing throws, the episodes of a show torrent
    /// do not collide, and how the new rules would name episodes compared with the files on disk (which never move).
    /// </summary>
    private static void RealNames(Action<bool, string> check, string corpusPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(corpusPath));
        var corpus = doc.RootElement;
        var onDisk = new Dictionary<(string, int), string>();
        foreach (var e in corpus.GetProperty("layout").EnumerateArray())
        {
            if (e.TryGetProperty("h", out var h))
            {
                onDisk.TryAdd((h.GetString()!, e.GetProperty("i").GetInt32()), e.GetProperty("p").GetString()!);
            }
        }

        var thrown = 0;
        var collisions = new List<string>();
        int episodes = 0, sameNumbers = 0, compared = 0;
        foreach (var t in corpus.GetProperty("torrents").EnumerateArray())
        {
            var title = t.GetProperty("title").GetString()!;
            var hash = t.GetProperty("hash").GetString()!;
            var files = t.GetProperty("files").EnumerateArray()
                .Select(x => new TorrTorrentFile { Id = x.GetProperty("id").GetInt32(), Path = x.GetProperty("path").GetString()! })
                .Where(x => EpisodeMatcher.IsVideoFile(x.Path)).ToList();
            try
            {
                SeasonTag.Parse(title);
                TitleCleaner.CleanTitleAndExtractYear(title);
                if (t.GetProperty("category").GetString() != "Shows" || files.Count < 2)
                {
                    continue;
                }

                var ordered = files.OrderBy(x => x.Path, NaturalOrder.Instance).ToList();
                var infos = ordered.Select(x => EpisodeMatcher.ParseEpisodeInfo(x.Path, 0)).ToList();
                EpisodeMatcher.AssignFallbackEpisodeNumbers(infos);
                var seen = new HashSet<(int, int)>();
                for (var i = 0; i < ordered.Count; i++)
                {
                    episodes++;
                    if (!seen.Add((infos[i].SeasonNumber, infos[i].EpisodeNumber)))
                    {
                        collisions.Add(title + " → " + ordered[i].Path);
                    }

                    if (onDisk.TryGetValue((hash, ordered[i].Id), out var path) && path.Split('/').Length >= 3)
                    {
                        compared++;
                        var existing = EpisodeMatcher.ParseEpisodeInfo(string.Join('/', path.Split('/').Skip(2)), 0);
                        if (existing.SeasonNumber == infos[i].SeasonNumber && existing.EpisodeNumber == infos[i].EpisodeNumber)
                        {
                            sameNumbers++;
                        }
                    }
                }
            }
            catch (Exception)
            {
                thrown++;
            }
        }

        // How the folder a torrent would get today compares with the folder it has (informational: nothing moves).
        int folders = 0, sameFolder = 0;
        var changed = new List<string>();
        var config = new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration();
        var registered = corpus.GetProperty("alternateStreams").EnumerateObject().Select(p => p.Name).ToHashSet();
        foreach (var t in corpus.GetProperty("torrents").EnumerateArray())
        {
            var hash = t.GetProperty("hash").GetString()!;
            if (registered.Contains(hash))
            {
                // A version or a series release lives in another item's folder: not named after its own title.
                continue;
            }

            var first = t.GetProperty("files").EnumerateArray().Select(x => x.GetProperty("id").GetInt32())
                .Select(id => onDisk.TryGetValue((hash, id), out var p) ? p : null).FirstOrDefault(p => p != null);
            if (first == null || first.Split('/').Length < 3)
            {
                continue;
            }

            var (clean, original, year) = TitleCleaner.CleanTitleAndExtractYear(t.GetProperty("title").GetString()!);
            var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(clean, original);
            var raw = t.GetProperty("title").GetString()!;
            var name = t.GetProperty("category").GetString() == "Shows"
                ? LayoutPlanner.ShowFolderName(config, LayoutPlanner.ShowTokens(fileTitle, original, year, raw), raw, fileTitle, year, hash)
                : LayoutPlanner.MovieFolderName(config, LayoutPlanner.MovieTokens(fileTitle, original, year, raw), raw, fileTitle, year, hash);
            folders++;
            if (name == first.Split('/')[1])
            {
                sameFolder++;
            }
            else
            {
                changed.Add(first.Split('/')[1] + " → " + name);
            }
        }

        Console.WriteLine($"INFO golden parsers: {sameFolder} of {folders} torrents would get the folder they have; {folders - sameFolder} would be named differently if added today (they stay where they are)");
        if (Environment.GetEnvironmentVariable("T2J_CORPUS_VERBOSE") == "1")
        {
            foreach (var line in changed)
            {
                Console.WriteLine("INFO   " + line);
            }
        }

        // What NewEpisodes sees as "there": the files on disk read by the old and by the new parser, per series folder.
        var bySeries = onDisk.Values.Where(p => p.StartsWith("shows/", StringComparison.Ordinal) && p.Split('/').Length >= 3)
            .GroupBy(p => string.Join('/', p.Split('/').Take(2)));
        var differing = 0;
        foreach (var series in bySeries)
        {
            var oldSet = new HashSet<(int, int)>();
            var newSet = new HashSet<(int, int)>();
            foreach (var path in series)
            {
                var relative = string.Join('/', path.Split('/').Skip(2));
                var (os, oe, olast) = OldParse(relative);
                for (var e = oe; e <= Math.Max(oe, olast); e++) oldSet.Add((os, e));
                var info = EpisodeMatcher.ParseEpisodeInfo(relative, 0);
                var last = info.EndEpisodeNumber is { } end && end > info.EpisodeNumber ? end : info.EpisodeNumber;
                for (var e = info.EpisodeNumber; e <= last; e++) newSet.Add((info.SeasonNumber, e));
            }

            if (!oldSet.SetEquals(newSet))
            {
                differing++;
            }
        }

        check(differing == 0, $"golden parsers: for every series folder the new parser finds exactly the episodes the old one found ({differing} differ)");

        check(thrown == 0, "golden parsers: no real release name or file makes a parser throw");
        check(collisions.Count == 0, $"golden parsers: the episodes of every real show torrent are distinct ({episodes} episodes; collisions: {string.Join(" | ", collisions.Take(3))})");
        Console.WriteLine($"INFO golden parsers: {sameNumbers} of {compared} episodes on disk get the same season and episode from the new parser (the files on disk stay as they are)");
    }

    // The episode parser of 1.2.x (EpisodeMatcher before ReleaseNameParser), for comparing what is "there" on disk.
    private static (int Season, int Episode, int Last) OldParse(string relative)
    {
        var path = relative.Replace('\\', '/');
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        var dir = slash >= 0 ? path[..slash] : string.Empty;
        var m = System.Text.RegularExpressions.Regex.Match(name, @"(?i)S(\d{1,2})E(\d{1,3})(?:(?:[\-–]E?|E)(\d{1,3})(?![\dpik]))?");
        if (m.Success)
        {
            var e = int.Parse(m.Groups[2].Value);
            return (int.Parse(m.Groups[1].Value), e, m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : e);
        }

        m = System.Text.RegularExpressions.Regex.Match(name, @"(?i)\b(\d{1,2})x(\d{1,3})\b");
        if (m.Success)
        {
            return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[2].Value));
        }

        var season = 1;
        foreach (var segment in dir.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            var s = System.Text.RegularExpressions.Regex.Match(segment, @"(?i)(?<![\p{L}\d])(?:Season|Сезон)[\s._\-]*(\d{1,2})(?!\d)");
            if (!s.Success) s = System.Text.RegularExpressions.Regex.Match(segment, @"(?i)(?<![\p{L}\d])S(\d{1,2})(?![\p{L}\d])");
            if (s.Success) { season = int.Parse(s.Groups[1].Value); break; }
        }

        var p = System.Text.RegularExpressions.Regex.Match(name, @"(?i)\b(?:e|ep|episode|серія|серия)\s*(\d{1,3})\b");
        var episode = p.Success ? int.Parse(p.Groups[1].Value) : 0;
        return (season, episode, episode);
    }

    private static string Describe(List<string> diff) =>
        diff.Count == 0 ? string.Empty : " — " + diff.Count + " change(s), e.g. " + string.Join(" | ", diff.Take(6));

    // The snapshot holds the names of a real library: it is never part of the repository. T2J_CORPUS names the file,
    // or the folder that holds it (see tools/corpus/README.md for how to make one).
    private static string? FindCorpus()
    {
        var configured = Environment.GetEnvironmentVariable("T2J_CORPUS");
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        if (File.Exists(configured))
        {
            return configured;
        }

        var inFolder = Path.Combine(configured, CorpusName);
        if (File.Exists(inFolder))
        {
            return inFolder;
        }

        return Directory.Exists(configured)
            ? Directory.EnumerateFiles(configured, "*library*.json").OrderByDescending(f => f, StringComparer.Ordinal).FirstOrDefault()
            : null;
    }
}

public sealed class GoldenFixture : HttpMessageHandler, IHttpClientFactory, IDisposable
{
    public readonly string Root = Path.Combine(Path.GetTempPath(), "t2j-golden-" + Guid.NewGuid().ToString("N"));
    public readonly string Media;
    public readonly PluginConfiguration Config;
    public readonly StrmEngine Engine;
    public readonly List<TorrTorrent> Torrents = new();

    /// <summary>The items Jellyfin's library lists (GetItemList, by the query's item types): none unless a test adds them.</summary>
    public readonly List<MediaBrowser.Controller.Entities.BaseItem> JellyfinItems = new();
    public readonly IApplicationPaths Paths;
    public readonly List<string> Notified = new();
    public readonly List<string> HashedStrms = new();
    public readonly List<string> PlaceholderStrms = new();
    public int DuplicateCopies;
    public int LegacySeries;
    public int LegacyAlternates;
    private readonly ILibraryManager _lib;
    private readonly ILibraryMonitor _monitor;
    private readonly TorrServerDaemonManager _daemon;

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
        var lib = _lib = DispatchProxy.Create<ILibraryManager, Proxy>();
        ((Proxy)(object)lib).Handler = (m, a) => m.Name switch
        {
            "GetItemList" => JellyfinItems.Where(i => a?[0] is not MediaBrowser.Controller.Entities.InternalItemsQuery q || q.IncludeItemTypes.Length == 0 || q.IncludeItemTypes.Contains(i.GetBaseItemKind())).ToList(),
            "GetVirtualFolders" => libraryFolders,
            _ => null
        };
        var monitor = _monitor = DispatchProxy.Create<ILibraryMonitor, Proxy>();
        ((Proxy)(object)monitor).Handler = (m, a) =>
        {
            if (m.Name.StartsWith("ReportFileSystemChange", StringComparison.Ordinal) && a is { Length: > 0 } && a[0] is string p)
            {
                lock (Notified) Notified.Add(p);
            }

            return null;
        };

        var daemon = _daemon = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, this, Paths);

        // The library as it is on disk: .strm files with the server's exact content (UTF-8 with BOM, as every release before
        // 1.6.2 wrote them), the rest as stand-ins.
        var old = DateTime.UtcNow.AddDays(-3);
        var pairs = new HashSet<(string, int)>();
        foreach (var entry in corpus.GetProperty("layout").EnumerateArray())
        {
            var path = Path.Combine(Media, entry.GetProperty("p").GetString()!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string content;
            if (entry.TryGetProperty("h", out var h))
            {
                content = $"{streamBase}/stream?link={h.GetString()}&index={entry.GetProperty("i").GetInt32()}&play\n";
                HashedStrms.Add(entry.GetProperty("p").GetString()!);
                if (!pairs.Add((h.GetString()!, entry.GetProperty("i").GetInt32())))
                {
                    DuplicateCopies++;
                }
            }
            else if (entry.TryGetProperty("ph", out var ph))
            {
                content = $"{streamBase}/t2j-placeholder?{ph.GetString()}\n";
                PlaceholderStrms.Add(entry.GetProperty("p").GetString()!);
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
            if (alt.Value.GetProperty("kind").GetString() == "series") LegacySeries++; else LegacyAlternates++;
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

    /// <summary>A second engine on the same folders: what a restart of Jellyfin sees.</summary>
    public StrmEngine NewEngine() => new(NullLogger<StrmEngine>.Instance, _lib, _monitor, Paths, _daemon, this);

    /// <summary>A second engine on the same folders, with a watched-state guard.</summary>
    public StrmEngine NewEngine(WatchedStateGuard guard) => new(NullLogger<StrmEngine>.Instance, _lib, _monitor, Paths, _daemon, this, null, guard);

    /// <summary>Every file below the media root: relative path → SHA-256 of its bytes (of its text without a leading BOM with <paramref name="ignoreBom"/>).</summary>
    public Dictionary<string, string> Snapshot(bool ignoreBom = false)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Media, "*", SearchOption.AllDirectories))
        {
            // The marker of a real category folder is the engine's, not part of the library.
            if (Path.GetFileName(file) == RootPolicy.MarkerName)
            {
                continue;
            }

            var bytes = File.ReadAllBytes(file);
            if (ignoreBom && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                bytes = bytes[3..];
            }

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
