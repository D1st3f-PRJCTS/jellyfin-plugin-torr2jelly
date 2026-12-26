using System.Text.Json;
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

    public Guid UserId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }

    /// <summary>Other users who asked for the same title while this request was open.</summary>
    public List<Guid> AlsoRequestedBy { get; set; } = new();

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
}

public static class RequestStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
}

/// <summary>
/// The requests, in a small JSON file in the plugin data folder (<c>torr2jelly-requests.json</c>). Thread-safe; every
/// read returns copies, every change is written at once (atomically).
/// </summary>
public sealed class RequestStore
{
    private const int MaxRequests = 2000;
    private static readonly TimeSpan KeepClosed = TimeSpan.FromDays(180);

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

    public List<WatchRequest> All()
    {
        lock (_lock)
        {
            return Load().Select(Copy).ToList();
        }
    }

    public WatchRequest? Get(Guid id)
    {
        lock (_lock)
        {
            var found = Load().FirstOrDefault(r => r.Id == id);
            return found == null ? null : Copy(found);
        }
    }

    /// <summary>The open (pending or approved) request for this title, or null.</summary>
    public WatchRequest? FindOpen(string kind, int tmdbId)
    {
        lock (_lock)
        {
            var found = Load().FirstOrDefault(r => r.Kind == kind && r.TmdbId == tmdbId && r.Status != RequestStatus.Rejected);
            return found == null ? null : Copy(found);
        }
    }

    /// <summary>Whether an approved request asks for this series: its placeholder is then searched for like a series.</summary>
    public bool IsRequestedSeries(int? tmdbId)
    {
        if (tmdbId is not > 0)
        {
            return false;
        }

        lock (_lock)
        {
            return Load().Any(r => r.Kind == "series" && r.TmdbId == tmdbId && r.Status == RequestStatus.Approved);
        }
    }

    /// <summary>Requests <paramref name="userId"/> created since <paramref name="since"/> (for the quota).</summary>
    public int CountCreatedSince(Guid userId, DateTime since)
    {
        lock (_lock)
        {
            return Load().Count(r => r.UserId == userId && r.CreatedUtc >= since);
        }
    }

    public WatchRequest Add(WatchRequest request)
    {
        lock (_lock)
        {
            var items = Load();
            items.Add(Copy(request));
            Prune(items);
            Save();
            return Copy(request);
        }
    }

    /// <summary>Applies <paramref name="change"/> to the stored request and saves; returns the new state, or null when it is gone.</summary>
    public WatchRequest? Update(Guid id, Action<WatchRequest> change)
    {
        lock (_lock)
        {
            var found = Load().FirstOrDefault(r => r.Id == id);
            if (found == null)
            {
                return null;
            }

            change(found);
            Save();
            return Copy(found);
        }
    }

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
        items.RemoveAll(r => (r.Status == RequestStatus.Rejected && (r.DecidedUtc ?? r.CreatedUtc) < cutoff) ||
                             (r.ReadyUtc != null && r.ReadyUtc < cutoff));
        if (items.Count > MaxRequests)
        {
            items.RemoveRange(0, items.Count - MaxRequests);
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
