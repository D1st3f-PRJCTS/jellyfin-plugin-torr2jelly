using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Where one torrent lives in the library, as a fact rather than something recomputed from its name.
/// </summary>
public sealed class ManifestEntry
{
    /// <summary>A movie folder of its own (written by a sync of the torrent).</summary>
    public const string KindMovie = "movie";

    /// <summary>A series folder of its own (written by a sync of the torrent).</summary>
    public const string KindShow = "show";

    /// <summary>A version added next to the primary stream of an existing item. Syncs never write it.</summary>
    public const string KindAlternate = AlternateStreamEntry.KindAlternate;

    /// <summary>A release whose episodes were written into the folder of an existing series.</summary>
    public const string KindSeries = AlternateStreamEntry.KindSeries;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = KindMovie;

    /// <summary>The item folder: the movie or series folder, or the item a version / series release was added to.</summary>
    [JsonPropertyName("dir")]
    public string Dir { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string? Category { get; set; }

    /// <summary>
    /// Torrent file id → the .strm that plays it: relative to <see cref="Dir"/> (forward slashes) when inside it,
    /// otherwise absolute.
    /// </summary>
    [JsonPropertyName("files")]
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Torrent file id → the file's path inside the torrent, as it was when the .strm was placed. When the torrent's
    /// numbering changes (another TorrServer version, another engine), the .strm follows the file by this path instead of
    /// silently playing whatever file now has the old id.
    /// </summary>
    [JsonPropertyName("sources")]
    public Dictionary<string, string> Sources { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The files are a stand-in written before TorrServer had the torrent's file list.</summary>
    [JsonPropertyName("stub")]
    public bool Stub { get; set; }

    /// <summary>The .strm of a version (what discovery and the version list read).</summary>
    [JsonPropertyName("strmPath")]
    public string? StrmPath { get; set; }

    [JsonPropertyName("itemId")]
    public Guid? ItemId { get; set; }

    /// <summary>The title the torrent was added under (custom title or TorrServer's), for naming files still to come.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("tmdbId")]
    public int? TmdbId { get; set; }

    [JsonPropertyName("imdbId")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("tvdbId")]
    public int? TvdbId { get; set; }

    /// <summary>Who put it there: "user", "user:{id}", "sync", "auto-episodes", "discovery", "adopted" (found on disk).</summary>
    [JsonPropertyName("addedBy")]
    public string? AddedBy { get; set; }

    [JsonPropertyName("addedUtc")]
    public DateTime? AddedUtc { get; set; }

    /// <summary>When the plugin itself removed the torrent's files (a confirmed orphan purge): it may put them back when the torrent returns.</summary>
    [JsonPropertyName("purgedUtc")]
    public DateTime? PurgedUtc { get; set; }

    /// <summary>When the torrent's folder was found gone with its files nowhere (deleted by hand): it is never put back by a sync.</summary>
    [JsonPropertyName("folderGoneUtc")]
    public DateTime? FolderGoneUtc { get; set; }

    /// <summary>Set while the torrent is missing from TorrServer's list; the entry is forgotten after a grace period.</summary>
    [JsonPropertyName("goneSinceUtc")]
    public DateTime? GoneSinceUtc { get; set; }

    /// <summary>
    /// Season in the torrent's files → season of the series, for a release that numbers a season of the series as a
    /// title of its own (files "S01E01…" that are season 2 of the series). Every name the plugin writes for this torrent
    /// uses it; the files already written stay where they are. Null: the files' own numbers. Specials (season 0) are
    /// never renumbered. See <see cref="LayoutPlanner.NormalizeSeasonMap"/>.
    /// </summary>
    [JsonPropertyName("seasonMap")]
    public Dictionary<int, int>? SeasonMap { get; set; }

    [JsonIgnore]
    public bool IsSeries => string.Equals(Kind, KindSeries, StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsAlternate => string.Equals(Kind, KindAlternate, StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsStandalone => Kind is KindMovie or KindShow;

    /// <summary>The absolute path of a recorded file.</summary>
    public string ResolveFile(string recorded) =>
        Path.IsPathRooted(recorded) ? recorded : Path.Combine(Dir, recorded.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The value to record for <paramref name="path"/>: relative to <see cref="Dir"/> when inside it.</summary>
    public string Record(string path)
    {
        var dir = RootPolicy.Canonicalize(Dir) ?? Dir;
        var canonical = RootPolicy.Canonicalize(path) ?? path;
        return RootPolicy.IsInsideOrEqual(dir, canonical) && !RootPolicy.PathEquals(dir, canonical)
            ? Path.GetRelativePath(dir, canonical).Replace(Path.DirectorySeparatorChar, '/')
            : canonical;
    }

    /// <summary>Every recorded file as an absolute path.</summary>
    public IEnumerable<string> AllFiles() => Files.Values.Select(ResolveFile);

    public ManifestEntry Clone()
    {
        var copy = (ManifestEntry)MemberwiseClone();
        copy.Files = new Dictionary<string, string>(Files, StringComparer.Ordinal);
        copy.Sources = new Dictionary<string, string>(Sources ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        copy.SeasonMap = SeasonMap == null ? null : new Dictionary<int, int>(SeasonMap);
        return copy;
    }

    internal AlternateStreamEntry ToLegacy() => new()
    {
        TargetDir = Dir,
        ItemId = ItemId,
        StrmPath = StrmPath ?? string.Empty,
        Kind = Kind
    };
}

/// <summary>How the manifest came to be in memory.</summary>
internal enum ManifestOrigin
{
    /// <summary>No manifest file yet: it has to be built from what is on disk (the first start after the update).</summary>
    New,

    /// <summary>Read from its file.</summary>
    Loaded,

    /// <summary>The file was damaged; read from the copy kept by the previous save.</summary>
    FromBackup,

    /// <summary>Neither the file nor its copy could be read: rebuilt from disk.</summary>
    Damaged
}

/// <summary>
/// The library manifest: for every torrent the plugin placed (or found) in the library, where its files are. It is the
/// source of truth for placement, replacing the name-derived layout and <c>alternate-streams.json</c> (audit F2, F4):
/// a torrent that is in the manifest keeps its folder and file names, whatever later versions of the parsers or the
/// naming templates would compute.
///
/// File: <c>{DataPath}/torr2jelly/library-manifest.json</c>, written atomically (temporary file, then a rename), with
/// the previous version kept as <c>.bak</c>. A damaged file is set aside as <c>.corrupt</c> and the copy is read instead;
/// when that fails too, the engine rebuilds the manifest from the files on disk, which is always possible because the
/// .strm files say which torrent and file they play. The registrations of versions and series releases are also
/// written to <c>alternate-streams.json</c> as before, so going back to an older plugin version keeps them.
/// </summary>
internal sealed class LibraryManifest
{
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _legacyPath;
    private readonly ILogger _logger;
    private Dictionary<string, ManifestEntry>? _entries;
    private HashSet<string> _persisted = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _adoptedUtc;
    private bool _dirty;

    // True once the main file was read or written successfully by this process: only such a file may become the backup.
    private bool _mainVerified;

    public LibraryManifest(string dataPath, ILogger logger)
    {
        var dir = Path.Combine(dataPath, "torr2jelly");
        _path = Path.Combine(dir, "library-manifest.json");
        _legacyPath = Path.Combine(dir, "alternate-streams.json");
        _logger = logger;
    }

    public string FilePath => _path;

    public ManifestOrigin Origin { get; private set; } = ManifestOrigin.New;

    /// <summary>When the library on disk was last adopted into the manifest; null while that has never happened.</summary>
    public DateTime? AdoptedUtc
    {
        get
        {
            lock (_gate)
            {
                Load();
                return _adoptedUtc;
            }
        }
    }

    /// <summary>True while the manifest still has to be built from (or completed with) the files on disk.</summary>
    public bool NeedsAdoption
    {
        get
        {
            lock (_gate)
            {
                Load();
                return _adoptedUtc == null;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return Load().Count;
            }
        }
    }

    public bool TryGet(string hash, out ManifestEntry entry)
    {
        lock (_gate)
        {
            if (Load().TryGetValue(TorrentHash.Normalize(hash ?? string.Empty), out var found))
            {
                entry = found.Clone();
                return true;
            }
        }

        entry = new ManifestEntry();
        return false;
    }

    public bool Contains(string hash)
    {
        lock (_gate)
        {
            return Load().ContainsKey(TorrentHash.Normalize(hash ?? string.Empty));
        }
    }

    /// <summary>A copy of every entry.</summary>
    public Dictionary<string, ManifestEntry> Snapshot()
    {
        lock (_gate)
        {
            return Load().ToDictionary(e => e.Key, e => e.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Adds or replaces an entry (in memory; <see cref="Flush"/> saves). Invalid hashes are ignored.</summary>
    public void Set(string hash, ManifestEntry entry)
    {
        var key = TorrentHash.Normalize(hash ?? string.Empty);
        if (!TorrentHash.IsValid(key) || string.IsNullOrWhiteSpace(entry.Dir))
        {
            return;
        }

        lock (_gate)
        {
            var entries = Load();
            if (entries.TryGetValue(key, out var current) && SameContent(current, entry))
            {
                // Nothing changed: a sync that finds every file in place must not rewrite the manifest.
                return;
            }

            entries[key] = entry.Clone();
            _dirty = true;
        }
    }

    private static bool SameContent(ManifestEntry a, ManifestEntry b) =>
        string.Equals(JsonSerializer.Serialize(a, JsonOptions), JsonSerializer.Serialize(b, JsonOptions), StringComparison.Ordinal);

    public bool Remove(string hash)
    {
        lock (_gate)
        {
            if (!Load().Remove(TorrentHash.Normalize(hash ?? string.Empty)))
            {
                return false;
            }

            _dirty = true;
            return true;
        }
    }

    /// <summary>Marks the end of an adoption from disk.</summary>
    public void MarkAdopted(DateTime utc)
    {
        lock (_gate)
        {
            Load();
            _adoptedUtc = utc;
            _dirty = true;
        }
    }

    /// <summary>
    /// Keeps the entries of torrents TorrServer no longer lists for <paramref name="grace"/>, then forgets them; an entry
    /// whose torrent is listed again is kept as it was. Returns the number forgotten.
    /// </summary>
    public int MarkGone(Func<string, bool> isGone, DateTime now, TimeSpan grace)
    {
        lock (_gate)
        {
            var forgotten = 0;
            var entries = Load();
            foreach (var (hash, entry) in entries.ToList())
            {
                if (!isGone(hash))
                {
                    if (entry.GoneSinceUtc != null)
                    {
                        entry.GoneSinceUtc = null;
                        _dirty = true;
                    }

                    continue;
                }

                if (entry.GoneSinceUtc == null)
                {
                    entry.GoneSinceUtc = now;
                    _dirty = true;
                }
                else if (now - entry.GoneSinceUtc.Value >= grace)
                {
                    entries.Remove(hash);
                    forgotten++;
                    _dirty = true;
                }
            }

            return forgotten;
        }
    }

    /// <summary>True when an entry has a recorded file (or its folder) at or below <paramref name="dir"/>.</summary>
    public bool KnowsFilesBelow(string dir)
    {
        var canonical = RootPolicy.Canonicalize(dir);
        if (canonical == null)
        {
            return false;
        }

        lock (_gate)
        {
            foreach (var entry in Load().Values)
            {
                // Every entry counts, also one TorrServer no longer lists and a registration without files yet: each
                // says something is supposed to be in that folder.
                var entryDir = RootPolicy.Canonicalize(entry.Dir);
                if (entryDir != null && RootPolicy.IsInsideOrEqual(canonical, entryDir) && !RootPolicy.PathEquals(canonical, entryDir))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>True when the entry was in the manifest the last time it was saved successfully.</summary>
    public bool IsPersisted(string hash)
    {
        lock (_gate)
        {
            return _persisted.Contains(TorrentHash.Normalize(hash ?? string.Empty));
        }
    }

    /// <summary>Saves the manifest when anything changed since the last save. Returns false when the save failed.</summary>
    public bool Flush()
    {
        lock (_gate)
        {
            if (!_dirty)
            {
                return true;
            }

            var entries = Load();
            string? tmp = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var document = new ManifestDocument
                {
                    Schema = SchemaVersion,
                    AdoptedUtc = _adoptedUtc,
                    SavedUtc = DateTime.UtcNow,
                    Entries = new SortedDictionary<string, ManifestEntry>(entries, StringComparer.Ordinal)
                };

                var json = JsonSerializer.Serialize(document, JsonOptions);
                tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));

                // The previous version stays as the backup: a damaged write never leaves no readable copy. Only a main file
                // this process read or wrote successfully becomes the backup; a damaged one never replaces a good backup.
                if (_mainVerified && File.Exists(_path))
                {
                    File.Copy(_path, _path + ".bak", overwrite: true);
                }

                File.Move(tmp, _path, overwrite: true);
                tmp = null;
                _mainVerified = true;
                if (!File.Exists(_path + ".bak"))
                {
                    // The very first save has no previous version: its own copy is the backup.
                    File.Copy(_path, _path + ".bak");
                }

                _persisted = new HashSet<string>(entries.Keys, StringComparer.OrdinalIgnoreCase);
                _dirty = false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not save the library manifest to {File}", _path);
                return false;
            }
            finally
            {
                if (tmp != null)
                {
                    try { File.Delete(tmp); } catch (Exception) { }
                }
            }

            SaveLegacyMirror(entries);
            return true;
        }
    }

    /// <summary>Forgets everything in memory (the next access reads the file again). For tests and recovery.</summary>
    public void Reload()
    {
        lock (_gate)
        {
            _entries = null;
            _dirty = false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Loading
    // ------------------------------------------------------------------------------------------------------------

    // Must be called with _gate held.
    private Dictionary<string, ManifestEntry> Load()
    {
        if (_entries != null)
        {
            return _entries;
        }

        Dictionary<string, ManifestEntry> entries;
        DateTime? adopted;
        string? error;
        if (!File.Exists(_path))
        {
            if (!File.Exists(_path + ".bak"))
            {
                Origin = ManifestOrigin.New;
                _entries = ReadLegacy();
                _adoptedUtc = null;
                _dirty = _entries.Count > 0;
                return _entries;
            }

            _logger.LogWarning("The library manifest {File} is missing; reading its backup", _path);
        }
        else if (TryRead(_path, out entries, out adopted, out error))
        {
            Origin = ManifestOrigin.Loaded;
            _entries = entries;
            _adoptedUtc = adopted;
            _persisted = new HashSet<string>(entries.Keys, StringComparer.OrdinalIgnoreCase);
            _mainVerified = true;
            return _entries;
        }
        else
        {
            _logger.LogWarning("The library manifest {File} could not be read ({Error}); reading its backup", _path, error);
            PreserveCorrupt(_path);
        }

        if (TryRead(_path + ".bak", out entries, out adopted, out error))
        {
            Origin = ManifestOrigin.FromBackup;
            _entries = entries;
            // The backup may predate the last changes: complete it from the files on disk.
            _adoptedUtc = null;
            _dirty = true;
            _logger.LogWarning("The library manifest was restored from its backup ({Count} torrents); it is completed from the files on disk", entries.Count);
            return _entries;
        }

        _logger.LogWarning("The backup of the library manifest could not be read either ({Error}); it is rebuilt from the files on disk", error);
        Origin = ManifestOrigin.Damaged;
        _entries = ReadLegacy();
        _adoptedUtc = null;
        _dirty = true;
        return _entries;
    }

    private bool TryRead(string path, out Dictionary<string, ManifestEntry> entries, out DateTime? adopted, out string? error)
    {
        entries = new Dictionary<string, ManifestEntry>(StringComparer.OrdinalIgnoreCase);
        adopted = null;
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                error = "missing";
                return false;
            }

            var document = JsonSerializer.Deserialize<ManifestDocument>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (document == null || document.Entries == null)
            {
                error = "empty";
                return false;
            }

            if (document.Schema > SchemaVersion)
            {
                // Written by a newer plugin version: read what this version understands, but say so.
                _logger.LogWarning("The library manifest has schema {Schema}, newer than this plugin version understands ({Supported})", document.Schema, SchemaVersion);
            }

            foreach (var (hash, entry) in document.Entries)
            {
                var key = TorrentHash.Normalize(hash ?? string.Empty);
                if (entry == null || !TorrentHash.IsValid(key) || string.IsNullOrWhiteSpace(entry.Dir))
                {
                    continue;
                }

                entry.Kind = NormalizeKind(entry.Kind);
                entry.Files = new Dictionary<string, string>(entry.Files ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                entry.Sources = new Dictionary<string, string>(entry.Sources ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                entries[key] = entry;
            }

            adopted = document.AdoptedUtc;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            error = ex.GetType().Name;
            return false;
        }
    }

    internal static string NormalizeKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        ManifestEntry.KindShow => ManifestEntry.KindShow,
        ManifestEntry.KindSeries => ManifestEntry.KindSeries,
        ManifestEntry.KindAlternate => ManifestEntry.KindAlternate,
        _ => ManifestEntry.KindMovie
    };

    /// <summary>The registrations of <c>alternate-streams.json</c> (versions and series releases) as entries without files yet.</summary>
    private Dictionary<string, ManifestEntry> ReadLegacy()
    {
        var entries = new Dictionary<string, ManifestEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(_legacyPath))
            {
                return entries;
            }

            var parsed = JsonSerializer.Deserialize<Dictionary<string, AlternateStreamEntry>>(File.ReadAllText(_legacyPath, Encoding.UTF8), JsonOptions);
            foreach (var (hash, legacy) in parsed ?? new Dictionary<string, AlternateStreamEntry>())
            {
                var key = TorrentHash.Normalize(hash ?? string.Empty);
                if (legacy == null || !TorrentHash.IsValid(key) || string.IsNullOrWhiteSpace(legacy.TargetDir))
                {
                    continue;
                }

                entries[key] = new ManifestEntry
                {
                    Kind = AlternateStreamEntry.NormalizeKind(legacy.Kind),
                    Dir = legacy.TargetDir,
                    ItemId = legacy.ItemId,
                    StrmPath = string.IsNullOrWhiteSpace(legacy.StrmPath) ? null : legacy.StrmPath,
                    AddedBy = "adopted"
                };
            }

            _logger.LogInformation("Read {Count} version and series registrations from {File}", entries.Count, _legacyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Unreadable: the adoption from disk still finds every file; only the kind of some may be guessed.
            _logger.LogWarning("Could not read the old registrations in {File} ({Type}); the library is adopted from disk alone", _legacyPath, ex.GetType().Name);
        }

        return entries;
    }

    // Writes the version and series registrations in the format of older plugin versions, so a downgrade keeps them.
    private void SaveLegacyMirror(Dictionary<string, ManifestEntry> entries)
    {
        string? tmp = null;
        try
        {
            var legacy = entries.Where(e => e.Value.IsAlternate || e.Value.IsSeries)
                .ToDictionary(e => e.Key, e => e.Value.ToLegacy(), StringComparer.OrdinalIgnoreCase);
            var json = JsonSerializer.Serialize(legacy, new JsonSerializerOptions { WriteIndented = true });
            tmp = _legacyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _legacyPath, overwrite: true);
            tmp = null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write the compatibility copy {File}", _legacyPath);
        }
        finally
        {
            if (tmp != null)
            {
                try { File.Delete(tmp); } catch (Exception) { }
            }
        }
    }

    private void PreserveCorrupt(string path)
    {
        try
        {
            File.Copy(path, path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), overwrite: true);
        }
        catch (Exception)
        {
            // best effort
        }
    }

    private sealed class ManifestDocument
    {
        [JsonPropertyName("schema")]
        public int Schema { get; set; }

        [JsonPropertyName("adoptedUtc")]
        public DateTime? AdoptedUtc { get; set; }

        [JsonPropertyName("savedUtc")]
        public DateTime? SavedUtc { get; set; }

        [JsonPropertyName("entries")]
        public SortedDictionary<string, ManifestEntry>? Entries { get; set; }
    }
}
