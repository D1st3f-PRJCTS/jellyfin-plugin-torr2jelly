using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>A tracker page that lists a torrent's release (a forum topic, a torrent's details page).</summary>
public sealed class ReleaseTopic
{
    /// <summary>The indexer's name, as search results carry it.</summary>
    public string Indexer { get; set; } = string.Empty;

    /// <summary>The page, as <see cref="ReleaseOrigins.TopicKey"/> gives it: host and topic number, nothing secret.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The release's name on that page when the torrent was taken (or recognised).</summary>
    public string? Title { get; set; }

    /// <summary>The size the indexer listed for the torrent: another size on the same page is another .torrent.</summary>
    public long Size { get; set; }

    /// <summary>The info-hash the indexer listed, when it lists them (Mazepa does).</summary>
    public string? InfoHash { get; set; }

    public DateTime? PublishedUtc { get; set; }

    /// <summary>The page the torrent was downloaded from (false for a mirror, and for every page of a recognised torrent).</summary>
    public bool Source { get; set; }

    public ReleaseTopic Clone() => (ReleaseTopic)MemberwiseClone();
}

/// <summary>Where a torrent came from: the tracker pages its release is listed on.</summary>
public sealed class ReleaseOrigin
{
    public const string SourceGrab = "grab";
    public const string SourceBootstrap = "bootstrap";

    public List<ReleaseTopic> Topics { get; set; } = new();

    /// <summary>"grab": recorded when the plugin downloaded the .torrent; "bootstrap": recognised later in a search.</summary>
    public string Source { get; set; } = SourceGrab;

    public DateTime RecordedUtc { get; set; }

    public ReleaseOrigin Clone() => new() { Topics = Topics.Select(t => t.Clone()).ToList(), Source = Source, RecordedUtc = RecordedUtc };
}

/// <summary>
/// For each torrent the plugin took from a search, the tracker page of its release. A tracker that replaces a release
/// (a new .torrent in the same topic, a trump, a deletion) changes or drops that page's entry in later searches, which is
/// how <see cref="StaleReleaseService"/> notices that a torrent is no longer the release's current one. The page is
/// recorded when the .torrent is downloaded (<see cref="TorrentGrabMemory.Remember"/>); torrents added before are
/// recognised later by their info-hash or size.
///
/// File: <c>{DataPath}/torr2jelly/release-origins.json</c>, keyed by info-hash. Holds no links with keys: a page is kept
/// as host and topic number only.
/// </summary>
public sealed class ReleaseOrigins
{
    internal const int MaxEntries = 5000;
    internal static readonly TimeSpan KeepUnheld = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    // "...-t=104652.html", "/t702288", "/t=5": a forum topic number at the end of the path (SEO links carry the
    // topic's title before it, which changes with every update of the topic).
    private static readonly Regex PathTopic = new(@"(?:^|[/\-])t=?(\d{1,12})(?:\.html?)?/?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // A personal token glued to a path segment (UNIT3D's ".../download/42115.{rsskey}").
    private static readonly Regex PathToken = new(@"\.[0-9a-fA-F]{20,}", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SecretParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "apikey", "jackett_apikey", "api_key", "api_token", "apitoken", "access_token", "auth_token", "passkey", "torrent_pass", "rsskey",
        "token", "key", "auth", "authkey", "sid", "secret", "uid", "pid"
    };

    private static readonly HashSet<string> IdParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "tid", "torrent", "torrentid", "torrent_id"
    };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly ILogger _logger;
    private Dictionary<string, ReleaseOrigin>? _entries;

    public ReleaseOrigins(IApplicationPaths paths, ILogger<ReleaseOrigins> logger)
        : this(paths.DataPath, logger)
    {
    }

