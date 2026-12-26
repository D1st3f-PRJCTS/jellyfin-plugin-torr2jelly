using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>A refresh Jellyfin is asked for: the folder item to refresh, its path, and the paths whose items get their metadata refreshed.</summary>
internal sealed record RefreshTarget(Guid ItemId, string AnchorPath, IReadOnlyList<string> Paths);

/// <summary>
/// Tells Jellyfin what the plugin just changed, so that new items appear (and removed ones go) without a library scan,
/// and only the changed items are refreshed.
/// </summary>
/// <remarks>
/// <para>
/// Targeted refresh (<see cref="NotifyChanges"/>): for each change the nearest existing folder item is refreshed through
/// <see cref="IProviderManager.QueueRefresh"/> with <see cref="MetadataRefreshOptions.RefreshPaths"/> set to the changed
/// paths, as Jellyfin's own Live TV recordings do. Refreshing a folder item validates its children, so new files become
/// items (ItemAdded fires) and vanished ones are removed (ItemRemoved fires), but only the items whose path is listed get
/// their metadata refreshed. Without RefreshPaths Jellyfin would refresh every item below the folder; and the folder
/// reported by <see cref="ILibraryMonitor.ReportFileSystemChanged"/> grows to the whole library whenever a new top-level
/// folder appears or two sibling folders change within Jellyfin's library monitor delay (FileRefresher rebases to the
/// parent). A changed item that has a folder item above it (an episode, a season, a series) now refreshes that folder
/// with only its paths listed. A movie (its folder is not an item), a new series and a series folder that is gone
/// (emptied by a merge, deleted) are anchored at the library folder itself: Jellyfin then validates the whole library
/// folder and still refreshes only the listed items' metadata, but in a shows library it also runs every series' own
/// metadata refresh (Folder.RefreshAllMetadataForContainer does that for each series, listed or not). That is cheap
/// (with 50 series about the cost of one library refresh, measured on 12.4), except with the TMDb "missing episodes"
/// import on, which then asks TMDb once per series. A version (an alternate .strm of a movie or an episode) only
/// becomes an item when its primary version is refreshed, so a changed .strm lists the file's versions too.
/// </para>
/// <para>
/// The engine also has Jellyfin's real-time monitor look away from the folders a transaction changes
/// (<see cref="LookAway"/> from <see cref="FileTransaction.BeforeChange"/>), so libraries with real-time monitoring do
/// not refresh the same changes a second time through the monitor's folder rules. The monitor then also drops a
/// folder-level report for those folders, so while it looks away (and 45 seconds after) the fallback below reports
/// with the 45-second begin/complete pair instead.
/// </para>
/// <para>
/// When IProviderManager is not available (tests) or the call is missing, the changes fall back to
/// <see cref="ILibraryMonitor.ReportFileSystemChanged"/> per folder; then to the begin/complete pair (45 seconds later);
/// and as a last resort to a library scan. Works the same in Jellyfin 10.9 to 12.x.
/// </para>
/// </remarks>
internal sealed class LibraryChangeNotifier : IDisposable
{
    private const int MaxFolderWalkDepth = 4;

    private readonly ILibraryMonitor _monitor;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;
    private readonly IProviderManager? _providers;
    private readonly IFileSystem? _fileSystem;
    private readonly object _pendingGate = new();
    private readonly List<RefreshTarget> _pending = new();
    private readonly object _lookGate = new();
    private readonly Dictionary<string, int> _lookingAway = new(RootPolicy.PathComparer);
    private DateTime _lookBackUtc;
    private Timer? _timer;
    private DateTime _firstPendingUtc;
    private bool _directCallMissing;
    private bool _disposed;
    private bool _queueMissing;

    /// <summary>
    /// How long a targeted refresh waits for more changes (restarted by each one, but never more than
    /// <see cref="MaxDelay"/> after the first). Changes the plugin makes in quick succession, such as a merge of several
    /// folders, then reach Jellyfin as one refresh instead of refreshes racing the next transaction's file moves.
    /// </summary>
    internal TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(2);

