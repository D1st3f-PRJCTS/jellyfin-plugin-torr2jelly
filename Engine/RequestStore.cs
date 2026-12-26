using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One "I want to watch" request as stored.</summary>
public sealed class WatchRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>movie | series.</summary>
    public string Kind { get; set; } = "movie";

    public int TmdbId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? PosterUrl { get; set; }

    /// <summary>The user the request belongs to now (the creator, or who took it over when the creator withdrew).</summary>
    public Guid UserId { get; set; }

    public string UserName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }

    /// <summary>Who created the request; it counts toward this user's quota whatever happens to it later.</summary>
    public Guid CreatedBy { get; set; }

    /// <summary>Other users who asked for the same title while this request was open.</summary>
    public List<Guid> AlsoRequestedBy { get; set; } = new();

    /// <summary>Names of the users who joined, by id (so a request taken over still shows whose it is).</summary>
    public Dictionary<Guid, string> UserNames { get; set; } = new();

    /// <summary>
    /// When the request was withdrawn or removed. Such a request is gone for everybody, but it still counts toward its
    /// creator's quota until the quota window has passed: withdrawing and asking again must not get round the limit.
    /// </summary>
    public DateTime? WithdrawnUtc { get; set; }

    [JsonIgnore]
    public bool IsWithdrawn => WithdrawnUtc != null;

    /// <summary>The user whose quota the request counts toward.</summary>
    [JsonIgnore]
    public Guid Creator => CreatedBy != Guid.Empty ? CreatedBy : UserId;

    /// <summary>pending | approved | rejected.</summary>
    public string Status { get; set; } = RequestStatus.Pending;

    public DateTime? DecidedUtc { get; set; }
    public string? DecidedBy { get; set; }

    /// <summary>Why an administrator rejected the request (shown to the user).</summary>
    public string? Note { get; set; }

    /// <summary>The placeholder folder an approved request created or found. Server-side only.</summary>
    public string? Folder { get; set; }

    /// <summary>
    /// Code of the last fulfilment step that failed (placeholder could not be written, no category, TMDb down, ...);
    /// null once the title is on its way.
    /// </summary>
    public string? Problem { get; set; }

    /// <summary>When the request was first seen fulfilled (a real stream in the library).</summary>
    public DateTime? ReadyUtc { get; set; }

    /// <summary>
    /// The title was already in the library when the request came, in a library the requester may not open. The user
    /// was not told; an administrator decides (such a request is never approved automatically).
    /// </summary>
    public bool InHiddenLibrary { get; set; }
}

public static class RequestStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
}

/// <summary>What <see cref="RequestStore.TryAdd"/> did.</summary>
public enum RequestAddOutcome
{
    Added,

    /// <summary>An open request for the same title already exists (returned instead).</summary>
    Exists,

    QuotaExceeded
}

/// <summary>
/// The requests, in a small JSON file in the plugin data folder (<c>torr2jelly-requests.json</c>). Thread-safe; every
/// read returns copies, every change is written at once (atomically).
/// </summary>
public sealed class RequestStore
{
    private const int MaxRequests = 2000;
    private static readonly TimeSpan KeepClosed = TimeSpan.FromDays(180);

    // Longer than the longest quota window (RequestsPerUserDays is at most 365).
    private static readonly TimeSpan KeepWithdrawn = TimeSpan.FromDays(366);

    private readonly ILogger<RequestStore> _logger;
    private readonly string _path;
    private readonly object _lock = new();
    private List<WatchRequest>? _items;

