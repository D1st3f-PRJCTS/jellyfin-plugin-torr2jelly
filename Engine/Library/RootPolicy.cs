using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// A canonical directory the engine may work inside. A category folder carries its category name; a root built from a
/// Jellyfin library location carries <see cref="RootPolicy.LibraryRootName"/> and is only ever used for explicit,
/// hash-targeted operations and for finding references (see <see cref="RootPolicy.ManagedRoots"/>).
/// </summary>
internal sealed record CategoryRoot(string Name, string Dir);

/// <summary>
/// The one answer to "where may the plugin write, and where does it look for the files of a torrent".
/// <list type="bullet">
/// <item>Category roots: where new items are written, synced and purged.</item>
/// <item>Managed roots: category roots plus Jellyfin library locations. Explicit, hash-targeted actions (delete a
/// version, delete a torrent's files) and every "is this torrent still used" check look here, so a version added to an
/// item outside the category folders is never overlooked (audit F10).</item>
/// </list>
/// A configured media root never silently "jumps" elsewhere (audit F8): when <c>MediaRootPath</c> is set, relative
/// category folders always resolve below it, and when it is missing they are unavailable rather than redirected to a
/// library location or to Jellyfin's data folder. A category root is never created when the library already knows
/// files below it (a mount that is not there), only on a fresh install.
/// </summary>
internal sealed class RootPolicy
{
    public const string LibraryRootName = "(library)";

    public static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ILibraryManager _libraryManager;
    private readonly IApplicationPaths _appPaths;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _problems = new(StringComparer.Ordinal);

    /// <summary>
    /// The file that marks a category folder the plugin knows to be real (the disk is there): written when a non-empty
    /// folder with known files is adopted, or when a fresh install creates the folder. An empty folder WITH it is a
    /// category whose items were all deleted; an empty folder WITHOUT it, where something is known to be, is a disk or
    /// share that is not mounted.
    /// </summary>
    public const string MarkerName = ".torr2jelly-root";

    /// <summary>Answers whether the library manifest knows anything below a directory (entries of torrents gone from TorrServer included).</summary>
    public Func<string, bool>? KnowsFilesBelow { get; set; }

    /// <summary>Answers whether Jellyfin or TorrServer know items in a directory (a folder that should not be empty).</summary>
    public Func<string, bool>? HasContentHint { get; set; }

    public RootPolicy(ILibraryManager libraryManager, IApplicationPaths appPaths, ILogger logger)
    {
        _libraryManager = libraryManager;
        _appPaths = appPaths;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>Roots that could not be used the last time they were checked, for the status page (folder → reason).</summary>
    public IReadOnlyDictionary<string, string> Problems => new Dictionary<string, string>(_problems, StringComparer.Ordinal);

    // ------------------------------------------------------------------------------------------------------------
    // Path helpers
    // ------------------------------------------------------------------------------------------------------------

    public static string? Canonicalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(path);
            var fsRoot = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(fsRoot) && string.Equals(full, fsRoot, PathComparison))
            {
                return full;
            }

            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool PathEquals(string a, string b) => string.Equals(a, b, PathComparison);

    /// <summary>True when <paramref name="path"/> is <paramref name="dir"/> or lies inside it. Both must be canonical.</summary>
    public static bool IsInsideOrEqual(string dir, string path)
    {
        if (PathEquals(dir, path))
        {
            return true;
        }

        var prefix = dir.EndsWith(Path.DirectorySeparatorChar) || dir.EndsWith(Path.AltDirectorySeparatorChar)
            ? dir
            : dir + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    public static CategoryRoot? FindContainingRoot(IReadOnlyList<CategoryRoot> roots, string canonicalPath)
    {
        CategoryRoot? best = null;
        foreach (var root in roots)
        {
            if (IsInsideOrEqual(root.Dir, canonicalPath) && (best == null || root.Dir.Length > best.Dir.Length))
            {
                best = root;
            }
        }

        return best;
    }

    public static bool IsInsideAnyRoot(IReadOnlyList<CategoryRoot> roots, string path)
    {
        var canonical = Canonicalize(path);
        return canonical != null && FindContainingRoot(roots, canonical) != null;
    }

    /// <summary>Roots to enumerate: distinct, with roots nested inside another root left out.</summary>
    public static List<string> GetScanRoots(IReadOnlyList<CategoryRoot> roots)
    {
        var dirs = roots.Select(r => r.Dir).Distinct(PathComparer).ToList();
        return dirs.Where(d => !dirs.Any(o => !PathEquals(o, d) && IsInsideOrEqual(o, d))).ToList();
    }

    // ------------------------------------------------------------------------------------------------------------
    // Categories
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The configured categories, plus a built-in "Movies" / "Shows" category (folders "movies" / "shows" under the
    /// media root) when the configuration has none of that type: auto-routing always needs one of each.
    /// </summary>
    public static List<CategoryMapping> GetEffectiveCategories(PluginConfiguration config)
    {
        var categories = (config.Categories ?? new List<CategoryMapping>())
            .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Name))
            .ToList();

        var fallbacks = new[]
        {
            new CategoryMapping("Movies", "movies", "movie", new List<int>(), categories.Count == 0),
            new CategoryMapping("Shows", "shows", "show", new List<int>())
        };

        foreach (var fallback in fallbacks)
        {
            if (!categories.Any(c => string.Equals(c.Type, fallback.Type, StringComparison.OrdinalIgnoreCase)) &&
                !categories.Any(c => c.Name.Equals(fallback.Name, StringComparison.OrdinalIgnoreCase)))
            {
                categories.Add(fallback);
            }
        }

        return categories;
    }