    internal TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(10);

    public LibraryChangeNotifier(ILibraryMonitor monitor, ILibraryManager libraryManager, ILogger logger, IProviderManager? providers = null, IFileSystem? fileSystem = null)
    {
        _monitor = monitor;
        _libraryManager = libraryManager;
        _logger = logger;
        _providers = providers;
        _fileSystem = fileSystem;
    }

    /// <summary>
    /// Reports the changes of a committed transaction: the files it wrote or deleted and the folders it made or removed.
    /// <paramref name="changedDirectories"/> is what the folder-level fallback reports when no targeted refresh can be
    /// queued. <paramref name="roots"/> stops the walk upward: nothing above a root is refreshed.
    /// </summary>
    public void NotifyChanges(
        IEnumerable<string> changedFiles,
        IEnumerable<string> createdDirectories,
        IEnumerable<string> removedDirectories,
        IEnumerable<string> changedDirectories,
        IReadOnlyList<CategoryRoot>? roots = null)
    {
        if (_providers == null || _fileSystem == null || _queueMissing)
        {
            Notify(changedDirectories, roots);
            return;
        }

        var files = changedFiles.ToList();
        var dirs = createdDirectories.Concat(removedDirectories).ToList();

        var (targets, unresolved) = Plan(files, dirs, roots, FindFolderItem, StrmFilesIn);
        if (unresolved.Count > 0)
        {
            Notify(unresolved, roots);
        }

        if (targets.Count == 0)
        {
            return;
        }

        lock (_pendingGate)
        {
            var now = DateTime.UtcNow;
            if (_pending.Count == 0)
            {
                _firstPendingUtc = now;
            }

            _pending.AddRange(targets);
            if (!_disposed)
            {
                var due = _firstPendingUtc + MaxDelay - now;
                var wait = due < Delay ? (due > TimeSpan.Zero ? due : TimeSpan.Zero) : Delay;
                _timer ??= new Timer(_ => FlushSafely());
                _timer.Change(wait, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        // Stopped: no timer any more, the changes go out at once.
        FlushSafely();
    }

    /// <summary>
    /// Has Jellyfin's library monitor look away from a folder the plugin is about to change
    /// (<see cref="ILibraryMonitor.ReportFileSystemChangeBeginning"/>), when the changes can be reported as targeted
    /// refreshes; <see cref="LookBack"/> ends it. Returns whether it did.
    /// </summary>
    public bool LookAway(string dir)
    {
        if (_providers == null || _fileSystem == null || _queueMissing || string.IsNullOrWhiteSpace(dir))
        {
            return false;
        }

        try
        {
            _monitor.ReportFileSystemChangeBeginning(dir);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not have the library monitor look away from {Dir}", dir);
            return false;
        }

        lock (_lookGate)
        {
            _lookingAway[dir] = _lookingAway.TryGetValue(dir, out var count) ? count + 1 : 1;
        }

        return true;
    }

    /// <summary>
    /// Ends <see cref="LookAway"/> for these folders: Jellyfin's monitor watches them again 45 seconds later
    /// (<see cref="ILibraryMonitor.ReportFileSystemChangeComplete"/>, without a refresh of its own).
    /// </summary>
    public void LookBack(IEnumerable<string> dirs)
    {
        foreach (var dir in dirs)
        {
            lock (_lookGate)
            {
                if (!_lookingAway.TryGetValue(dir, out var count))
                {
                    continue;
                }

                if (count <= 1)
                {
                    _lookingAway.Remove(dir);
                }
                else
                {
                    _lookingAway[dir] = count - 1;
                }

                var until = DateTime.UtcNow + MonitorComesBackAfter;
                if (until > _lookBackUtc)
                {
                    _lookBackUtc = until;
                }
            }

            try
            {
                _monitor.ReportFileSystemChangeComplete(dir, refreshPath: false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not have the library monitor watch {Dir} again", dir);
            }
        }
    }

    // Jellyfin's monitor ignores a folder it was told to look away from until 45 seconds after the change is complete,
    // and with it any change reported for that folder, a folder inside it or its parent; a little margin on top.
    private static readonly TimeSpan MonitorComesBackAfter = TimeSpan.FromSeconds(50);

    private bool MonitorLooksAway
    {
        get
        {
            lock (_lookGate)
            {
                return _lookingAway.Count > 0 || DateTime.UtcNow < _lookBackUtc;
            }
        }
    }

    /// <summary>Stops the timer and queues what is still pending (the plugin is stopping).</summary>
    public void Dispose()
    {
        lock (_pendingGate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }

        FlushSafely();
    }

    // A timer callback must never throw: an unhandled exception there ends the process.
    private void FlushSafely()
    {
        try
        {
            Flush();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not ask Jellyfin to refresh the changed paths");
        }
    }

    /// <summary>Queues the pending targeted refreshes now (collapsed); targets that cannot be queued go to the folder-level report.</summary>
    internal void Flush()
    {
        List<RefreshTarget> batch;
        lock (_pendingGate)
        {
            batch = Collapse(_pending);
            _pending.Clear();
        }

        var fallback = new List<string>();
        foreach (var target in batch)
        {
            if (!Queue(target))
            {
                fallback.Add(target.AnchorPath);
            }
        }

        if (fallback.Count > 0)
        {
            Notify(fallback);
        }
    }

    /// <summary>
    /// Reports whole folders (an explicit "refresh this folder"): every file and folder below each one (a few levels
    /// deep) is treated as changed, so the folder's items are refreshed without growing to the whole library.
    /// </summary>
    public void NotifyFolders(IEnumerable<string> folders, IReadOnlyList<CategoryRoot>? roots = null)
    {
        var list = folders.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        if (_providers == null || _fileSystem == null || _queueMissing)
        {
            Notify(list, roots);
            return;
        }

        var files = new List<string>();
        var dirs = new List<string>();
        foreach (var folder in list)
        {
            dirs.Add(folder);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = MaxFolderWalkDepth, IgnoreInaccessible = true };
                dirs.AddRange(Directory.EnumerateDirectories(folder, "*", options));
                files.AddRange(Directory.EnumerateFiles(folder, "*.strm", options));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not list {Folder}", folder);
            }
        }

        NotifyChanges(files, dirs, Array.Empty<string>(), list, roots);
    }

    /// <summary>
    /// Which folder items to refresh with which paths. A changed .strm is listed itself. Any other changed file (an NFO,
    /// an image) stands for the .strm it belongs to: the same-named one (a sidecar such as <c>name.nfo</c> or
    /// <c>name-thumb.jpg</c>), else its folder and every .strm in it (<c>movie.nfo</c>, <c>tvshow.nfo</c>, a poster).
    /// Folders made or removed are listed too, roots never. Each path goes to its nearest folder that exists and is a
    /// Jellyfin item (<paramref name="findFolderItem"/>), never above a root, together with the folders between them, so
    /// that the items Jellyfin creates there get their metadata as well. Paths without such a folder are returned apart.
    /// </summary>
    internal static (List<RefreshTarget> Targets, List<string> Unresolved) Plan(
        IEnumerable<string> changedFiles,
        IEnumerable<string> changedDirectories,
        IReadOnlyList<CategoryRoot>? roots,
        Func<string, Guid?> findFolderItem,
        Func<string, IEnumerable<string>> strmFilesIn)
    {
        bool IsRoot(string path) => roots != null && roots.Any(r => RootPolicy.PathEquals(RootPolicy.Canonicalize(r.Dir) ?? r.Dir, path));

        // One lookup per folder: a stream address change passes thousands of files in a few hundred folders.
        var itemCache = new Dictionary<string, Guid?>(RootPolicy.PathComparer);
        Guid? FolderItem(string path)
        {
            if (!itemCache.TryGetValue(path, out var id))
            {
                id = findFolderItem(path);
                itemCache[path] = id;
            }

            return id;
        }

        var strmCache = new Dictionary<string, List<string>>(RootPolicy.PathComparer);
        List<string> StrmsIn(string dir)
        {
            if (!strmCache.TryGetValue(dir, out var list))
            {
                list = strmFilesIn(dir).Select(RootPolicy.Canonicalize).OfType<string>().ToList();
                strmCache[dir] = list;
            }

            return list;
        }

        var paths = new HashSet<string>(RootPolicy.PathComparer);
        foreach (var file in changedFiles)
        {
            var path = RootPolicy.Canonicalize(file);
            if (path == null)
            {
                continue;
            }

            var dir = Path.GetDirectoryName(path);
            if (path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    paths.UnionWith(VersionsOf(path, StrmsIn(dir), FolderItem(dir) != null));
                }

                continue;
            }

            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            var strms = StrmsIn(dir);
            var name = Path.GetFileNameWithoutExtension(path);
            var owners = strms.Where(s => IsSidecarOf(name, Path.GetFileNameWithoutExtension(s))).ToList();
            if (owners.Count > 0)
            {
                paths.UnionWith(owners);
                continue;
            }

            if (!IsRoot(dir))
            {
                paths.Add(dir);
            }

            paths.UnionWith(strms);
        }

        foreach (var dir in changedDirectories)
        {
            var path = RootPolicy.Canonicalize(dir);
            if (path != null && !IsRoot(path))
            {
                paths.Add(path);
            }
        }

        var byItem = new Dictionary<Guid, (string Anchor, HashSet<string> Paths)>();
        var unresolved = new List<string>();
        foreach (var path in paths.OrderBy(p => p, StringComparer.Ordinal))
        {
            string? anchor = null;
            Guid itemId = Guid.Empty;
            for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if (FolderItem(current) is { } id)
                {
                    anchor = current;
                    itemId = id;
                    break;
                }

                if (IsRoot(current))
                {
                    break;
                }
            }

            if (anchor == null)
            {
                unresolved.Add(path);
                continue;
            }

            if (!byItem.TryGetValue(itemId, out var entry))
            {
                entry = (anchor, new HashSet<string>(RootPolicy.PathComparer));
                byItem[itemId] = entry;
            }

            // The path and every folder between it and the anchor: new items on the way need their metadata too.
            entry.Paths.Add(path);
            for (var between = Path.GetDirectoryName(path); !string.IsNullOrEmpty(between) && !RootPolicy.PathEquals(between, anchor) && RootPolicy.IsInsideOrEqual(anchor, between); between = Path.GetDirectoryName(between))
            {
                entry.Paths.Add(between);
            }
        }

        var targets = Collapse(byItem.Select(kv => new RefreshTarget(kv.Key, kv.Value.Anchor, kv.Value.Paths.ToList())));
        return (targets, unresolved);
    }

