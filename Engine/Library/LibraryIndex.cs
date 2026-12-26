using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// What is in the library folders, read once instead of on every request (audit F6): every .strm with the torrent and
/// file it plays (or the ids of a placeholder), the ids of every movie.nfo / tvshow.nfo, and which folders hold a real
/// video file. An immutable snapshot: the engine publishes a new one after each of its own changes and rebuilds it from
/// disk at every full sync (and when it is older than <see cref="LibraryIndex.MaxAge"/>), so readers never scan the disk
/// and never wait for the engine's lock.
/// </summary>
internal sealed class LibraryIndexSnapshot
{
    public sealed record Strm(string Path, string? Hash, int? FileIndex, string? PlaceholderQuery)
    {
        public bool IsPlaceholder => PlaceholderQuery != null;
    }

    public sealed record Nfo(string Path, bool IsSeries, IReadOnlyList<string> Keys);

    private static readonly StringComparer PathComparer = RootPolicy.PathComparer;

    private readonly Dictionary<string, Strm> _byPath;
    private readonly Dictionary<string, List<Strm>> _byHash;
    private readonly Dictionary<string, Nfo> _nfos;
    private readonly HashSet<string> _videos;

    public LibraryIndexSnapshot(long version, DateTime builtUtc, IReadOnlyList<string> scanRoots,
        Dictionary<string, Strm> byPath, Dictionary<string, Nfo> nfos, HashSet<string> videos, IReadOnlyList<string>? readErrors = null)
    {
        Version = version;
        BuiltUtc = builtUtc;
        ScanRoots = scanRoots;
        ReadErrors = readErrors ?? Array.Empty<string>();
        _byPath = byPath;
        _nfos = nfos;
        _videos = videos;
        _byHash = new Dictionary<string, List<Strm>>(StringComparer.OrdinalIgnoreCase);
        foreach (var strm in byPath.Values)
        {
            if (strm.Hash == null)
            {
                continue;
            }

            if (!_byHash.TryGetValue(strm.Hash, out var list))
            {
                _byHash[strm.Hash] = list = new List<Strm>();
            }

            list.Add(strm);
        }
    }

    public long Version { get; }

    /// <summary>When the folders were last read in full.</summary>
    public DateTime BuiltUtc { get; }

    public IReadOnlyList<string> ScanRoots { get; }

    /// <summary>Folders that could not be read in full (a folder without permission, an I/O error).</summary>
    public IReadOnlyList<string> ReadErrors { get; }

    /// <summary>True when part of <paramref name="dir"/> could not be read: what the index says about it is incomplete.</summary>
    public bool HasReadErrorsUnder(string dir) => ReadErrors.Any(e => RootPolicy.IsInsideOrEqual(dir, e) || RootPolicy.IsInsideOrEqual(e, dir));

    public int StrmCount => _byPath.Count;

    public IEnumerable<Strm> AllStrms => _byPath.Values;

    public IEnumerable<Nfo> Nfos => _nfos.Values;

    public IEnumerable<string> Hashes => _byHash.Keys;

    /// <summary>The .strm files of a torrent (any order).</summary>
    public IReadOnlyList<Strm> FilesOf(string hash) =>
        _byHash.TryGetValue(TorrentHash.Normalize(hash ?? string.Empty), out var list) ? list : Array.Empty<Strm>();

    public bool HasFiles(string hash) => FilesOf(hash).Count > 0;

    public Strm? At(string path) => _byPath.TryGetValue(path, out var strm) ? strm : null;

