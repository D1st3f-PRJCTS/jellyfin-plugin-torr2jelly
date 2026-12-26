using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// What the automatic picks learnt from the .torrent files they downloaded, so that the same file is not downloaded
/// again only to be refused again: on a private tracker every download is a grab that counts. A release is
/// remembered by the indexer's own id for it (Prowlarr's guid: the release page on the tracker) and the size the
/// indexer reported; a tracker that updates a release (one more episode) changes its size, so the update is
/// downloaded as a new file. The download link is no key: Prowlarr and Jackett hand out proxied links whose
/// encrypted part differs in every answer.
///
/// Only facts are kept: the torrent's info-hash, a refusal that does not depend on the settings (another title in
/// the files, several movies, unsafe files, a wrong hash), a separate Ukrainian audio file, the size of the movie
/// file and, for series, the episodes inside with their sizes. Size limits, "Ukrainian required" and the wanted
/// episodes are judged again on these facts each time, so a changed profile or a newly missing episode is never
/// answered from memory.
/// </summary>
public sealed class TorrentGrabMemory
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private const int MaxRecords = 3000;

    /// <summary>The refusals that the torrent's own files decide, whatever the settings.</summary>
    internal static readonly HashSet<string> LastingRejections = new(StringComparer.Ordinal)
    {
        "hash_mismatch", "not_single_movie", "unsafe_files", "ambiguous_files", "file_title_mismatch"
    };

    private readonly ILogger<TorrentGrabMemory> _logger;
    private readonly string _path;
    private readonly object _lock = new();
    private readonly ReleaseOrigins? _origins;
    private Dictionary<string, GrabRecord>? _records;
    private bool _dirty;

    public TorrentGrabMemory(IApplicationPaths paths, ILogger<TorrentGrabMemory> logger, ReleaseOrigins? origins = null)
    {
        _logger = logger;
        _path = Path.Combine(paths.DataPath, "torr2jelly-grabs.json");
        _origins = origins;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public sealed class GrabRecord
    {
        public string Key { get; set; } = string.Empty;
        public string Hash { get; set; } = string.Empty;
        public DateTime AtUtc { get; set; }

        /// <summary>One of <see cref="LastingRejections"/>, or null.</summary>
        public string? Rejection { get; set; }

        /// <summary>
        /// The title the files were checked against ("imdb:tt…" / "tmdb:…"), for a refusal that depends on it
        /// (file_title_mismatch): it holds only for that title.
        /// </summary>
        public string? Subject { get; set; }

        /// <summary>The remembered refusal, when it holds for <paramref name="subject"/>.</summary>
        public string? RejectionFor(string? subject) =>
            Rejection == "file_title_mismatch" && !string.Equals(Subject, subject, StringComparison.OrdinalIgnoreCase) ? null : Rejection;

        /// <summary>Separate audio files whose path names a language (see <see cref="ExternalAudio"/>): language → path.</summary>
        public Dictionary<string, string>? ExternalAudioFiles { get; set; }

        /// <summary>Records of releases up to 1.10: a separate audio file that names Ukrainian. Read as "uk".</summary>
        public string? ExternalUkrainianFile { get; set; }

        /// <summary>The separate audio file in <paramref name="language"/>, or null.</summary>
        public string? ExternalFileFor(string? language)
        {
            if (string.IsNullOrEmpty(language))
            {
                return null;
            }

            if (ExternalAudioFiles != null && ExternalAudioFiles.TryGetValue(language, out var path))
            {
                return path;
            }

            return language == "uk" && ExternalAudioFiles == null ? ExternalUkrainianFile : null;
        }

        /// <summary>The size of the movie file, for a movie.</summary>
        public long? MainBytes { get; set; }

        /// <summary>The episodes inside ("S01E02") with the size of each, for a series torrent.</summary>
        public Dictionary<string, long>? Episodes { get; set; }

        public bool HasEpisodes => Episodes != null;

        public HashSet<(int Season, int Episode)> EpisodeSet() =>
            (Episodes ?? new Dictionary<string, long>()).Keys.Select(Parse).Where(e => e != null).Select(e => e!.Value).ToHashSet();

        /// <summary>The average size of the <paramref name="episodes"/> that are inside, or null.</summary>
        public long? EpisodeBytes(IEnumerable<(int Season, int Episode)> episodes)
        {
            var sizes = episodes.Select(Tag).Where(t => Episodes != null && Episodes.ContainsKey(t)).Select(t => Episodes![t]).ToList();
            return sizes.Count == 0 ? null : (long)sizes.Average();
        }
    }

    /// <summary>
    /// The key of a release: the indexer and its id for the release (as <c>TorrentSearchService.MergeDistinct</c>
    /// tells releases apart), with the size the indexer reported. When the id was made up for one answer, the
    /// indexer, the release's name and its size stand in (the same indexer does not list two releases of the same
    /// name and size); the download link is no key, it may change with every answer. Null for a nameless release
    /// without an id.
    /// </summary>
    /// The key is stored as its SHA-256: an indexer's id may be a tracker URL that carries a personal passkey.
    public static string? KeyOf(TorrentSearchResult release)
    {
        var raw = RawKeyOf(release);
        return raw == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    /// <summary>The key before hashing (see <see cref="KeyOf"/>).</summary>
    internal static string? RawKeyOf(TorrentSearchResult release)
    {
        var size = "|" + release.Size.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(release.Id) && !release.IdIsGenerated)
        {
            return "id:" + release.Indexer + "\u001f" + release.Id.Trim() + size;
        }

        return string.IsNullOrWhiteSpace(release.Title) ? null : "name:" + release.Indexer + "\u001f" + release.Title.Trim() + size;
    }

    /// <summary>
    /// Marks a remembered release as seen now (its torrent is in TorrServer or the library): a release that is held
    /// is never downloaded again only because the record grew old. Written with the next <see cref="Remember"/> or
    /// <see cref="Flush"/> (at the end of a run), not on every hit.
    /// </summary>
    public void Refresh(TorrentSearchResult release)
    {
        var key = KeyOf(release);
        if (key == null)
        {
            return;
        }

        lock (_lock)
        {
            if (Load().TryGetValue(key, out var record))
            {
                record.AtUtc = Clock();
                _dirty = true;
            }
        }
    }

    /// <summary>Writes what <see cref="Refresh"/> changed, if anything.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (_dirty && _records != null)
            {
                Save(_records);
            }
        }
    }

    /// <summary>What is known about <paramref name="release"/> from an earlier download (at most <see cref="Lifetime"/> ago).</summary>
    public GrabRecord? Recall(TorrentSearchResult release)
    {
        var key = KeyOf(release);
        if (key == null)
        {
            return null;
        }

        lock (_lock)
        {
            return Load().TryGetValue(key, out var record) && Clock() - record.AtUtc < Lifetime ? record : null;
        }
    }

    /// <summary>
    /// Remembers what the downloaded <paramref name="metadata"/> of <paramref name="release"/> showed.
    /// <paramref name="rejection"/> is kept only when it is one of <see cref="LastingRejections"/>.
    /// </summary>
    public void Remember(TorrentSearchResult release, TorrentMetadata metadata, string? rejection, long? mainBytes = null, bool episodes = false, string? subject = null)
    {
        // The page the torrent came from, for the check of stale releases: only a torrent its own files did not refuse
        // can end up in the library (the record of one that does not is forgotten after a while).
        if (rejection == null && metadata != null)
        {
            _origins?.Record(release, metadata.Hash);
        }

        var key = KeyOf(release);
        if (key == null || metadata == null)
        {
            return;
        }

        try
        {
            var record = new GrabRecord
            {
                Key = key,
                Hash = TorrentHash.Normalize(metadata.Hash),
                AtUtc = Clock(),
                Rejection = rejection != null && LastingRejections.Contains(rejection) ? rejection : null,
                Subject = subject,
                ExternalAudioFiles = ExternalAudio.TrackFiles(metadata),
                MainBytes = mainBytes,
                Episodes = episodes ? EpisodeSizes(metadata) : null
            };

            lock (_lock)
            {
                var records = Load();
                records[key] = record;
                var now = Clock();
                foreach (var old in records.Where(r => now - r.Value.AtUtc >= Lifetime).Select(r => r.Key).ToList())
                {
                    records.Remove(old);
                }

                if (records.Count > MaxRecords)
                {
                    foreach (var oldest in records.OrderBy(r => r.Value.AtUtc).Take(records.Count - MaxRecords).Select(r => r.Key).ToList())
                    {
                        records.Remove(oldest);
                    }
                }

                Save(records);
            }
        }
        catch (Exception ex)
        {
            // A forgotten grab only costs one more download.
            _logger.LogDebug(ex, "Could not remember a downloaded .torrent");
        }
    }

    /// <summary>The title a movie's files are checked against, for <see cref="GrabRecord.Subject"/>.</summary>
    public static string? SubjectOf(string? imdbId, int? tmdbId) =>
        !string.IsNullOrWhiteSpace(imdbId) ? "imdb:" + imdbId.Trim().ToLowerInvariant()
        : tmdbId is > 0 ? "tmdb:" + tmdbId.Value.ToString(CultureInfo.InvariantCulture)
        : null;

    /// <summary>The episodes in a torrent's video files, numbered the way a sync names them, with the size of one.</summary>
    internal static Dictionary<string, long> EpisodeSizes(TorrentMetadata metadata)
    {
        // The files' own numbers (no season map), read exactly as the library reads them.
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        var lengths = metadata.Files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).GroupBy(f => f.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Length, StringComparer.Ordinal);
        foreach (var file in LayoutPlanner.EpisodesOf(lengths.Keys))
        {
            var count = file.LastEpisode - file.Episode + 1;
            for (var episode = file.Episode; episode <= file.LastEpisode; episode++)
            {
                map[Tag((file.Season, episode))] = lengths[file.Path] / Math.Max(1, count);
            }
        }

        return map;
    }

    private static string Tag((int Season, int Episode) e) => $"S{e.Season:D2}E{e.Episode:D2}";

    private static (int, int)? Parse(string tag) =>
        tag.Length >= 6 && tag[0] == 'S' && tag.IndexOf('E', 1) is var at and > 1 &&
        int.TryParse(tag[1..at], NumberStyles.None, CultureInfo.InvariantCulture, out var season) &&
        int.TryParse(tag[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var episode)
            ? (season, episode)
            : null;

    private Dictionary<string, GrabRecord> Load()
    {
        if (_records != null)
        {
            return _records;
        }

        try
        {
            if (File.Exists(_path))
            {
                var list = JsonSerializer.Deserialize<List<GrabRecord>>(File.ReadAllText(_path)) ?? new List<GrabRecord>();
                _records = list.Where(r => !string.IsNullOrEmpty(r.Key)).GroupBy(r => r.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.AtUtc).First(), StringComparer.Ordinal);
                return _records;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The .torrent memory could not be read ({Type}); starting empty", ex.GetType().Name);
        }

        _records = new Dictionary<string, GrabRecord>(StringComparer.Ordinal);
        return _records;
    }

    private void Save(Dictionary<string, GrabRecord> records)
    {
        _dirty = false;
        try
        {
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(records.Values.ToList()));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The .torrent memory could not be written ({Type})", ex.GetType().Name);
        }
    }
}