    internal ReleaseOrigins(string dataPath, ILogger logger)
    {
        _path = Path.Combine(dataPath, "torr2jelly", "release-origins.json");
        _logger = logger;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    // ------------------------------------------------------------------------------------------------------------
    // Links
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A release page link with everything secret taken out (API keys, passkeys and tokens in the query or glued to a
    /// path segment, the fragment); null for anything that is not an http(s) link.
    /// </summary>
    public static string? CleanDetailsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var path = PathToken.Replace(uri.AbsolutePath, string.Empty);
        var query = string.Join("&", uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !SecretParams.Contains(Uri.UnescapeDataString(part.Split('=')[0]))));
        return uri.GetLeftPart(UriPartial.Authority) + path + (query.Length > 0 ? "?" + query : string.Empty);
    }

    /// <summary>
    /// The key of a release page: its host and its number, nothing else ("toloka.to/702288", "mazepa.to/104652",
    /// "utp.to/42115"). The same page gives the same key whatever its title or link style; null when the link carries no
    /// number. The number is, in this order: a forum topic parameter (<c>t=</c>), a topic number at the end of the path
    /// ("…-t=104652.html", "/t702288"), an id parameter, the last path segment that is a number, the last group of digits.
    /// </summary>
    public static string? TopicKey(string? detailsUrl)
    {
        var clean = CleanDetailsUrl(detailsUrl);
        if (clean == null || !Uri.TryCreate(clean, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        var parameters = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Select(kv => (Name: Uri.UnescapeDataString(kv[0]).ToLowerInvariant(), Value: kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty))
            .ToList();

        var path = uri.AbsolutePath;
        var number = parameters.FirstOrDefault(p => p.Name is "t" or "topic" && IsNumber(p.Value)).Value;
        if (string.IsNullOrEmpty(number) && PathTopic.Match(path) is { Success: true } topic)
        {
            number = topic.Groups[1].Value;
        }

        if (string.IsNullOrEmpty(number))
        {
            number = parameters.Where(p => IdParams.Contains(p.Name) && IsNumber(p.Value)).OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.Value).FirstOrDefault();
        }

        if (string.IsNullOrEmpty(number))
        {
            number = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(IsNumber);
        }

        if (string.IsNullOrEmpty(number) && LastDigits.Matches(path) is { Count: > 0 } digits)
        {
            number = digits[^1].Value;
        }

        if (string.IsNullOrEmpty(number))
        {
            return null;
        }

        var trimmed = number.TrimStart('0');
        return host + "/" + (trimmed.Length > 0 ? trimmed : "0");
    }

    private static readonly Regex LastDigits = new(@"\d{1,12}", RegexOptions.CultureInvariant);

    /// <summary>The page key of a search result: its details link, else its id when that is a lasting link to the release.</summary>
    public static string? TopicKeyOf(TorrentSearchResult release)
    {
        var key = TopicKey(release.DetailsUrl);
        if (key == null && !release.IdIsGenerated && Uri.TryCreate(release.Id, UriKind.Absolute, out var id) && id.Scheme is "http" or "https" &&
            !ProwlarrLinks.IsDownloadPath(id.AbsolutePath))
        {
            key = TopicKey(release.Id);
        }

        return key;
    }

    /// <summary>The page of a search result as a topic to remember; null when it has none.</summary>
    public static ReleaseTopic? TopicOf(TorrentSearchResult release)
    {
        var key = TopicKeyOf(release);
        return key == null
            ? null
            : new ReleaseTopic
            {
                Indexer = release.Indexer,
                Key = key,
                Title = release.Title,
                Size = release.Size,
                InfoHash = string.IsNullOrWhiteSpace(release.InfoHash) ? null : TorrentHash.Normalize(release.InfoHash),
                PublishedUtc = release.PublishDate?.ToUniversalTime()
            };
    }

    private static bool IsNumber(string value) => value.Length is > 0 and <= 12 && value.All(char.IsAsciiDigit);

    // ------------------------------------------------------------------------------------------------------------
    // Store
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Remembers that torrent <paramref name="hash"/> was downloaded from <paramref name="release"/>'s page.</summary>
    public void Record(TorrentSearchResult release, string hash)
    {
        var topic = TopicOf(release);
        if (topic == null || !TorrentHash.IsValid(TorrentHash.Normalize(hash ?? string.Empty)))
        {
            return;
        }

        try
        {
            lock (_lock)
            {
                var entries = Load();
                var key = TorrentHash.Normalize(hash!);
                if (!entries.TryGetValue(key, out var origin) || origin.Source != ReleaseOrigin.SourceGrab)
                {
                    // What the download says wins over what a search recognised.
                    origin = new ReleaseOrigin { Source = ReleaseOrigin.SourceGrab };
                    entries[key] = origin;
                }

                origin.Topics.RemoveAll(t => string.Equals(t.Key, topic.Key, StringComparison.Ordinal));
                foreach (var other in origin.Topics)
                {
                    other.Source = false;
                }

                topic.Source = true;
                origin.Topics.Add(topic);
                origin.RecordedUtc = Clock();
                Trim(entries);
                Save(entries);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not remember where a torrent came from");
        }
    }

    public ReleaseOrigin? Get(string hash)
    {
        lock (_lock)
        {
            return Load().TryGetValue(TorrentHash.Normalize(hash ?? string.Empty), out var origin) ? origin.Clone() : null;
        }
    }

    public void Set(string hash, ReleaseOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        lock (_lock)
        {
            var entries = Load();
            entries[TorrentHash.Normalize(hash)] = origin.Clone();
            Trim(entries);
            Save(entries);
        }
    }

    public void Remove(string hash)
    {
        lock (_lock)
        {
            if (Load().Remove(TorrentHash.Normalize(hash ?? string.Empty), out _))
            {
                Save(Load());
            }
        }
    }

    /// <summary>Forgets the torrents that are not held (<paramref name="held"/> false) and were recorded long enough ago.</summary>
    public int Prune(Func<string, bool> held)
    {
        lock (_lock)
        {
            var entries = Load();
            var now = Clock();
            var gone = entries.Where(e => !held(e.Key) && now - e.Value.RecordedUtc >= KeepUnheld).Select(e => e.Key).ToList();
            foreach (var key in gone)
            {
                entries.Remove(key);
            }

            if (gone.Count > 0)
            {
                Save(entries);
            }

            return gone.Count;
        }
    }

    internal int Count
    {
        get
        {
            lock (_lock)
            {
                return Load().Count;
            }
        }
    }

    private static void Trim(Dictionary<string, ReleaseOrigin> entries)
    {
        if (entries.Count <= MaxEntries)
        {
            return;
        }

        foreach (var oldest in entries.OrderBy(e => e.Value.RecordedUtc).Take(entries.Count - MaxEntries).Select(e => e.Key).ToList())
        {
            entries.Remove(oldest);
        }
    }

    private Dictionary<string, ReleaseOrigin> Load()
    {
        if (_entries != null)
        {
            return _entries;
        }

        try
        {
            if (File.Exists(_path))
            {
                var read = JsonSerializer.Deserialize<Dictionary<string, ReleaseOrigin>>(File.ReadAllText(_path), JsonOptions);
                _entries = new Dictionary<string, ReleaseOrigin>(StringComparer.OrdinalIgnoreCase);
                foreach (var (hash, origin) in read ?? new Dictionary<string, ReleaseOrigin>())
                {
                    if (TorrentHash.IsValid(TorrentHash.Normalize(hash)) && origin?.Topics != null)
                    {
                        origin.Topics.RemoveAll(t => t == null || string.IsNullOrWhiteSpace(t.Key));
                        _entries[TorrentHash.Normalize(hash)] = origin;
                    }
                }

                return _entries;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The release origin file could not be read ({Type}); starting empty", ex.GetType().Name);
        }

        _entries = new Dictionary<string, ReleaseOrigin>(StringComparer.OrdinalIgnoreCase);
        return _entries;
    }

    private void Save(Dictionary<string, ReleaseOrigin> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The release origin file could not be written ({Type})", ex.GetType().Name);
        }
    }

    internal static string Describe(ReleaseTopic topic) =>
        string.Create(CultureInfo.InvariantCulture, $"{topic.Indexer}: {topic.Key}");
}