    /// <summary>The legacy shape: hash → every .strm path that plays it.</summary>
    public Dictionary<string, List<string>> ToHashIndex()
    {
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, list) in _byHash)
        {
            index[hash] = list.Select(s => s.Path).ToList();
        }

        return index;
    }

    public IEnumerable<Strm> StrmsBelow(string dir) => _byPath.Values.Where(s => RootPolicy.IsInsideOrEqual(dir, s.Path));

    public bool HasVideoBelow(string dir) => _videos.Any(v => RootPolicy.IsInsideOrEqual(dir, v));

    /// <summary>A snapshot with the changes of one transaction applied (path → text written, or null for deleted).</summary>
    public LibraryIndexSnapshot With(long version, IReadOnlyDictionary<string, string?> changes)
    {
        var byPath = new Dictionary<string, Strm>(_byPath, PathComparer);
        var nfos = new Dictionary<string, Nfo>(_nfos, PathComparer);
        foreach (var (path, content) in changes)
        {
            if (!ScanRoots.Any(root => RootPolicy.IsInsideOrEqual(root, path)))
            {
                continue;
            }

            var ext = Path.GetExtension(path);
            if (ext.Equals(".strm", StringComparison.OrdinalIgnoreCase))
            {
                if (content == null)
                {
                    byPath.Remove(path);
                }
                else
                {
                    byPath[path] = LibraryIndex.ParseStrm(path, content);
                }
            }
            else if (LibraryIndex.IsIdNfo(path))
            {
                if (content == null)
                {
                    nfos.Remove(path);
                }
                else
                {
                    nfos[path] = LibraryIndex.ParseNfo(path, content);
                }
            }
        }

        return new LibraryIndexSnapshot(version, BuiltUtc, ScanRoots, byPath, nfos, _videos, ReadErrors);
    }
}

/// <summary>Builds <see cref="LibraryIndexSnapshot"/>s and keeps the current one.</summary>
internal sealed class LibraryIndex
{
    /// <summary>A snapshot older than this is rebuilt on the next read: files changed by hand are seen within minutes.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    private const int MaxStrmReadChars = 4096;
    private const int MaxDepth = 16;
    private const int MaxNfoReadChars = 16384;