/// <summary>
/// How many .torrent files one run of an automatic pick may still download. A run opens a budget around its work;
/// the budget flows into everything it awaits (<see cref="AsyncLocal{T}"/>). Outside a budget (a manual add) there is
/// no limit.
/// </summary>
public sealed class GrabBudget : IDisposable
{
    private static readonly AsyncLocal<GrabBudget?> CurrentBudget = new();
    private readonly GrabBudget? _outer;
    private int _left;

    private GrabBudget(int max, GrabBudget? outer)
    {
        _left = Math.Max(0, max);
        _outer = outer;
    }

    public static GrabBudget Begin(int max)
    {
        var budget = new GrabBudget(max, CurrentBudget.Value);
        CurrentBudget.Value = budget;
        return budget;
    }

    /// <summary>Downloads left in the current budget, or null outside one.</summary>
    public static int? Left => CurrentBudget.Value?._left;

    /// <summary>Takes one download from the current budget; false when it is spent. Always true outside a budget.</summary>
    public static bool TryTake()
    {
        var budget = CurrentBudget.Value;
        return budget == null || Interlocked.Decrement(ref budget._left) >= 0 || Restore(budget);
    }

    private static bool Restore(GrabBudget budget)
    {
        Interlocked.Increment(ref budget._left);
        return false;
    }

