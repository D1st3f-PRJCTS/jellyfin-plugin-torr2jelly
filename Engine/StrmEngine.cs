using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public class StrmSyncResult
{
    public string TorrentHash { get; set; } = string.Empty;
    public string TorrentTitle { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public List<string> CreatedStrmFiles { get; set; } = new();
    public int VideoFilesCount { get; set; }
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>Outcome of <see cref="StrmEngine.FullSyncAsync"/>.</summary>
public class FullSyncReport
{
    /// <summary>Torrents whose .strm files are in place (written, unchanged, or an alternate version left alone).</summary>
    public int Synced { get; set; }

    /// <summary>Torrents that could not be synced (invalid hash, disk error, category not permitted).</summary>
    public int Failed { get; set; }

    /// <summary>Torrents skipped because TorrServer has not loaded their file list yet and they already have .strm files.</summary>
    public int SkippedNotReady { get; set; }

    /// <summary>
    /// Torrents whose folder is gone and whose files are nowhere in the library (deleted by hand): nothing is written for
    /// them; delete them through the plugin to remove them from TorrServer too.
    /// </summary>
    public int Gone { get; set; }

    public List<string> Errors { get; set; } = new();
}

/// <summary>One .strm file of a torrent that TorrServer no longer lists.</summary>
public class OrphanFile
{
    public string Hash { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// Dry run of the orphan clean-up: which .strm files would go, and whether the clean-up is allowed at all.
/// Nothing is deleted while building it.
/// </summary>
public class OrphanPlan
{
    /// <summary>TorrServer returned no torrent with a valid hash: never a reason to delete anything.</summary>
    public const string RefusedServerEmpty = "server_empty";

    /// <summary>More than half of the library's torrents are missing from the list: another or a reset TorrServer.</summary>
    public const string RefusedServerMismatch = "server_mismatch";

    /// <summary>The clean-up is over the threshold and was not confirmed separately.</summary>
    public const string RefusedNeedsForce = "needs_force";

    public List<OrphanFile> Files { get; set; } = new();

    /// <summary>.strm files in the library that carry a torrent hash.</summary>
    public int LibraryFiles { get; set; }

    /// <summary>Distinct torrent hashes in the library.</summary>
    public int LibraryTorrents { get; set; }

    /// <summary>Valid torrents in TorrServer's list.</summary>
    public int ServerTorrents { get; set; }

    /// <summary>Library hashes missing from TorrServer's list.</summary>
    public int OrphanTorrents { get; set; }

    /// <summary>A fixed code when the clean-up must not run (see the Refused* constants), else null.</summary>
    public string? Refused { get; set; }

    /// <summary>More files than <see cref="StrmEngine.OrphanPurgeMaxFiles"/> or <see cref="StrmEngine.OrphanPurgeMaxPercent"/> % of the library.</summary>
    public bool OverThreshold { get; set; }
}

/// <summary>Outcome of <see cref="StrmEngine.CreateMoviePlaceholderAsync"/> for one movie.</summary>
public class PlaceholderResult
{
    /// <summary>The placeholder files were written.</summary>
    public const string StatusCreated = "created";

    /// <summary>The movie already has a folder with a stream (or a placeholder): nothing was written.</summary>
    public const string StatusExists = "exists";

    /// <summary>The request was refused or could not be carried out; <see cref="Reason"/> is a fixed code.</summary>
    public const string StatusError = "error";

    // Fixed reason codes: no exception text, no paths.
    public const string ReasonInvalidImdb = "invalid_imdb";
    public const string ReasonInvalidTitle = "invalid_title";
    public const string ReasonInvalidYear = "invalid_year";
    public const string ReasonUnknownCategory = "unknown_category";
    public const string ReasonNotMovieCategory = "not_a_movie_category";
    public const string ReasonNotShowCategory = "not_a_show_category";
    public const string ReasonNoId = "no_id";
    public const string ReasonCategoryUnavailable = "category_unavailable";
    public const string ReasonFolderHasStream = "folder_has_stream";
    public const string ReasonPlaceholderExists = "placeholder_exists";
    public const string ReasonWriteFailed = "write_failed";

    /// <summary><see cref="StatusCreated"/>, <see cref="StatusExists"/> or <see cref="StatusError"/>.</summary>
    public string Status { get; set; } = StatusError;

    /// <summary>The movie folder (created, or the one that already holds the stream / placeholder).</summary>
    public string? Folder { get; set; }

    /// <summary>A fixed reason code for <see cref="StatusExists"/> and <see cref="StatusError"/>; null when created.</summary>
    public string? Reason { get; set; }
}

/// <summary>One movie to create a placeholder for (see <see cref="StrmEngine.CreateMoviePlaceholdersAsync"/>).</summary>
public sealed record PlaceholderRequest(string Category, string Title, int? Year, string ImdbId, int? TmdbId);

/// <summary>One series to create a placeholder for (see <see cref="StrmEngine.CreateSeriesPlaceholdersAsync"/>).</summary>
public sealed record SeriesPlaceholderRequest(string Category, string Title, int? Year, string? ImdbId, int? TvdbId, int? TmdbId);

/// <summary>
/// What is already in the library, by external id, as found on disk (NFO files and placeholder .strm files in the
/// category folders) and in Jellyfin's own library. See <see cref="StrmEngine.BuildLibraryIdSnapshot"/>.
/// </summary>
public sealed class LibraryIdSnapshot
{
    public const string AsStream = "stream";
    public const string AsPlaceholder = "placeholder";

    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);

    internal void Add(string key, string status)
    {
        // A real stream wins over a placeholder for the same id.
        if (!_entries.TryGetValue(key, out var existing) || (existing == AsPlaceholder && status == AsStream))
        {
            _entries[key] = status;
        }
    }

    /// <summary>"stream" / "placeholder" when a movie ("movie") or series ("series") with one of the ids exists; otherwise null.</summary>
    public string? Lookup(string kind, int? tmdbId, string? imdbId, int? tvdbId = null)
    {
        string? best = null;
        void Take(string key)
        {
            if (_entries.TryGetValue(key, out var status) && (best == null || status == AsStream))
            {
                best = status;
            }
        }

        var series = string.Equals(kind, "series", StringComparison.OrdinalIgnoreCase);
        if (tmdbId.HasValue && tmdbId.Value > 0)
        {
            Take((series ? "series-tmdb:" : "movie-tmdb:") + tmdbId.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (series && tvdbId.HasValue && tvdbId.Value > 0)
        {
            Take("series-tvdb:" + tvdbId.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(imdbId))
        {
            Take("imdb:" + imdbId.Trim().ToLowerInvariant());
        }

        return best;
    }
}

public partial class StrmEngine : IDisposable
{
    /// <summary><see cref="StrmSyncResult.ErrorMessage"/> used when a torrent's file list is not available yet.</summary>
    public const string MetadataNotReadyMessage = "metadata not ready";

    /// <summary><see cref="StrmSyncResult.ErrorMessage"/> used when a torrent's folder is gone and its files are nowhere.</summary>
    public const string FolderGoneMessage = "folder gone";

    /// <summary>
    /// Marks the .strm of a movie placeholder: its single line is <c>{streamBase}/t2j-placeholder?imdb={ttid}</c>.
    /// Such a file carries no <c>link=</c> hash, so every hash-based routine ignores it.
    /// </summary>
    public const string PlaceholderMarker = "t2j-placeholder";

    /// <summary>Who added a torrent, as recorded in the library manifest (<see cref="ManifestEntry.AddedBy"/>).</summary>
    public const string AddedByUser = "user";
    public const string AddedBySync = "sync";
    public const string AddedByAutoEpisodes = "auto-episodes";
    public const string AddedByDiscovery = "discovery";
    public const string AddedByUkrUpgrade = "auto-ukrainian";
    public const string AddedByStaleReplace = "auto-stale";

    /// <summary><see cref="StrmSyncResult.ErrorMessage"/> for a torrent a service is placing itself right now (see <see cref="ReservePlacement"/>).</summary>
    public const string PlacementReservedMessage = "placement reserved; automatic sync suppressed";

    /// <summary><see cref="AlternateStreamResultDto.ErrorMessage"/> of <see cref="ReplaceMovieStreamAsync"/> for an old torrent that plays several files (a collection).</summary>
    public const string MovieSwapSeveralFilesMessage = "The old torrent plays more than one file.";

    // Torrents a service has added to TorrServer and is about to place itself (hash → holders): the automatic sync leaves
    // them alone, or it could lay one out as an item of its own in the meantime.
    private readonly ConcurrentDictionary<string, int> _placementReserved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps the automatic sync away from torrent <paramref name="hash"/> until the returned handle is disposed: for a
    /// service that adds a torrent to TorrServer and then places it itself (a replacement in place). Reserve before the
    /// add; dispose after the placement, or after giving up. In memory only: after a restart a torrent that never got
    /// placed is synced as usual.
    /// </summary>
    public IDisposable ReservePlacement(string hash)
    {
        var key = TorrentHash.Normalize(hash ?? string.Empty);
        _placementReserved.AddOrUpdate(key, 1, (_, holders) => holders + 1);
        return new PlacementReservation(this, key);
    }

    internal bool IsPlacementReserved(string hash) => _placementReserved.ContainsKey(TorrentHash.Normalize(hash ?? string.Empty));

    private void ReleasePlacement(string key)
    {
        while (_placementReserved.TryGetValue(key, out var holders))
        {
            if (holders <= 1
                ? _placementReserved.TryRemove(new KeyValuePair<string, int>(key, holders))
                : _placementReserved.TryUpdate(key, holders - 1, holders))
            {
                return;
            }
        }
    }

    private sealed class PlacementReservation : IDisposable
    {
        private StrmEngine? _engine;
        private readonly string _key;

        public PlacementReservation(StrmEngine engine, string key)
        {
            _engine = engine;
            _key = key;
        }

        public void Dispose() => Interlocked.Exchange(ref _engine, null)?.ReleasePlacement(_key);
    }

    private const int MaxPlaceholderTitleLength = 512;
    private const int MinPlaceholderYear = 1870;
    private const int MaxPlaceholderYear = 2200;

    // The query of a placeholder URL ("...t2j-placeholder?imdb=tt0096874", "...?tmdb=1399&kind=tv", "...?tvdb=121361").
    private static readonly Regex PlaceholderQueryRegex =
        new(Regex.Escape(PlaceholderMarker) + @"\?(?<q>[^\s#]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlaceholderRequestImdbRegex = new(@"^tt[0-9]{1,10}$", RegexOptions.Compiled);

    // Index keys of the ids a placeholder or NFO carries: "tt0096874", "tmdb:603" (movie), "tmdbtv:1399", "tvdb:121361".
    private const string KeyTmdbMovie = LibraryIndex.KeyTmdbMovie;
    private const string KeyTmdbSeries = LibraryIndex.KeyTmdbSeries;
    private const string KeyTvdb = LibraryIndex.KeyTvdb;

    private const int MaxReportedErrors = 100;
    private const int MaxPruneLevels = 3;
    private const int MaxDisposableDepth = 8;
    private const int MaxStrmReadChars = 4096;
    private const long MaxPosterBytes = 10L * 1024 * 1024;

    // A .strm younger than this is never purged as an orphan: it may belong to a torrent that was added after the
    // torrent list used by the purge was fetched.
    private static readonly TimeSpan OrphanGracePeriod = TimeSpan.FromMinutes(2);

    /// <summary>An orphan clean-up of more files than this needs a separate confirmation.</summary>
    public const int OrphanPurgeMaxFiles = 20;

    /// <summary>An orphan clean-up of more than this share (%) of the library's .strm files needs a separate confirmation.</summary>
    public const int OrphanPurgeMaxPercent = 10;

    /// <summary>
    /// When more than this share (%) of the library's torrents is missing from TorrServer's list, the list is taken
    /// for another or a reset TorrServer and nothing is cleaned up, confirmed or not (libraries of at least
    /// <see cref="ServerMismatchMinTorrents"/> torrents).
    /// </summary>
    public const int ServerMismatchPercent = 50;

    public const int ServerMismatchMinTorrents = 10;

    /// <summary>How long the manifest keeps the placement of a torrent TorrServer no longer lists (it may come back).</summary>
    internal static readonly TimeSpan GoneEntryRetention = TimeSpan.FromDays(30);

    private static readonly StringComparison PathComparison = RootPolicy.PathComparison;

    private static readonly StringComparer PathComparer = RootPolicy.PathComparer;

    private static readonly EnumerationOptions StrmTreeEnumeration = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    private static readonly EnumerationOptions StrmTopLevelEnumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    // Files that may be removed together with their directory once the last .strm is gone.
    private static readonly HashSet<string> DisposableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".nfo", ".jpg", ".jpeg", ".png", ".webp", ".tbn", ".bif"
    };

    // NFO files that describe a whole movie folder / show / season and are never the sidecar of one .strm.
    private static readonly HashSet<string> SharedNfoNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "movie.nfo", "tvshow.nfo", "season.nfo"
    };

    // Name given to the roots built from Jellyfin library locations (see GetLibraryRoots).
    private const string LibraryRootName = RootPolicy.LibraryRootName;

    private readonly ILogger<StrmEngine> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IApplicationPaths _appPaths;
    private readonly TorrServerDaemonManager _daemonManager;
    private readonly HttpClient _httpClient;

    // Serialises every operation that writes or deletes library files or changes the manifest. Reads never take it:
    // they use the library index snapshot.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly RootPolicy _roots;
    private readonly LibraryManifest _manifest;
    private readonly LibraryIndex _index;
    private readonly LibraryChangeNotifier _notifier;
    private readonly DiscoveryMarkerStore _discoveryMarkers;
    private readonly MediaProbeCache? _probeCache;
    private readonly WatchedStateGuard? _watchedGuard;
    private readonly string _journalDir;

    /// <summary>
    /// Stream .strm files whose content was just written (new or changed), raised once per update after its changes
    /// were committed, with the engine lock held: handlers must not block. Stand-ins of torrents whose file list is not
    /// known yet, placeholders and deleted files are never listed; an update that was taken back raises nothing.
    /// <see cref="MediaProbeService"/> probes the new files. Folder-level notifications (<see cref="NotifyPathChanged"/>,
    /// pruning, targeted scans) deliberately raise nothing.
    /// </summary>
    public event Action<IReadOnlyList<string>>? StrmFilesWritten;

    public StrmEngine(
        ILogger<StrmEngine> logger,
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        IApplicationPaths appPaths,
        TorrServerDaemonManager daemonManager,
        IHttpClientFactory httpClientFactory,
        MediaProbeCache? probeCache = null,
        WatchedStateGuard? watchedGuard = null,
        IProviderManager? providerManager = null,
        IFileSystem? fileSystem = null)
    {
        _logger = logger;
        _probeCache = probeCache;
        _watchedGuard = watchedGuard;
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _appPaths = appPaths;
        _daemonManager = daemonManager;
        _httpClient = httpClientFactory.CreateClient("StrmHttpClient");
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
        _roots = new RootPolicy(libraryManager, appPaths, logger);
        _manifest = new LibraryManifest(appPaths.DataPath, logger);
        _roots.KnowsFilesBelow = _manifest.KnowsFilesBelow;
        _roots.HasContentHint = HasContentHint;
        _index = new LibraryIndex(logger);
        _notifier = new LibraryChangeNotifier(libraryMonitor, libraryManager, logger, providerManager, fileSystem);
        _discoveryMarkers = new DiscoveryMarkerStore(appPaths.DataPath);
        _journalDir = Path.Combine(appPaths.DataPath, "torr2jelly", "journal");

        // An interrupted library update is taken back under the engine lock before the first operation (see
        // EnsureRecovered), when the folders it names can be checked: never blindly at construction.
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        const double gb = 1024.0 * 1024.0 * 1024.0;
        const double mb = 1024.0 * 1024.0;
        if (bytes >= 1024L * 1024L * 1024L)
        {
            var val = bytes / gb;
            return $"{val:0.#} GB";
        }
        if (bytes >= 1024L * 1024L)
        {
            var val = bytes / mb;
            return $"{val:0.#} MB";
        }
        return $"{bytes / 1024.0:0.#} KB";
    }

    public static string FormatTemplate(string template, Dictionary<string, string> tokens) => LayoutPlanner.FormatTemplate(template, tokens);

    // ------------------------------------------------------------------------------------------------------------
    // Roots (see RootPolicy)
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The folder a category folder setting points to (<paramref name="targetFolder"/> null: the media root). Never
    /// redirected while a configured media root is missing; nothing is created.
    /// </summary>
    public string ResolveMediaRoot(string? targetFolder = null) => _roots.ResolveCategoryFolder(targetFolder);

    private static List<CategoryMapping> GetEffectiveCategories(PluginConfiguration config) => RootPolicy.GetEffectiveCategories(config);

    private List<CategoryRoot> GetCategoryRoots() => _roots.CategoryRoots();

    private bool TryResolveCategoryRoot(CategoryMapping category, out string dir) => _roots.TryResolveCategoryRoot(category, out dir);

    private List<string> GetLibraryLocations() => _roots.LibraryLocations();

    private List<CategoryRoot> GetLibraryRoots() => _roots.LibraryRoots();

    private List<CategoryRoot> GetManagedRoots(IReadOnlyList<CategoryRoot>? categoryRoots = null) => _roots.ManagedRoots(categoryRoots);

    private void WarnRootOnce(string key, string message, params object[] args) => _roots.WarnOnce(key, message, args);

    private bool IsCategoryOrLibraryRoot(string canonicalDir, IReadOnlyList<CategoryRoot> roots) => _roots.IsCategoryOrLibraryRoot(canonicalDir, roots);

    private static string? Canonicalize(string? path) => RootPolicy.Canonicalize(path);

    private static bool PathEquals(string a, string b) => RootPolicy.PathEquals(a, b);

    private static bool IsInsideOrEqual(string dir, string path) => RootPolicy.IsInsideOrEqual(dir, path);

    private static CategoryRoot? FindContainingRoot(IReadOnlyList<CategoryRoot> roots, string canonicalPath) => RootPolicy.FindContainingRoot(roots, canonicalPath);

    private static bool IsInsideAnyRoot(IReadOnlyList<CategoryRoot> roots, string path) => RootPolicy.IsInsideAnyRoot(roots, path);

    private static List<string> GetScanRoots(IReadOnlyList<CategoryRoot> roots) => RootPolicy.GetScanRoots(roots);

    /// <summary>Returns the configured category whose resolved root contains <paramref name="path"/> (longest root wins).</summary>
    public string? GetCategoryNameForPath(string path)
    {
        return GetCategoryNameForPath(path, GetCategoryRoots());
    }

    private static string? GetCategoryNameForPath(string path, IReadOnlyList<CategoryRoot> roots)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return null;
        }

        var canonical = Canonicalize(path);
        return canonical == null ? null : FindContainingRoot(roots, canonical)?.Name;
    }

    /// <summary>
    /// True when <paramref name="path"/> is a category root or a Jellyfin library root, or lies inside one (after
    /// canonicalisation). Used to validate explicit, user-chosen targets; it is not a licence for bulk operations.
    /// </summary>
    public bool IsPathInsideManagedRoots(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return false;
        }

        return IsInsideAnyRoot(GetManagedRoots(), path);
    }

    /// <summary>True when <paramref name="path"/> lies inside one of the plugin's category folders (not merely a library).</summary>
    public bool IsPathInsideCategoryRoots(string path)
    {
        return !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) && IsInsideAnyRoot(GetCategoryRoots(), path);
    }

    /// <summary>Category folders that cannot be written right now, with the reason (for the status page).</summary>
    public IReadOnlyDictionary<string, string> GetRootProblems() => _roots.Problems;

    // ------------------------------------------------------------------------------------------------------------
    // Library index and manifest
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>The library index (category and library folders), rebuilt from disk when stale.</summary>
    private LibraryIndexSnapshot Index(IReadOnlyList<CategoryRoot>? managedRoots = null, TimeSpan? maxAge = null) =>
        _index.Get(GetScanRoots(managedRoots ?? GetManagedRoots()), maxAge);

    private LibraryIndexSnapshot RebuildIndex(IReadOnlyList<CategoryRoot>? managedRoots = null) =>
        _index.Rebuild(GetScanRoots(managedRoots ?? GetManagedRoots()));

    /// <summary>
    /// Maps torrent hash (lowercase) to every .strm path whose URL carries that hash, in the category folders and the
    /// Jellyfin library folders: the one answer to "is this torrent still used" (audit F10). Served from the library
    /// index, without reading the disk.
    /// </summary>
    public Dictionary<string, List<string>> BuildStrmIndex()
    {
        return Index().ToHashIndex();
    }

    /// <summary>True when a .strm of the library still plays the torrent.</summary>
    public bool IsTorrentReferenced(string hash)
    {
        return Index().FilesOf(hash).Any(s => File.Exists(s.Path));
    }

    /// <summary>A copy of the library manifest entry of a torrent, if it has one.</summary>
    public ManifestEntry? GetManifestEntry(string hash)
    {
        return _manifest.TryGet(hash, out var entry) ? entry : null;
    }

    /// <summary>The number of torrents the library manifest records.</summary>
    public int GetManifestCount() => _manifest.Count;

    /// <summary>When the library on disk was first recorded in the manifest (null before the first sync after the update).</summary>
    public DateTime? GetManifestAdoptedUtc() => _manifest.AdoptedUtc;

    /// <summary>A copy of every library manifest entry (hash → entry).</summary>
    public IReadOnlyDictionary<string, ManifestEntry> GetManifestEntries() => _manifest.Snapshot();

    /// <summary>Asks Jellyfin for the refreshes still waiting in the notifier (the plugin is stopping).</summary>
    public void Dispose()
    {
        _notifier.Dispose();
        GC.SuppressFinalize(this);
    }

    private FileTransaction BeginTransaction(string label) => new(_journalDir, _logger, label, IsPathAvailable)
    {
        // Jellyfin's library monitor looks away from the folders a transaction changes (as around Jellyfin's own NFO
        // saves) and comes back 45 seconds after the transaction finished; the plugin reports the changes itself
        // (LibraryChangeNotifier). Otherwise a library with real-time monitoring refreshes them again, and rebases to the
        // library root when two sibling folders change within its delay.
        BeforeChange = dir => _notifier.LookAway(dir),
        Finished = dirs => _notifier.LookBack(dirs)
    };

    // Notices for the status page (renumbered torrents, journals set aside), newest last, bounded.
    private readonly List<string> _notices = new();
    private bool _recoveryChecked;

    private (DateTime At, List<string> Paths)? _jellyfinItemPaths;

    // When this engine started: how old a crash journal is counts from here, not from the first operation.
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    private void Notice(string message)
    {
        lock (_notices)
        {
            _notices.Add($"{DateTime.UtcNow:yyyy-MM-dd HH:mm} {message}");
            if (_notices.Count > 50)
            {
                _notices.RemoveAt(0);
            }
        }
    }

    /// <summary>What the library engine wants an administrator to know: renumbered torrents, journals set aside, folders gone.</summary>
    public IReadOnlyList<string> GetLibraryNotices()
    {
        var list = new List<string>();
        lock (_notices)
        {
            list.AddRange(_notices);
        }

        foreach (var journal in FileTransaction.SetAsideJournals(_journalDir))
        {
            list.Add("journal set aside: " + journal + " (an interrupted change that was not taken back automatically)");
        }

        return list;
    }

    /// <summary>True when the root holding <paramref name="path"/> can be used now (a journal never touches an unmounted disk).</summary>
    private bool IsPathAvailable(string path)
    {
        var canonical = Canonicalize(path);
        if (canonical == null)
        {
            return false;
        }

        var root = FindContainingRoot(GetManagedRoots(), canonical);
        return root != null && _roots.IsAvailable(root.Dir, out _);
    }

    /// <summary>
    /// True when Jellyfin knows movies or series in <paramref name="root"/>: such a folder must not be empty or missing
    /// (it is then a disk that is not mounted). TorrServer's categories are no such sign: a fresh install often finds
    /// torrents in TorrServer before anything is in the library.
    /// </summary>
    private bool HasContentHint(string root)
    {
        try
        {
            var cached = _jellyfinItemPaths;
            if (cached == null || DateTime.UtcNow - cached.Value.At > TimeSpan.FromMinutes(10))
            {
                cached = (DateTime.UtcNow, JellyfinItemPaths());
                _jellyfinItemPaths = cached;
            }

            return cached.Value.Paths.Any(p => IsInsideOrEqual(root, p) && !PathEquals(root, p));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not ask Jellyfin which items it knows");
            return false;
        }
    }

    // Kept apart (and never inlined) so that a Jellyfin version without these members only fails inside the caller's try.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private List<string> JellyfinItemPaths()
    {
        var items = LibraryItems.Query(_libraryManager, new MediaBrowser.Controller.Entities.InternalItemsQuery
        {
            IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Series },
            Recursive = true
        });
        return (items ?? new List<MediaBrowser.Controller.Entities.BaseItem>())
            .Select(i => Canonicalize(i.Path))
            .OfType<string>()
            .ToList();
    }

    /// <summary>
    /// Under the engine lock, before an operation: takes back what an interrupted update left (the first time, or when a
    /// rollback could not finish), checking that the folders it names are there. See <see cref="FileTransaction.RecoverAll"/>.
    /// </summary>
    private void EnsureRecovered()
    {
        if (_recoveryChecked && !FileTransaction.HasWork(_journalDir))
        {
            return;
        }

        _recoveryChecked = true;
        try
        {
            var report = FileTransaction.RecoverAll(_journalDir, _logger, IsPathAvailable, _startedUtc);
            if (report.TakenBack + report.Stale + report.Failed > 0)
            {
                _index.Invalidate();
                Notice($"interrupted updates: {report.TakenBack} taken back, {report.Stale} set aside as too old, {report.Failed} failed");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not recover interrupted library updates");
        }
    }

    /// <summary>
    /// Seals a transaction: keeps its changes, brings the index up to date, saves the manifest and tells Jellyfin
    /// which folders changed.
    /// </summary>
    private void Complete(FileTransaction tx, IReadOnlyList<CategoryRoot>? roots = null)
    {
        tx.Commit();
        _index.Apply(tx.FinalState);
        FlushManifest();
        if (tx.HasChanges)
        {
            _notifier.NotifyChanges(tx.FinalState.Keys, tx.CreatedDirectories, tx.RemovedDirectories, tx.ChangedDirectories, roots);
            RaiseStrmFilesWritten(tx);
        }
    }

    /// <summary>
    /// Reports the stream .strm files a committed transaction left written (see <see cref="StrmFilesWritten"/>): not a
    /// placeholder, not a stand-in of a torrent whose file list is not known yet (a manifest entry marked as a stub), not
    /// a transaction that asked to stay quiet.
    /// </summary>
    private void RaiseStrmFilesWritten(FileTransaction tx)
    {
        var handler = StrmFilesWritten;
        if (handler == null || tx.QuietStrmWrites)
        {
            return;
        }

        var written = new List<string>();
        foreach (var (path, text) in tx.FinalState)
        {
            if (text == null || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var strm = LibraryIndex.ParseStrm(path, text);
            if (strm.Hash != null && !(_manifest.TryGet(strm.Hash, out var entry) && entry.Stub))
            {
                written.Add(path);
            }
        }

        if (written.Count == 0)
        {
            return;
        }

        try
        {
            handler(written);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A .strm write handler failed for {Count} file(s)", written.Count);
        }
    }

    private bool FlushManifest()
    {
        var saved = _manifest.Flush();
        if (!saved)
        {
            _logger.LogWarning("The library manifest could not be saved; placements are kept in memory and saved with the next change");
        }

        return saved;
    }

    /// <summary>
    /// The first time (and after the manifest was lost): records where every torrent's files are right now, exactly
    /// as they are on disk, so that nothing already in the library is ever moved or renamed by an update of the
    /// naming rules (invariant: an update leaves the existing library where it is). Callers hold the engine lock.
    /// </summary>
    private void EnsureAdopted()
    {
        EnsureRecovered();
        if (!_manifest.NeedsAdoption)
        {
            return;
        }

        var categoryRoots = GetCategoryRoots();
        var managedRoots = GetManagedRoots(categoryRoots);
        var snapshot = RebuildIndex(managedRoots);
        var (adopted, files) = AdoptFromDisk(snapshot, categoryRoots, managedRoots);

        // The adoption is only complete when every category folder could be read in full: a folder that is not there,
        // an empty mount point or a folder without permission would make files "unknown" that are only unseen.
        var incomplete = new List<string>();
        foreach (var root in categoryRoots)
        {
            if (!_roots.IsAvailable(root.Dir, out var reason))
            {
                if (Directory.Exists(root.Dir) || _manifest.KnowsFilesBelow(root.Dir) || HasContentHint(root.Dir))
                {
                    incomplete.Add($"{root.Name}: {reason}");
                }
            }
        }

        // Folders that could not be read do not hold the adoption up: their torrents are recorded as soon as they can be
        // read, and meanwhile nothing that could be one of them is placed anew (see UnreadableItemFolderFor).
        foreach (var unreadable in snapshot.ReadErrors)
        {
            _logger.LogWarning("The library folder {Dir} could not be read; its torrents are recorded once it can be", unreadable);
        }

        if (incomplete.Count > 0)
        {
            FlushManifest();
            _logger.LogWarning(
                "Library manifest: {Torrents} torrent(s) recorded from disk, but the adoption is not complete ({Reasons}); it is finished once every category folder can be read",
                adopted, string.Join("; ", incomplete));
            return;
        }

        // Every category folder that holds the library's files is real: mark it, so an empty mount point is told apart later.
        foreach (var root in categoryRoots)
        {
            if (Directory.Exists(root.Dir) && Directory.EnumerateFileSystemEntries(root.Dir).Any() && _manifest.KnowsFilesBelow(root.Dir))
            {
                _roots.WriteMarker(root.Dir);
            }
        }

        _manifest.MarkAdopted(DateTime.UtcNow);
        if (FlushManifest())
        {
            _logger.LogInformation(
                "Library manifest built from disk: {Torrents} torrent(s) with {Files} .strm file(s) recorded where they are; nothing was moved",
                adopted, files);
        }
    }

    // Records every torrent of the index that the manifest does not know yet (or knows without files) where it is.
    private (int Torrents, int Files) AdoptFromDisk(LibraryIndexSnapshot snapshot, IReadOnlyList<CategoryRoot> categoryRoots, IReadOnlyList<CategoryRoot> managedRoots)
    {
        var torrents = 0;
        var files = 0;
        foreach (var hash in snapshot.Hashes.ToList())
        {
            var entry = AdoptHash(hash, snapshot, categoryRoots, managedRoots, flush: false);
            if (entry != null)
            {
                torrents++;
                files += entry.Files.Count;
            }
        }

        return (torrents, files);
    }

    /// <summary>
    /// Records the files of one torrent where they are on disk. A known registration (a version, a series release) keeps
    /// its kind and folder and only gets its files; an unknown torrent becomes a movie or series of its own in the item
    /// folder its files sit in. Returns the entry, or null when the torrent has no usable files on disk or is already
    /// recorded with files.
    /// </summary>
    private ManifestEntry? AdoptHash(string hash, LibraryIndexSnapshot snapshot, IReadOnlyList<CategoryRoot> categoryRoots, IReadOnlyList<CategoryRoot> managedRoots, bool flush = true)
    {
        hash = TorrentHash.Normalize(hash);
        var known = _manifest.TryGet(hash, out var existing) ? existing : null;
        if (known != null && known.Files.Count > 0)
        {
            return null;
        }

        var onDisk = snapshot.FilesOf(hash).Where(s => s.FileIndex != null).ToList();
        if (onDisk.Count == 0)
        {
            return null;
        }

        ManifestEntry entry;
        if (known != null)
        {
            entry = known;
            var dir = Canonicalize(entry.Dir) ?? entry.Dir;
            var inside = onDisk.Where(s => IsInsideOrEqual(dir, Canonicalize(s.Path) ?? s.Path)).ToList();
            foreach (var strm in (inside.Count > 0 ? inside : onDisk).OrderBy(s => s.Path, StringComparer.Ordinal))
            {
                entry.Files.TryAdd(strm.FileIndex!.Value.ToString(CultureInfo.InvariantCulture), entry.Record(strm.Path));
            }

            entry.Category ??= GetCategoryNameForPath(entry.Dir, categoryRoots);
        }
        else
        {
            // The item folder: the top folder below the root the files are in. When the files of one torrent are in
            // several item folders, the one holding most of them.
            var groups = onDisk
                .Select(s => (Strm: s, Canonical: Canonicalize(s.Path) ?? s.Path))
                .Select(x => (x.Strm, Root: FindContainingRoot(managedRoots, x.Canonical), x.Canonical))
                .Where(x => x.Root != null)
                .Select(x => (x.Strm, x.Root, x.Canonical, ItemDir: ItemFolderOf(x.Root!.Dir, x.Canonical)))
                .GroupBy(x => x.ItemDir, PathComparer)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .ToList();
            if (groups.Count == 0)
            {
                return null;
            }

            var group = groups[0];
            var itemDir = group.Key;
            var root = group.First().Root!;
            var category = GetCategoryNameForPath(itemDir, categoryRoots);
            var categoryType = category == null ? null : GetCategoryType(category);
            var isShow = string.Equals(categoryType, "show", StringComparison.Ordinal)
                || File.Exists(Path.Combine(itemDir, "tvshow.nfo"))
                || group.Any(x => Path.GetRelativePath(itemDir, x.Canonical).Replace('\\', '/').Contains('/'));

            entry = new ManifestEntry
            {
                Kind = isShow ? ManifestEntry.KindShow : ManifestEntry.KindMovie,
                Dir = itemDir,
                Category = category,
                AddedBy = "adopted",
                AddedUtc = DateTime.UtcNow
            };

            // A version written by an old plugin version: "{folder} - {label}.strm" next to another torrent's stream.
            if (!isShow && !PathEquals(itemDir, root.Dir) && group.All(x => Path.GetFileNameWithoutExtension(x.Canonical).StartsWith(Path.GetFileName(itemDir) + " - ", StringComparison.Ordinal))
                && snapshot.StrmsBelow(itemDir).Any(s => s.Hash != null && !TorrentHash.Equal(s.Hash, hash)))
            {
                entry.Kind = ManifestEntry.KindAlternate;
                entry.StrmPath = group.First().Canonical;
            }

            foreach (var x in group.OrderBy(x => x.Canonical, StringComparer.Ordinal))
            {
                entry.Files.TryAdd(x.Strm.FileIndex!.Value.ToString(CultureInfo.InvariantCulture), entry.Record(x.Canonical));
            }
        }

        _manifest.Set(hash, entry);
        if (flush)
        {
            FlushManifest();
        }

        return entry;
    }

    // The item folder of a file below a root: the first folder below the root on the way to it (the root itself for a
    // file that lies loose in the root).
    private static string ItemFolderOf(string rootDir, string canonicalFile)
    {
        var relative = Path.GetRelativePath(rootDir, canonicalFile);
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return relative.Contains(Path.DirectorySeparatorChar) || relative.Contains(Path.AltDirectorySeparatorChar)
            ? Path.Combine(rootDir, first)
            : rootDir;
    }

    // ------------------------------------------------------------------------------------------------------------
    // .strm reading and ownership
    // ------------------------------------------------------------------------------------------------------------

    private static string? TryReadStrmText(string path) => LibraryIndex.ReadText(path, MaxStrmReadChars);

    private static string? TryReadStrmHash(string path)
    {
        var text = TryReadStrmText(path);
        return text != null && TorrentHash.TryExtractFromStrm(text, out var hash) ? hash : null;
    }

    private static bool FileOwnedBy(string strmPath, string hash)
    {
        var owner = TryReadStrmHash(strmPath);
        return owner != null && TorrentHash.Equal(owner, hash);
    }

    // Torrents the series torrent being written right now replaces (see ReplaceSeriesTorrentsAsync). Their episode
    // files are overwritten in place, so the episode keeps its file name and with it its Jellyfin item and watched
    // state. Set and cleared under the engine lock.
    private IReadOnlyCollection<string>? _superseded;

    /// <summary><see cref="IsOwnedByAnotherTorrent"/>, except that a file of a torrent being replaced is free to take.</summary>
    private bool IsTakenByAnotherTorrent(string path, string hash)
    {
        if (!IsOwnedByAnotherTorrent(path, hash))
        {
            return false;
        }

        var superseded = _superseded;
        if (superseded == null || superseded.Count == 0)
        {
            return true;
        }

        var owner = TryReadStrmHash(path);
        return owner == null || !superseded.Any(old => TorrentHash.Equal(old, owner));
    }

    /// <summary>True when the file exists and is not a .strm of <paramref name="hash"/> (another torrent's, or not ours at all).</summary>
    private static bool IsOwnedByAnotherTorrent(string path, string hash)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        var text = TryReadStrmText(path);
        if (text == null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            // empty leftover of an interrupted write: ours to replace
            return false;
        }

        if (IsPlaceholderText(text))
        {
            // a movie placeholder belongs to no torrent: the real stream takes its place
            return false;
        }

        return !(TorrentHash.TryExtractFromStrm(text, out var owner) && TorrentHash.Equal(owner, hash));
    }

    /// <summary>True when <paramref name="text"/> (the content of a .strm) contains <see cref="PlaceholderMarker"/>.</summary>
    public static bool IsPlaceholderStrmText(string? text)
    {
        return !string.IsNullOrEmpty(text) && text.Contains(PlaceholderMarker, StringComparison.OrdinalIgnoreCase);
    }

    // A placeholder as far as this engine is concerned: the marker and no torrent hash. A file that names a torrent
    // is a real stream whatever else it says.
    private static bool IsPlaceholderText(string? text)
    {
        return IsPlaceholderStrmText(text) && !TorrentHash.TryExtractFromStrm(text, out _);
    }

    private static bool IsPlaceholderStrmFile(string path)
    {
        return IsPlaceholderText(TryReadStrmText(path));
    }

    /// <summary>
    /// True when a .strm directly in <paramref name="dir"/> is not a placeholder: a real stream (or any other .strm,
    /// including one that cannot be read), which a placeholder must never take the place of.
    /// </summary>
    private static bool HasNonPlaceholderStrm(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*.strm", StrmTopLevelEnumeration).Any(f => !IsPlaceholderStrmFile(f));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The placeholder .strm files directly in <paramref name="dir"/>, in ordinal name order.</summary>
    private static List<string> FindPlaceholderStrms(string dir)
    {
        var found = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.strm", StrmTopLevelEnumeration).OrderBy(f => f, StringComparer.Ordinal))
            {
                if (IsPlaceholderStrmFile(file))
                {
                    found.Add(file);
                }
            }
        }
        catch (Exception)
        {
            // unreadable folder: no placeholders
        }

        return found;
    }
}
