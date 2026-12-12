using System.Collections.Concurrent;
using System.Collections;
using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Jellyfin keeps watched state by the series' ids and the episode number, not by the file. An episode that was missing
/// (shown from TMDb metadata) or a series marked watched as a whole carries "watched" under those keys, and a file that
/// arrives for that episode later inherits it, although it was never played. This guard takes that inherited mark off
/// new episodes in the plugin's folders: an episode that is marked watched while its play count is zero was never
/// played on this server. A real playback (play count 1 or more) is never touched.
///
/// The user API differs between Jellyfin releases (the <c>User</c> type moved to another assembly in 10.11), so users
/// and the per-user calls are resolved by reflection; everything else is the same in every supported release.
/// </summary>
public sealed class WatchedStateGuard : IHostedService, IDisposable
{
    // Jellyfin re-attaches the user data of a new item by its keys around the time the item is added: look twice.
    private static readonly TimeSpan[] Checks = { TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10) };

    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly StrmEngine _engine;
    private readonly ILogger<WatchedStateGuard> _logger;
    private readonly ConcurrentDictionary<Guid, DateTime> _queue = new();
    private Timer? _timer;
    private int _warned;

    public WatchedStateGuard(ILibraryManager library, IUserDataManager userData, IUserManager users, StrmEngine engine, ILogger<WatchedStateGuard> logger)
    {
        _library = library;
        _userData = userData;
        _users = users;
        _engine = engine;
        _logger = logger;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public Task StartAsync(CancellationToken cancellationToken)
    {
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

    private void OnItemAdded(object? sender, ItemChangeEventArgs e) => Enqueue(e.Item);

    /// <summary>Remembers a new real episode in the plugin's folders for the check.</summary>
    internal void Enqueue(BaseItem? item)
    {
        try
        {
            if (item is Episode episode && !episode.IsVirtualItem && IsOurs(episode.Path))
            {
                _queue[episode.Id] = Clock();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not queue a new episode for the watched-state check");
        }
    }

    private bool IsOurs(string? path) =>
        !string.IsNullOrEmpty(path) && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) && _engine.IsPathInsideManagedRoots(path);

    /// <summary>Checks the episodes whose time has come; returns how many marks were taken off.</summary>
    internal int Process()
    {
        var cleared = 0;
        var now = Clock();
        foreach (var (id, added) in _queue.ToArray())
        {
            var age = now - added;
            var due = Checks.Count(c => age >= c);
            if (due == 0)
            {
                continue;
            }

            try
            {
                if (_library.GetItemById(id) is Episode episode)
                {
                    cleared += ClearInherited(episode);
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _warned, 1) == 0)
                {
                    _logger.LogWarning(ex, "The watched-state check of new episodes failed");
                }
            }

            if (due >= Checks.Length)
            {
                _queue.TryRemove(id, out _);
            }
        }

        return cleared;
    }

    /// <summary>Takes "watched" off <paramref name="item"/> for every user who has it marked without ever playing it.</summary>
    internal int ClearInherited(BaseItem item)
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
            if (getUserData.Invoke(_userData, new[] { user, item }) is UserItemData data && data.Played && data.PlayCount == 0)
            {
                markUnplayed.Invoke(item, new[] { user });
                cleared++;
                _logger.LogInformation("Took the inherited 'watched' mark off the new episode {Path} (never played)", item.Path);
            }
        }

        return cleared;
    }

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