    public void Dispose()
    {
        if (ReferenceEquals(CurrentBudget.Value, this))
        {
            CurrentBudget.Value = _outer;
        }
    }
}

/// <summary>Ukrainian audio that comes only as a separate audio file next to the video, which a .strm cannot play.</summary>
internal static class ExternalAudio
{
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mka", ".ac3", ".eac3", ".dts", ".aac", ".flac", ".mp3", ".m4a", ".opus", ".wav", ".thd", ".mlp", ".ogg"
    };

    // A language's words in a file path ("Ukr", "Українська озвучка.mka").
    private static readonly Dictionary<string, System.Text.RegularExpressions.Regex> PathPatterns = Search.AudioLanguages.All.ToDictionary(
        l => l.Code,
        l => new System.Text.RegularExpressions.Regex(
            @"(?<![\p{L}])(?:" + string.Join("|", l.NameTokens.Select(System.Text.RegularExpressions.Regex.Escape)) + (l.Code == "uk" ? @"|українськ\w*" : string.Empty) + @")(?![\p{L}])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100)),
        StringComparer.Ordinal);

    /// <summary>The first separate audio file of <paramref name="metadata"/> whose path names <paramref name="language"/>, or null.</summary>
    public static string? TrackFile(TorrentMetadata metadata, string? language)
    {
        if (string.IsNullOrEmpty(language) || !PathPatterns.TryGetValue(language, out var pattern))
        {
            return null;
        }

        foreach (var file in metadata.Files)
        {
            if (!AudioExtensions.Contains(Path.GetExtension(file.Path)))
            {
                continue;
            }

            try
            {
                if (pattern.IsMatch(file.Path))
                {
                    return file.Path;
                }
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>For each language some separate audio file names, the first such file (null when there is none).</summary>
    public static Dictionary<string, string>? TrackFiles(TorrentMetadata metadata)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var code in PathPatterns.Keys)
        {
            if (TrackFile(metadata, code) is { } path)
            {
                found[code] = path;
            }
        }

        return found.Count > 0 ? found : null;
    }

    public static string Detail(string path, string? language) =>
        $"{Search.AudioLanguages.LabelOf(language)} лише окремим аудіофайлом ({Path.GetExtension(path).ToLowerInvariant()})";
}