    private static readonly Regex PlaceholderQueryRegex =
        new(Regex.Escape(StrmEngine.PlaceholderMarker) + @"\?(?<q>[^\s#]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FileIndexRegex = new(@"[?&]index=(\d{1,9})(?:&|$|\s)", RegexOptions.Compiled);

    private static readonly Regex NfoIdRegex = new(
        @"<uniqueid[^>]*\btype\s*=\s*""(?<t>tmdb|tvdb|imdb)""[^>]*>\s*(?<v>[A-Za-z0-9]+)\s*</uniqueid>|<(?<t2>tmdbid|tvdbid|imdbid|imdb_id|id)>\s*(?<v2>[A-Za-z0-9]+)\s*</(?:tmdbid|tvdbid|imdbid|imdb_id|id)>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ImdbRegex = new(@"^tt[0-9]{1,10}$", RegexOptions.Compiled);

    // Index keys of the ids a placeholder or NFO carries: "tt0096874", "tmdb:603" (movie), "tmdbtv:1399", "tvdb:121361".
    public const string KeyTmdbMovie = "tmdb:";
    public const string KeyTmdbSeries = "tmdbtv:";
    public const string KeyTvdb = "tvdb:";

    private readonly ILogger _logger;
    private readonly object _gate = new();
    private LibraryIndexSnapshot? _current;
    private long _version;

    public LibraryIndex(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>The current snapshot without any check (may be null before the first build).</summary>
    public LibraryIndexSnapshot? Current => System.Threading.Volatile.Read(ref _current);

    /// <summary>
    /// The current snapshot when it covers <paramref name="scanRoots"/> and is younger than <see cref="MaxAge"/>;
    /// otherwise a fresh one read from disk.
    /// </summary>
    public LibraryIndexSnapshot Get(IReadOnlyList<string> scanRoots, TimeSpan? maxAge = null)
    {
        var current = Current;
        if (current != null && SameRoots(current.ScanRoots, scanRoots) && DateTime.UtcNow - current.BuiltUtc < (maxAge ?? MaxAge))
        {
            return current;
        }

        return Rebuild(scanRoots);
    }

    /// <summary>Reads the folders in full and publishes the result (unless a newer snapshot was published meanwhile).</summary>
    public LibraryIndexSnapshot Rebuild(IReadOnlyList<string> scanRoots)
    {
        long startVersion;
        lock (_gate)
        {
            startVersion = _version;
        }

        var byPath = new Dictionary<string, LibraryIndexSnapshot.Strm>(RootPolicy.PathComparer);
        var nfos = new Dictionary<string, LibraryIndexSnapshot.Nfo>(RootPolicy.PathComparer);
        var videos = new HashSet<string>(RootPolicy.PathComparer);

        var errors = new List<string>();
        foreach (var root in scanRoots)
        {
            if (!Directory.Exists(root))
            {
                // A root that is not there is the root policy's question (unavailable, or simply new), not a read error.
                continue;
            }

            // A walk of its own instead of IgnoreInaccessible: a folder that cannot be read is remembered, so that the
            // engine never takes "not seen" for "not there" (review: an unreadable season folder led to a duplicate).
            var pending = new Stack<(string Dir, int Depth)>();
            pending.Push((root, 0));
            while (pending.Count > 0)
            {
                var (dir, depth) = pending.Pop();
                try
                {
                    foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        if (entry is DirectoryInfo sub)
                        {
                            // System and hidden folders (lost+found, .Trash-1000, @eaDir, #recycle, ... see IsSystemFolder)
                            // are no part of the library; deep enough for any library, and a folder link that loops ends here.
                            if (depth < MaxDepth && !IsSystemFolder(sub.Name))
                            {
                                pending.Push((sub.FullName, depth + 1));
                            }

                            continue;
                        }

                        var file = entry.FullName;
                        var ext = Path.GetExtension(file);
                        if (ext.Equals(".strm", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!byPath.ContainsKey(file))
                            {
                                byPath[file] = ParseStrm(file, ReadText(file, MaxStrmReadChars));
                            }
                        }
                        else if (IsIdNfo(file))
                        {
                            nfos[file] = ParseNfo(file, ReadText(file, MaxNfoReadChars));
                        }
                        else if (EpisodeMatcher.IsVideoFile(file))
                        {
                            videos.Add(file);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    errors.Add(dir);
                    _logger.LogWarning("Could not read the library folder {Dir} ({Type}); nothing new is placed next to it until it can be read", dir, ex.GetType().Name);
                }
            }
        }

        lock (_gate)
        {
            if (_version != startVersion && _current != null)
            {
                // The engine published a change while the folders were read: this read may predate it. Keep the
                // published snapshot (it already has the change); a later read rebuilds.
                return _current;
            }

            var snapshot = new LibraryIndexSnapshot(++_version, DateTime.UtcNow, scanRoots.ToList(), byPath, nfos, videos, errors);
            System.Threading.Volatile.Write(ref _current, snapshot);
            return snapshot;
        }
    }

    /// <summary>Applies the files one transaction left changed to the current snapshot.</summary>
    public void Apply(IReadOnlyDictionary<string, string?> changes)
    {
        if (changes.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_current == null)
            {
                return;
            }

            System.Threading.Volatile.Write(ref _current, _current.With(++_version, changes));
        }
    }

    /// <summary>Drops the snapshot: the next read rebuilds it.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _version++;
            System.Threading.Volatile.Write(ref _current, null);
        }
    }

    private static bool SameRoots(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Count == b.Count && a.All(x => b.Contains(x, RootPolicy.PathComparer));

    // ------------------------------------------------------------------------------------------------------------
    // Parsing
    // ------------------------------------------------------------------------------------------------------------

    public static string? ReadText(string path, int maxChars)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[maxChars];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static LibraryIndexSnapshot.Strm ParseStrm(string path, string? text)
    {
        if (text != null && TorrentHash.TryExtractFromStrm(text, out var hash))
        {
            var m = FileIndexRegex.Match(text);
            int? fileIndex = m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
            return new LibraryIndexSnapshot.Strm(path, hash, fileIndex, null);
        }

        if (text != null && text.Contains(StrmEngine.PlaceholderMarker, StringComparison.OrdinalIgnoreCase))
        {
            var q = PlaceholderQueryRegex.Match(text);
            return new LibraryIndexSnapshot.Strm(path, null, null, q.Success ? q.Groups["q"].Value : string.Empty);
        }

        return new LibraryIndexSnapshot.Strm(path, null, null, null);
    }

    // Folders an operating system, a NAS or a desktop keeps for itself, by exact name: a title may well start with '#',
    // '@' or '$' ("#Alive (2020)"), and an item folder the index does not see is a torrent nothing seems to play.
    private static readonly HashSet<string> SystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "lost+found", "System Volume Information", "$RECYCLE.BIN",
        "@eaDir", "@Recycle", "@Recently-Snapshot", "#recycle", "#snapshot",
    };

    /// <summary>
    /// A folder the operating system, a NAS or a desktop keeps for itself (never part of the library): one of a fixed
    /// list of names, or a hidden folder (a leading dot: .Trash-1000, .snapshot, ...). The plugin never names a folder
    /// with a leading dot, and Jellyfin ignores hidden folders too.
    /// </summary>
    public static bool IsSystemFolder(string name) =>
        name.Length > 0 && (name[0] == '.' || SystemFolderNames.Contains(name));

    public static bool IsIdNfo(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("tvshow.nfo", StringComparison.OrdinalIgnoreCase) || name.Equals("movie.nfo", StringComparison.OrdinalIgnoreCase);
    }

    public static LibraryIndexSnapshot.Nfo ParseNfo(string path, string? text)
    {
        var isSeries = Path.GetFileName(path).Equals("tvshow.nfo", StringComparison.OrdinalIgnoreCase);
        return new LibraryIndexSnapshot.Nfo(path, isSeries, NfoIdKeys(text, isSeries));
    }

    /// <summary>The index keys of the ids an NFO carries.</summary>
    public static List<string> NfoIdKeys(string? nfo, bool isSeries)
    {
        var keys = new List<string>();
        if (string.IsNullOrEmpty(nfo))
        {
            return keys;
        }

        foreach (Match m in NfoIdRegex.Matches(nfo))
        {
            var type = (m.Groups["t"].Success ? m.Groups["t"].Value : m.Groups["t2"].Value).ToLowerInvariant();
            var value = m.Groups["v"].Success ? m.Groups["v"].Value : m.Groups["v2"].Value;
            var isNumber = value.Length is > 0 and <= 10 && value.All(char.IsAsciiDigit);
            switch (type)
            {
                case "tmdb" or "tmdbid" when isNumber:
                    keys.Add((isSeries ? KeyTmdbSeries : KeyTmdbMovie) + value);
                    break;
                case "tvdb" or "tvdbid" when isNumber && isSeries:
                    keys.Add(KeyTvdb + value);
                    break;
                case "imdb" or "imdbid" or "imdb_id" or "id" when ImdbRegex.IsMatch(value.ToLowerInvariant()):
                    keys.Add(value.ToLowerInvariant());
                    break;
            }
        }

        return keys;
    }

    /// <summary>The index keys of the ids in a placeholder query ("imdb=tt1&amp;tmdb=2&amp;kind=tv").</summary>
    public static List<string> PlaceholderKeys(string? query)
    {
        var keys = new List<string>();
        if (string.IsNullOrEmpty(query))
        {
            return keys;
        }

        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var isSeries = pairs.Any(p => p.Equals("kind=tv", StringComparison.OrdinalIgnoreCase));
        foreach (var pair in pairs)
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var name = pair[..eq].ToLowerInvariant();
            var value = pair[(eq + 1)..];
            if (name == "imdb" && ImdbRegex.IsMatch(value.ToLowerInvariant()))
            {
                keys.Add(value);
            }
            else if (name == "tmdb" && value.Length is > 0 and <= 10 && value.All(char.IsAsciiDigit))
            {
                keys.Add((isSeries ? KeyTmdbSeries : KeyTmdbMovie) + value);
            }
            else if (name == "tvdb" && value.Length is > 0 and <= 10 && value.All(char.IsAsciiDigit))
            {
                keys.Add(KeyTvdb + value);
            }
        }

        return keys;
    }
}