    public RequestStore(IApplicationPaths paths, ILogger<RequestStore> logger)
    {
        _logger = logger;
        _path = Path.Combine(paths.DataPath, "torr2jelly-requests.json");
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Every request that was not withdrawn (copies).</summary>
    public List<WatchRequest> All()
    {
        lock (_lock)
        {
            return Load().Where(r => !r.IsWithdrawn).Select(Copy).ToList();
        }
    }

    /// <summary>The request, unless it is unknown or withdrawn.</summary>
    public WatchRequest? Get(Guid id)
    {
        lock (_lock)
        {
            var found = Load().FirstOrDefault(r => r.Id == id && !r.IsWithdrawn);
            return found == null ? null : Copy(found);
        }
    }

    /// <summary>The open (pending or approved) request for this title, or null.</summary>
    public WatchRequest? FindOpen(string kind, int tmdbId)
    {
        lock (_lock)
        {
            var found = FindOpenCore(kind, tmdbId);
            return found == null ? null : Copy(found);
        }
    }

    private WatchRequest? FindOpenCore(string kind, int tmdbId) =>
        Load().FirstOrDefault(r => r.Kind == kind && r.TmdbId == tmdbId && r.Status != RequestStatus.Rejected && !r.IsWithdrawn);

    /// <summary>Whether an approved request asks for this series: its placeholder is then searched for like a series.</summary>
    public bool IsRequestedSeries(int? tmdbId)
    {
        if (tmdbId is not > 0)
        {
            return false;
        }

        lock (_lock)
        {
            return Load().Any(r => r.Kind == "series" && r.TmdbId == tmdbId && r.Status == RequestStatus.Approved && !r.IsWithdrawn);
        }
    }

    /// <summary>
    /// Requests <paramref name="userId"/> created since <paramref name="since"/> (for the quota): withdrawn, rejected
    /// and taken-over ones included.
    /// </summary>
    public int CountCreatedSince(Guid userId, DateTime since)
    {
        lock (_lock)
        {
            return CountCore(userId, since);
        }
    }

    private int CountCore(Guid userId, DateTime since) => Load().Count(r => r.Creator == userId && r.CreatedUtc >= since);

    public WatchRequest Add(WatchRequest request)
    {
        lock (_lock)
        {
            AddCore(request);
            return Copy(request);
        }
    }

    /// <summary>
    /// Adds the request unless an open request for the same title exists (that one is returned) or its creator has
    /// <paramref name="limit"/> requests since <paramref name="since"/> already (0 = no limit). Checked and added under
    /// one lock, so requests sent at the same moment cannot pass the quota together. A request for a title in a hidden
    /// library (<see cref="WatchRequest.InHiddenLibrary"/>) is the user's own: only their own open request for the
    /// title counts as existing, never somebody else's.
    /// </summary>
    public (RequestAddOutcome Outcome, WatchRequest? Request) TryAdd(WatchRequest request, int limit, DateTime since)
    {
        lock (_lock)
        {
            var open = request.InHiddenLibrary
                ? Load().FirstOrDefault(r => r.Kind == request.Kind && r.TmdbId == request.TmdbId && r.Status != RequestStatus.Rejected &&
                                             !r.IsWithdrawn && (r.UserId == request.Creator || r.AlsoRequestedBy.Contains(request.Creator)))
                : FindOpenCore(request.Kind, request.TmdbId);
            if (open != null)
            {
                return (RequestAddOutcome.Exists, Copy(open));
            }

            if (limit > 0 && CountCore(request.Creator, since) >= limit)
            {
                return (RequestAddOutcome.QuotaExceeded, null);
            }

            AddCore(request);
            return (RequestAddOutcome.Added, Copy(request));
        }
    }

    private void AddCore(WatchRequest request)
    {
        if (request.CreatedBy == Guid.Empty)
        {
            request.CreatedBy = request.UserId;
        }

        var items = Load();
        items.Add(Copy(request));
        Prune(items);
        Save();
    }

    /// <summary>Marks the request withdrawn (see <see cref="WatchRequest.WithdrawnUtc"/>); false when there is no such open one.</summary>
    public bool MarkWithdrawn(Guid id)
    {
        lock (_lock)
        {
            var found = Load().FirstOrDefault(r => r.Id == id && !r.IsWithdrawn);
            if (found == null)
            {
                return false;
            }

            found.WithdrawnUtc = Clock();
            Save();
            return true;
        }
    }

    /// <summary>Applies <paramref name="change"/> to the stored request and saves; returns the new state, or null when it is gone.</summary>
    public WatchRequest? Update(Guid id, Action<WatchRequest> change)
    {
        lock (_lock)
        {
            var found = Load().FirstOrDefault(r => r.Id == id && !r.IsWithdrawn);
            if (found == null)
            {
                return null;
            }

            change(found);
            Save();
            return Copy(found);
        }
    }

    /// <summary>Deletes the record outright (maintenance and tests); users and administrators withdraw with <see cref="MarkWithdrawn"/>.</summary>
    public bool Remove(Guid id)
    {
        lock (_lock)
        {
            var removed = Load().RemoveAll(r => r.Id == id) > 0;
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    // Closed requests (rejected, or fulfilled long ago) are dropped after half a year; the list never grows unbounded.
    private void Prune(List<WatchRequest> items)
    {
        var cutoff = Clock() - KeepClosed;
        var withdrawnCutoff = Clock() - KeepWithdrawn;
        items.RemoveAll(r => (r.IsWithdrawn && r.CreatedUtc < withdrawnCutoff) ||
                             (!r.IsWithdrawn && r.Status == RequestStatus.Rejected && (r.DecidedUtc ?? r.CreatedUtc) < cutoff) ||
                             (!r.IsWithdrawn && r.ReadyUtc != null && r.ReadyUtc < cutoff));
        // Still too many: the oldest withdrawn, then the oldest closed (rejected, fulfilled) requests go. An open request
        // is never dropped to make room: the quota is what bounds those.
        var excess = items.Count - MaxRequests;
        if (excess > 0)
        {
            var drop = items.Where(r => r.IsWithdrawn).OrderBy(r => r.CreatedUtc)
                .Concat(items.Where(r => !r.IsWithdrawn && (r.Status == RequestStatus.Rejected || r.ReadyUtc != null)).OrderBy(r => r.CreatedUtc))
                .Take(excess)
                .ToHashSet();
            items.RemoveAll(drop.Contains);
        }
    }

    private static WatchRequest Copy(WatchRequest r) =>
        JsonSerializer.Deserialize<WatchRequest>(JsonSerializer.Serialize(r))!;

    private List<WatchRequest> Load()
    {
        if (_items != null)
        {
            return _items;
        }

        try
        {
            if (File.Exists(_path))
            {
                _items = (JsonSerializer.Deserialize<List<WatchRequest>>(File.ReadAllText(_path)) ?? new List<WatchRequest>())
                    .Where(r => r != null && r.TmdbId > 0 && r.Id != Guid.Empty)
                    .GroupBy(r => r.Id)
                    .Select(g => g.First())
                    .ToList();
                return _items;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The request file could not be read ({Type}); starting empty", ex.GetType().Name);

            // Keep the unreadable file for a person to look at instead of overwriting it with an empty list.
            try
            {
                File.Copy(_path, _path + ".broken", overwrite: true);
            }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(copyError, "Could not keep a copy of the unreadable request file");
            }
        }

        _items = new List<WatchRequest>();
        return _items;
    }

    private void Save()
    {
        try
        {
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Load()));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The request file could not be written ({Type})", ex.GetType().Name);
        }
    }
}
