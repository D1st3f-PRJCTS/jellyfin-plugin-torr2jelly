using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Jellyfin keeps watched state by ids (the series' ids plus the episode number, the movie's ids), not by the file.
/// A file the plugin adds on its own (a new episode, a placeholder movie that got its release) can therefore arrive
/// already marked watched, carried over from a missing episode, a series marked watched as a whole, a placeholder or a
/// Trakt import. This guard takes that mark off exactly those files: the services register what they add
/// (<see cref="MarkFresh"/>), and when Jellyfin creates the item the mark is removed for every user, unless the user
/// played it after it was added. Nothing else in the library is ever touched, whatever its play count says (external
/// players do not always count plays).
///
/// The user API differs between Jellyfin releases (the <c>User</c> type moved to another assembly in 10.11), so users
/// and the per-user calls are resolved by reflection; everything else is the same in every supported release.
/// </summary>
public sealed class WatchedStateGuard : IHostedService, IDisposable
{
    // Jellyfin re-attaches the user data of a new item by its keys around the time the item is added: look twice.
    private static readonly TimeSpan[] Checks = { TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10) };
    private static readonly TimeSpan FreshFor = TimeSpan.FromHours(24);

    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly ILogger<WatchedStateGuard> _logger;
    private readonly ConcurrentDictionary<string, DateTime> _fresh = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, (DateTime AddedAt, DateTime SeenAt)> _queue = new();
    private readonly object _saveLock = new();
    private Timer? _timer;
    private int _warned;

    public WatchedStateGuard(ILibraryManager library, IUserDataManager userData, IUserManager users, ILogger<WatchedStateGuard> logger)
    {
        _library = library;
        _userData = userData;
        _users = users;
        _logger = logger;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// Where the pending files survive a restart of Jellyfin: <c>{DataPath}/torr2jelly/watched-guard.json</c>. It only
    /// ever lists files the plugin added itself (paths before Jellyfin created the item, item ids after). <c>null</c>
    /// keeps everything in memory.
    /// </summary>
    internal string? StatePath
    {
        // Resolved at use (Load, Save), not when the guard is constructed: Plugin.Instance may not be set yet then.
        get => _statePathSet ? _statePath : DefaultStatePath();
        set
        {
            _statePath = value;
            _statePathSet = true;
        }
    }

    private string? _statePath;
    private bool _statePathSet;

    private static string? DefaultStatePath()
    {
        try
        {
            var dir = Plugin.Instance?.DataDirectory;
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "watched-guard.json");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed class PendingEntry
    {
        public string? Path { get; set; }

        public Guid? ItemId { get; set; }

        public DateTime AddedAt { get; set; }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Load();
        _library.ItemAdded += OnItemAdded;
        _timer = new Timer(_ => Process(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= OnItemAdded;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>
    /// The .strm files of episodes or a movie the plugin has just added on its own. Jellyfin may already have created
    /// the item (its library monitor can be quicker than the add's own bookkeeping): such an item is queued at once,
    /// the others when Jellyfin adds them.
    /// </summary>
    public void MarkFresh(IEnumerable<string> strmPaths)
    {
        var now = Clock();
        foreach (var path in strmPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var key = Normalize(path);
            _fresh[key] = now;
            try
            {
                Enqueue(_library.FindByPath(key, false));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not look up {Path} in the library", key);
            }
        }

        foreach (var (path, at) in _fresh.ToArray())
        {
            if (now - at > FreshFor)
            {
                _fresh.TryRemove(path, out _);
            }
        }

        Save();
    }

    /// <summary>
    /// Restores the files that were still waiting when Jellyfin stopped. An item Jellyfin had already created is checked
    /// again (60 s and 10 min from now): Jellyfin may re-attach the old watched state while it starts.
    /// </summary>
    internal void Load()
    {
        var path = StatePath;
        if (path == null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var entries = JsonSerializer.Deserialize<List<PendingEntry>>(File.ReadAllText(path)) ?? new List<PendingEntry>();
            var now = Clock();
            var restored = 0;
            foreach (var entry in entries)
            {
                if (entry == null || now - entry.AddedAt.ToUniversalTime() > FreshFor)
                {
                    continue;
                }

                var addedAt = entry.AddedAt.ToUniversalTime();
                if (entry.ItemId is { } id && id != Guid.Empty)
                {
                    _queue[id] = (addedAt, now);
                    restored++;
                }
                else if (!string.IsNullOrWhiteSpace(entry.Path))
                {
                    _fresh[Normalize(entry.Path)] = addedAt;
                    restored++;
                }
            }

            if (restored > 0)
            {
                _logger.LogInformation("Restored {Count} newly added file(s) whose carried-over 'watched' mark is still to be checked", restored);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the pending watched-state checks; they start empty");
        }
    }

    private void Save()
    {
        var path = StatePath;
        if (path == null)
        {
            return;
        }

        lock (_saveLock)
        {
            try
            {
                var entries = _fresh.Select(p => new PendingEntry { Path = p.Key, AddedAt = p.Value })
                    .Concat(_queue.Select(p => new PendingEntry { ItemId = p.Key, AddedAt = p.Value.AddedAt }))
                    .ToList();
                if (entries.Count == 0)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return;
                }

                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(entries));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not save the pending watched-state checks");
            }
        }
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e) => Enqueue(e.Item);

    /// <summary>Queues a new item for the check when it is one of the files the plugin just added.</summary>
    internal void Enqueue(BaseItem? item)
    {
        try
        {
            if (item is (Episode or Movie) && !item.IsVirtualItem && !string.IsNullOrEmpty(item.Path) &&
                _fresh.TryRemove(Normalize(item.Path), out var addedAt))
            {
                _queue[item.Id] = (addedAt, Clock());
                Save();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not queue a new item for the watched-state check");
        }
    }

    /// <summary>Checks the items whose time has come; returns how many marks were taken off.</summary>
    internal int Process()
    {
        var cleared = 0;
        var changed = false;
        var now = Clock();
        foreach (var (id, (addedAt, seenAt)) in _queue.ToArray())
        {
            var due = Checks.Count(c => now - seenAt >= c);
            if (due == 0)
            {
                continue;
            }

            try
            {
                if (_library.GetItemById(id) is { } item)
                {
                    cleared += ClearInherited(item, addedAt);
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _warned, 1) == 0)
                {
                    _logger.LogWarning(ex, "The watched-state check of new items failed");
                }
            }

            if (due >= Checks.Length)
            {
                changed |= _queue.TryRemove(id, out _);
            }
        }

        if (changed)
        {
            Save();
        }

        return cleared;
    }

    /// <summary>
    /// Takes "watched" off <paramref name="item"/> for every user, except for a user who played it after
    /// <paramref name="addedAt"/> (the moment the plugin added the file).
    /// </summary>
    internal int ClearInherited(BaseItem item, DateTime addedAt)
    {
        var cleared = 0;
        var getUserData = FindMethod(_userData.GetType(), "GetUserData", 2, p => p[0].ParameterType.Name == "User" && p[1].ParameterType == typeof(BaseItem));
        var markUnplayed = FindMethod(item.GetType(), "MarkUnplayed", 1, p => p[0].ParameterType.Name == "User");
        if (getUserData == null || markUnplayed == null)
        {
            throw new MissingMethodException("The user data API of this Jellyfin release is not known.");
        }

        foreach (var user in Users())
        {
            if (getUserData.Invoke(_userData, new[] { user, item }) is UserItemData data && data.Played &&
                (data.LastPlayedDate == null || data.LastPlayedDate.Value.ToUniversalTime() < addedAt))
            {
                markUnplayed.Invoke(item, new[] { user });
                cleared++;
                _logger.LogInformation("Took the carried-over 'watched' mark off {Path}, which the plugin has just added", item.Path);
            }
        }

        return cleared;
    }

    private static string Normalize(string path) => Path.GetFullPath(path);

    private IEnumerable<object> Users()
    {
        var type = _users.GetType();
        var result = FindMethod(type, "GetUsers", 0, _ => true)?.Invoke(_users, null)
            ?? FindMethod(type, "get_Users", 0, _ => true)?.Invoke(_users, null);
        return result is IEnumerable list ? list.Cast<object>().ToList() : Enumerable.Empty<object>();
    }

    private static MethodInfo? FindMethod(Type type, string name, int parameters, Func<ParameterInfo[], bool> match)
    {
        foreach (var candidate in new[] { type }.Concat(type.GetInterfaces()))
        {
            var method = candidate.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == name && !m.IsGenericMethod && m.GetParameters().Length == parameters && match(m.GetParameters()));
            if (method != null)
            {
                return method;
            }
        }

        return null;
    }
}