    /// <summary>
    /// The folder a category points to, without creating anything. With <c>MediaRootPath</c> set, a relative folder is
    /// always below it, even while it is missing (then the category is unavailable, see <see cref="IsAvailable"/>).
    /// Only without a configured media root are Jellyfin's libraries and its data folder used as a fallback.
    /// </summary>
    public string ResolveCategoryFolder(string? targetFolder)
    {
        if (!string.IsNullOrWhiteSpace(targetFolder) && Path.IsPathRooted(targetFolder))
        {
            return targetFolder;
        }

        var config = Config;
        if (!string.IsNullOrWhiteSpace(config.MediaRootPath))
        {
            // Never redirected: a media root that is not there makes its categories unavailable (audit F8).
            return string.IsNullOrWhiteSpace(targetFolder)
                ? config.MediaRootPath
                : Path.Combine(config.MediaRootPath, targetFolder);
        }

        // No media root configured: the historic fallbacks (libraries, then Jellyfin's data folder).
        try
        {
            var virtualFolders = _libraryManager.GetVirtualFolders();
            if (!string.IsNullOrWhiteSpace(targetFolder))
            {
                var match = virtualFolders.FirstOrDefault(vf =>
                    vf.Name.Equals(targetFolder, StringComparison.OrdinalIgnoreCase) ||
                    vf.Locations.Any(loc => loc.Contains(targetFolder, StringComparison.OrdinalIgnoreCase)));

                if (match != null && match.Locations.Length > 0 && Directory.Exists(match.Locations[0]))
                {
                    return match.Locations[0];
                }
            }

            if (virtualFolders.Count > 0 && virtualFolders[0].Locations.Length > 0 && Directory.Exists(virtualFolders[0].Locations[0]))
            {
                var baseDir = Path.GetDirectoryName(virtualFolders[0].Locations[0]) ?? virtualFolders[0].Locations[0];
                return string.IsNullOrWhiteSpace(targetFolder) ? baseDir : Path.Combine(baseDir, targetFolder);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Jellyfin library locations");
        }

        var defaultMedia = Path.Combine(_appPaths.DataPath, "media");
        return string.IsNullOrWhiteSpace(targetFolder) ? defaultMedia : Path.Combine(defaultMedia, targetFolder);
    }

    /// <summary>The safe, canonical root of a category (not checked for existence). False when it is not allowed.</summary>
    public bool TryResolveCategoryRoot(CategoryMapping category, out string dir)
    {
        dir = string.Empty;
        try
        {
            var folder = category.Folder;
            if (!string.IsNullOrWhiteSpace(folder) && !Path.IsPathRooted(folder) &&
                folder.Split('/', '\\').Any(segment => segment == ".."))
            {
                WarnOnce($"{category.Name}|{folder}", "Category '{Category}' has a folder with '..' segments ('{Folder}'); it is ignored", category.Name, folder);
                return false;
            }

            var canonical = Canonicalize(ResolveCategoryFolder(folder));
            if (canonical == null)
            {
                return false;
            }

            var unsafeReason = GetUnsafeRootReason(canonical);
            if (unsafeReason != null)
            {
                WarnOnce(canonical, "Category '{Category}' resolves to '{Folder}', which is not allowed as a category root ({Reason}); it is ignored", category.Name, canonical, unsafeReason);
                return false;
            }

            dir = canonical;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve the folder of category {Category}", category.Name);
            return false;
        }
    }

    /// <summary>The roots of all configured categories (safe, canonical, not necessarily existing).</summary>
    public List<CategoryRoot> CategoryRoots()
    {
        var roots = new List<CategoryRoot>();
        foreach (var category in GetEffectiveCategories(Config))
        {
            if (!TryResolveCategoryRoot(category, out var dir))
            {
                continue;
            }

            if (!roots.Any(r => r.Name.Equals(category.Name, StringComparison.OrdinalIgnoreCase) && PathEquals(r.Dir, dir)))
            {
                roots.Add(new CategoryRoot(category.Name, dir));
            }
        }

        return roots;
    }

    /// <summary>
    /// True when the root can be read and written right now (audit F8, review):
    /// <list type="bullet">
    /// <item>a folder with the <see cref="MarkerName"/> marker is real, even when empty;</item>
    /// <item>an empty folder without it, where the manifest knows files or Jellyfin / TorrServer know items, is a disk
    /// that is not mounted;</item>
    /// <item>a missing folder where something is known is not mounted either; otherwise it may be created when its
    /// parent exists (a fresh install, see <see cref="EnsureWritable"/>).</item>
    /// </list>
    /// </summary>
    public bool IsAvailable(string canonicalRoot, out string? reason)
    {
        var available = CheckAvailable(canonicalRoot, out reason);
        if (available)
        {
            _problems.TryRemove(canonicalRoot, out _);
        }
        else
        {
            _problems[canonicalRoot] = reason ?? "unavailable";
        }

        return available;
    }

    /// <summary>True when the folder carries the marker of a real category folder.</summary>
    public static bool HasMarker(string canonicalRoot)
    {
        try
        {
            return File.Exists(Path.Combine(canonicalRoot, MarkerName));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Marks a folder as a real category folder (see <see cref="MarkerName"/>). Best effort.</summary>
    public void WriteMarker(string canonicalRoot)
    {
        try
        {
            var marker = Path.Combine(canonicalRoot, MarkerName);
            if (Directory.Exists(canonicalRoot) && !File.Exists(marker))
            {
                File.WriteAllText(marker, "Torr2Jelly: this folder holds the plugin's library (do not delete).\n");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not mark {Folder} as a library folder", canonicalRoot);
        }
    }

    private bool CheckAvailable(string canonicalRoot, out string? reason)
    {
        reason = null;
        try
        {
            var known = KnowsFilesBelow?.Invoke(canonicalRoot) == true;
            if (Directory.Exists(canonicalRoot))
            {
                if (HasMarker(canonicalRoot))
                {
                    return true;
                }

                var empty = !Directory.EnumerateFileSystemEntries(canonicalRoot).Any();
                if (empty && known)
                {
                    reason = "the folder is empty although the library has files in it (a disk or share that is not mounted?)";
                    return false;
                }

                if (empty && HasContentHint?.Invoke(canonicalRoot) == true)
                {
                    reason = "the folder is empty although Jellyfin or TorrServer know items in it (a disk or share that is not mounted?)";
                    return false;
                }

                return true;
            }

            if (known || HasContentHint?.Invoke(canonicalRoot) == true)
            {
                reason = "the folder is missing although the library has items in it (a disk or share that is not mounted?)";
                return false;
            }

            var config = Config;
            if (!string.IsNullOrWhiteSpace(config.MediaRootPath))
            {
                var mediaRoot = Canonicalize(config.MediaRootPath);
                if (mediaRoot != null && IsInsideOrEqual(mediaRoot, canonicalRoot) && !Directory.Exists(mediaRoot))
                {
                    reason = "the configured media root folder does not exist";
                    return false;
                }
            }

            var parent = Path.GetDirectoryName(canonicalRoot);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                reason = "neither the folder nor its parent folder exists";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            reason = "the folder cannot be read (" + ex.GetType().Name + ")";
            return false;
        }
    }

    /// <summary>
    /// Makes sure a category root can be written to, creating it only where <see cref="IsAvailable"/> allows. A folder
    /// created here (a fresh install), or an existing empty one nothing is known about, gets the marker. Records the
    /// reason for the status page when it cannot. Returns false when nothing may be written below it.
    /// </summary>
    public bool EnsureWritable(CategoryRoot root, out string? reason)
    {
        if (!IsAvailable(root.Dir, out reason))
        {
            WarnOnce("unavailable|" + root.Dir, "Category '{Category}' ({Folder}) is unavailable: {Reason}; nothing is written there", root.Name, root.Dir, reason ?? string.Empty);
            return false;
        }

        try
        {
            var existed = Directory.Exists(root.Dir);
            var freshEmpty = existed && !HasMarker(root.Dir) && !Directory.EnumerateFileSystemEntries(root.Dir).Any() &&
                KnowsFilesBelow?.Invoke(root.Dir) != true && HasContentHint?.Invoke(root.Dir) != true;
            Directory.CreateDirectory(root.Dir);
            if (!existed || freshEmpty)
            {
                WriteMarker(root.Dir);
            }

            _warned.TryRemove("unavailable|" + root.Dir, out _);
            return true;
        }
        catch (Exception ex)
        {
            reason = "the folder cannot be created (" + ex.GetType().Name + ")";
            _problems[root.Dir] = reason;
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Libraries
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>The locations of all Jellyfin libraries, exactly as Jellyfin reports them. Any failure counts as "no libraries".</summary>
    public List<string> LibraryLocations()
    {
        var locations = new List<string>();
        try
        {
            var folders = _libraryManager.GetVirtualFolders();
            if (folders != null)
            {
                foreach (var folder in folders)
                {
                    foreach (var location in folder?.Locations ?? Array.Empty<string>())
                    {
                        if (!string.IsNullOrWhiteSpace(location))
                        {
                            locations.Add(location);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Jellyfin library locations");
            return new List<string>();
        }

        return locations;
    }

    /// <summary>
    /// The canonical locations of all Jellyfin libraries, through the same safety filter as the category roots, deduplicated.
    /// </summary>
    public List<CategoryRoot> LibraryRoots()
    {
        var roots = new List<CategoryRoot>();
        foreach (var location in LibraryLocations())
        {
            try
            {
                if (!Path.IsPathRooted(location) || location.Split('/', '\\').Any(segment => segment == ".."))
                {
                    WarnOnce("library|" + location, "Library location '{Location}' is not an absolute path without '..' segments; it is ignored", location);
                    continue;
                }

                var canonical = Canonicalize(location);
                if (canonical == null)
                {
                    continue;
                }

                var unsafeReason = GetUnsafeRootReason(canonical);
                if (unsafeReason != null)
                {
                    WarnOnce("library|" + canonical, "Library location '{Location}' is not allowed as a root for deleting streams ({Reason}); it is ignored", canonical, unsafeReason);
                    continue;
                }

                if (!roots.Any(r => PathEquals(r.Dir, canonical)))
                {
                    roots.Add(new CategoryRoot(LibraryRootName, canonical));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve the Jellyfin library location {Location}", location);
            }
        }

        return roots;
    }

    /// <summary>
    /// Category roots plus library roots (a library root equal to a category root is listed once, as the category).
    /// The one set of roots to look in for a torrent's files: references, explicit deletes, targets chosen by the user.
    /// </summary>
    public List<CategoryRoot> ManagedRoots(IReadOnlyList<CategoryRoot>? categoryRoots = null)
    {
        var roots = new List<CategoryRoot>(categoryRoots ?? CategoryRoots());
        foreach (var libraryRoot in LibraryRoots())
        {
            if (!roots.Any(r => PathEquals(r.Dir, libraryRoot.Dir)))
            {
                roots.Add(libraryRoot);
            }
        }

        return roots;
    }

    /// <summary>True when the canonical directory is a category root or (unfiltered) library location itself.</summary>
    public bool IsCategoryOrLibraryRoot(string canonicalDir, IReadOnlyList<CategoryRoot> roots)
    {
        if (roots.Any(r => PathEquals(r.Dir, canonicalDir)))
        {
            return true;
        }

        // Deliberately the unfiltered locations: an item folder must never be any library location, even one the
        // safety filter of LibraryRoots would not accept as a deletion root.
        foreach (var location in LibraryLocations())
        {
            var canonical = Canonicalize(location);
            if (canonical != null && PathEquals(canonical, canonicalDir))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A root must never be a filesystem root, and must never contain Jellyfin's own data, config, cache, log or plugin
    /// directories (e.g. a category folder of "/config").
    /// </summary>
    public string? GetUnsafeRootReason(string canonicalRoot)
    {
        var fsRoot = Path.GetPathRoot(canonicalRoot);
        if (!string.IsNullOrEmpty(fsRoot) && PathEquals(fsRoot, canonicalRoot))
        {
            return "filesystem root";
        }

        var protectedPaths = new (string Label, string? Dir)[]
        {
            ("program data", SafeGet(() => _appPaths.ProgramDataPath)),
            ("data", SafeGet(() => _appPaths.DataPath)),
            ("configuration", SafeGet(() => _appPaths.ConfigurationDirectoryPath)),
            ("cache", SafeGet(() => _appPaths.CachePath)),
            ("log", SafeGet(() => _appPaths.LogDirectoryPath)),
            ("plugins", SafeGet(() => _appPaths.PluginsPath))
        };

        foreach (var (label, dir) in protectedPaths)
        {
            var canonicalProtected = Canonicalize(dir);
            if (canonicalProtected != null && IsInsideOrEqual(canonicalRoot, canonicalProtected))
            {
                return $"it contains the Jellyfin {label} directory";
            }
        }

        return null;
    }

    private static string? SafeGet(Func<string?> get)
    {
        try
        {
            return get();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void WarnOnce(string key, string message, params object[] args)
    {
        if (_warned.TryAdd(key, 0))
        {
            _logger.LogWarning(message, args);
        }
    }
}