    /// <summary>
    /// The other versions of <paramref name="strmPath"/> among the .strm files of its folder. Jellyfin makes a version's
    /// item only while it refreshes the primary version (Video.RefreshedOwnedItems), and drops a vanished one the same way,
    /// so they all have to be listed. In a folder that is not an item (a movie's own folder) every .strm is a version of
    /// the movie; in a season (an item) only the files of the same episode (the same SxxEyy) are.
    /// </summary>
    internal static IEnumerable<string> VersionsOf(string strmPath, IEnumerable<string> folderStrms, bool folderIsItem)
    {
        if (!folderIsItem)
        {
            return folderStrms;
        }

        var episode = EpisodeKey(Path.GetFileNameWithoutExtension(strmPath));
        return episode == null
            ? Enumerable.Empty<string>()
            : folderStrms.Where(s => string.Equals(EpisodeKey(Path.GetFileNameWithoutExtension(s)), episode, StringComparison.Ordinal));
    }

    private static readonly System.Text.RegularExpressions.Regex EpisodeToken =
        new(@"(?<![A-Za-z0-9])S(\d{1,3})E(\d{1,4})(?!\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // "S01E02" in a file name, with leading zeros dropped; null when there is none.
    private static string? EpisodeKey(string name)
    {
        var match = EpisodeToken.Match(name);
        return match.Success ? $"S{int.Parse(match.Groups[1].Value)}E{int.Parse(match.Groups[2].Value)}" : null;
    }

    /// <summary>
    /// True when a file named <paramref name="name"/> belongs to the .strm <paramref name="strmName"/>: the same name, or the
    /// same name followed by a separator (<c>X.nfo</c>, <c>X-thumb.jpg</c>, <c>X.en.srt</c>), so that <c>S01E1</c> does not
    /// claim <c>S01E10.nfo</c>.
    /// </summary>
    internal static bool IsSidecarOf(string name, string strmName)
    {
        if (!name.StartsWith(strmName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Length == strmName.Length || name[strmName.Length] is '-' or '.' or '_' or ' ' or '[';
    }

    /// <summary>
    /// Folds every target that lies below another one into it (with the folders between them), so that one refresh of
    /// the upper folder validates the lower one too: Jellyfin removes what vanished before creating what is new. Two
    /// refreshes would run in no fixed order (Jellyfin's refresh queue does not keep the order of equal priorities), and a
    /// moved episode created before its old item is removed does not get the old item's watched state back (seen with
    /// Jellyfin 12.4). Targets for the same item are united.
    /// </summary>
    internal static List<RefreshTarget> Collapse(IEnumerable<RefreshTarget> targets)
    {
        var merged = new List<(Guid Id, string Anchor, HashSet<string> Paths)>();
        foreach (var entry in targets.OrderBy(t => t.AnchorPath.Length).ThenBy(t => t.AnchorPath, StringComparer.Ordinal))
        {
            var upper = merged.FindIndex(m => m.Id == entry.ItemId || RootPolicy.IsInsideOrEqual(m.Anchor, entry.AnchorPath));
            if (upper < 0)
            {
                merged.Add((entry.ItemId, entry.AnchorPath, new HashSet<string>(entry.Paths, RootPolicy.PathComparer)));
                continue;
            }

            var target = merged[upper];
            target.Paths.UnionWith(entry.Paths);
            for (var between = entry.AnchorPath; !string.IsNullOrEmpty(between) && !RootPolicy.PathEquals(between, target.Anchor); between = Path.GetDirectoryName(between))
            {
                target.Paths.Add(between);
            }
        }

        return merged
            .Select(m => new RefreshTarget(m.Id, m.Anchor, m.Paths.OrderBy(p => p, StringComparer.Ordinal).ToList()))
            .OrderBy(t => t.AnchorPath, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Reports the folders (deduplicated; a folder that no longer exists is reported through its nearest existing
    /// parent) through <see cref="ILibraryMonitor.ReportFileSystemChanged"/>. <paramref name="roots"/> stops the walk upward.
    /// </summary>
    public void Notify(IEnumerable<string> directories, IReadOnlyList<CategoryRoot>? roots = null)
    {
        var targets = Reduce(directories, roots);
        foreach (var target in targets)
        {
            Report(target);
        }
    }

    /// <summary>The folders to report: existing, distinct, and none below another one already in the list.</summary>
    internal static List<string> Reduce(IEnumerable<string> directories, IReadOnlyList<CategoryRoot>? roots)
    {
        var existing = new HashSet<string>(RootPolicy.PathComparer);
        foreach (var dir in directories)
        {
            var target = NearestExisting(dir, roots);
            if (target != null)
            {
                existing.Add(target);
            }
        }

        // A changed folder whose parent is reported too adds nothing: Jellyfin refreshes the parent with its children.
        return existing
            .Where(d => !existing.Any(other => !RootPolicy.PathEquals(other, d) && RootPolicy.IsInsideOrEqual(other, d)))
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();
    }

    private static string? NearestExisting(string dir, IReadOnlyList<CategoryRoot>? roots)
    {
        var current = RootPolicy.Canonicalize(dir);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            if (roots != null && roots.Any(r => RootPolicy.PathEquals(r.Dir, current)))
            {
                return null;
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    // A folder that exists and is a Jellyfin item. A folder that is gone may still have its item: skipping it lets the
    // refresh go to the first parent that exists, which then drops the vanished children.
    private Guid? FindFolderItem(string path)
    {
        if (!Directory.Exists(path))
        {
            return null;
        }

        try
        {
            var item = _libraryManager.FindByPath(path, true);
            return item == null || item.Id == Guid.Empty ? null : item.Id;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not look up the library item of {Path}", path);
            return null;
        }
    }

    private static IEnumerable<string> StrmFilesIn(string dir)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.strm").ToList() : Enumerable.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Enumerable.Empty<string>();
        }
    }

    private bool Queue(RefreshTarget target)
    {
        try
        {
            QueueRefresh(target);
            _logger.LogInformation("Asked Jellyfin to refresh {Count} path(s) below {Path}", target.Paths.Count, target.AnchorPath);
            return true;
        }
        catch (Exception ex) when (ex is MissingMethodException or MissingFieldException or TypeLoadException)
        {
            _queueMissing = true;
            _logger.LogWarning("This Jellyfin version cannot queue a targeted refresh ({Type}); reporting changed folders instead", ex.GetType().Name);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Queueing the refresh of {Path} failed", target.AnchorPath);
            return false;
        }
    }

    // Kept apart (and never inlined) so that a Jellyfin version without these members fails inside Queue's try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void QueueRefresh(RefreshTarget target)
        => _providers!.QueueRefresh(
            target.ItemId,
            new MetadataRefreshOptions(new DirectoryService(_fileSystem!)) { RefreshPaths = target.Paths.ToArray() },
            RefreshPriority.High);

    private void Report(string path)
    {
        // While the monitor looks away from the plugin's own changes it would drop a direct report for those folders:
        // the report then goes out when the monitor watches again (45 seconds), as the begin/complete pair does.
        if (MonitorLooksAway)
        {
            try
            {
                _monitor.ReportFileSystemChangeComplete(path, refreshPath: true);
                _logger.LogInformation("Asked Jellyfin to refresh {Path} in 45 seconds, once its library monitor watches the plugin's folders again", path);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ReportFileSystemChangeComplete failed for {Path}", path);
            }
        }

        if (!_directCallMissing)
        {
            try
            {
                ReportChanged(path);
                _logger.LogInformation("Asked Jellyfin to refresh {Path}", path);
                return;
            }
            catch (MissingMethodException)
            {
                _directCallMissing = true;
                _logger.LogWarning("This Jellyfin version has no ReportFileSystemChanged; using the slower begin/complete notification");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ReportFileSystemChanged failed for {Path}", path);
            }
        }

        try
        {
            _monitor.ReportFileSystemChangeBeginning(path);
            _monitor.ReportFileSystemChangeComplete(path, refreshPath: true);
            _logger.LogInformation("Targeted library change reported to Jellyfin for {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to report the change of {Path} to Jellyfin; queueing a library scan", path);
            try
            {
                _libraryManager.QueueLibraryScan();
            }
            catch (Exception scanEx)
            {
                _logger.LogWarning(scanEx, "Failed to queue a library scan");
            }
        }
    }

    // Kept apart (and never inlined) so that a Jellyfin version without this member fails inside Report's try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReportChanged(string path) => _monitor.ReportFileSystemChanged(path);
}
