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
/// It also carries user data over when the plugin moves files to other paths (a series merge, see
/// <see cref="CarryOver"/>): Jellyfin creates new items there and gives them their old watched state back only when the
/// keys stay the same (a series with a TVDB or IMDb id, and not on 10.11).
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
    private readonly ConcurrentDictionary<string, CarryEntry> _carry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, (CarryEntry Entry, DateTime SeenAt)> _carryQueue = new();

    // Set when paths (files the plugin added, moved files' carried data) were restored from disk: the first check looks
    // them up once, since Jellyfin may have created their items while the plugin was not running (no ItemAdded then).
    private volatile bool _lookupRestored;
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

    /// <summary>What one user had on a file that moved.</summary>
    internal sealed class CarriedUserData
    {
        public Guid UserId { get; set; }

        public bool Played { get; set; }

        public int PlayCount { get; set; }

        public long PlaybackPositionTicks { get; set; }

        public bool IsFavorite { get; set; }

        public DateTime? LastPlayedDate { get; set; }

        public double? Rating { get; set; }
    }

    // A moved file whose user data waits for its new item: by the new path until Jellyfin creates it, then by item id.
    // Kept in a file of its own (watched-carry.json): a release without carrying must never take these for files the
    // plugin added (it would take their marks off).
    internal sealed class CarryEntry
    {
        public string? Path { get; set; }

        /// <summary>Where the file was read (its path before the move).</summary>
        public string? From { get; set; }

        public Guid? ItemId { get; set; }

        public DateTime AddedAt { get; set; }

        public List<CarriedUserData> Users { get; set; } = new();

        /// <summary>
        /// The new path is the item of something the file replaces (a placeholder): what each user had there is not
        /// theirs, so the moved file's state replaces it, empty included, once.
        /// </summary>
        public bool Replace { get; set; }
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
            CancelCarry(key);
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
    /// again (60 s and 10 min from now): Jellyfin may re-attach the old watched state while it starts. A file still known
    /// only by its path is looked up once at the first check: Jellyfin may have created its item while the plugin was not
    /// running, and then no ItemAdded comes.
    /// </summary>
    internal void Load()
    {
        LoadCarry();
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
                    _lookupRestored = true;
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

            if (item is (Episode or Movie) && !item.IsVirtualItem && !string.IsNullOrEmpty(item.Path) &&
                _carry.TryRemove(Normalize(item.Path), out var carry))
            {
                carry.ItemId = item.Id;
                _carryQueue[item.Id] = (carry, Clock());
                SaveCarry();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not queue a new item for the watched-state check");
        }
    }

    // Once after a restart: the restored paths whose items Jellyfin created meanwhile are queued like a new item (see
    // Enqueue, for files the plugin added and for moved files' carried data alike).
    private void LookUpRestoredPaths()
    {
        if (!_lookupRestored)
        {
            return;
        }

        _lookupRestored = false;
        foreach (var path in _fresh.Keys.Concat(_carry.Keys).Distinct(StringComparer.Ordinal).ToList())
        {
            try
            {
                Enqueue(_library.FindByPath(path, false));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not look up {Path} in the library", path);
            }
        }
    }

    /// <summary>Checks the items whose time has come; returns how many marks were taken off.</summary>
    internal int Process()
    {
        LookUpRestoredPaths();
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

        ProcessCarry(now);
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

    // ------------------------------------------------------------------------------------------------------------
    // Carrying user data over to moved files
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Before files move to other paths (a series merge): remembers, for every user, what the item of each old path had
    /// (played, play count, resume point, favourite, last played, rating). The item Jellyfin creates at the new path gets
    /// it at the same two checks as a new file (60 s and 10 min after Jellyfin added it), but only for a user who has
    /// nothing on that item yet: what Jellyfin carried over by itself, or a playback after the move, always wins. A new
    /// path that is already an item (the same file was there) is handled the same way. Remembered for a day. Returns how
    /// many files had anything to carry.
    /// </summary>
    public int CarryOver(IEnumerable<(string From, string To)> moves)
    {
        var batch = ReadForMove(moves);
        Remember(batch);
        return batch.Count;
    }

    /// <summary>
    /// The user data of files about to move (see <see cref="CarryOver"/>), read while their items are still there. Nothing
    /// is remembered until <see cref="Remember"/>: call that once the move is done, and drop the batch when it is taken back.
    /// </summary>
    public CarryBatch ReadForMove(IEnumerable<(string From, string To)> moves, IReadOnlyCollection<string>? replacing = null)
    {
        var now = Clock();
        var batch = new CarryBatch();
        var replaced = new HashSet<string>((replacing ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize), StringComparer.Ordinal);
        try
        {
            var getUserData = GetUserDataMethod() ?? throw new MissingMethodException("The user data API of this Jellyfin release is not known.");
            var users = Users().Select(u => (User: u, Id: UserId(u))).Where(u => u.Id != Guid.Empty).ToList();
            foreach (var (from, to) in moves)
            {
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                {
                    continue;
                }

                var replace = replaced.Contains(Normalize(to));
                var source = _library.FindByPath(Normalize(from), false);
                if (source is not BaseItem item || item is not (Episode or Movie))
                {
                    if (replace)
                    {
                        // Nothing known about the moved file: the replaced item's state is cleared.
                        batch.Entries.Add(new CarryEntry { Path = Normalize(to), From = Normalize(from), AddedAt = now, Replace = true });
                    }

                    continue;
                }

                var carried = new List<CarriedUserData>();
                foreach (var (user, id) in users)
                {
                    if (getUserData.Invoke(_userData, new[] { user, item }) is UserItemData data && (replace || !IsEmpty(data)))
                    {
                        carried.Add(new CarriedUserData
                        {
                            UserId = id, Played = data.Played, PlayCount = data.PlayCount, PlaybackPositionTicks = data.PlaybackPositionTicks,
                            IsFavorite = data.IsFavorite, LastPlayedDate = data.LastPlayedDate, Rating = data.Rating
                        });
                    }
                }

                if (carried.Count == 0 && !replace)
                {
                    continue;
                }

                batch.Entries.Add(new CarryEntry { Path = Normalize(to), From = Normalize(from), AddedAt = now, Users = carried, Replace = replace });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the watched state of the files to move; Jellyfin keeps what it can by itself");
        }

        return batch;
    }

    /// <summary>
    /// Remembers what <see cref="ReadForMove"/> read, once the files have moved: each new path waits for its item (an item
    /// that is already there is queued at once). A path the plugin has just added a file to of its own (<see cref="MarkFresh"/>)
    /// is not given anything: that file is another one.
    /// </summary>
    public void Remember(CarryBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var now = Clock();
        foreach (var entry in batch.Entries)
        {
            entry.AddedAt = now;
            if (_fresh.ContainsKey(entry.Path!))
            {
                continue;
            }

            try
            {
                if (_library.FindByPath(entry.Path!, false) is BaseItem existing && existing is Episode or Movie && !existing.IsVirtualItem)
                {
                    entry.ItemId = existing.Id;
                    _carryQueue[existing.Id] = (entry, now);
                    continue;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not look up {Path} in the library", entry.Path);
            }

            _carry[entry.Path!] = entry;
        }

        foreach (var (path, entry) in _carry.ToArray())
        {
            if (now - entry.AddedAt > FreshFor)
            {
                _carry.TryRemove(path, out _);
            }
        }

        SaveCarry();
        if (batch.Count > 0)
        {
            _logger.LogInformation("Remembered the watched state of {Count} moved file(s); their new items get it back", batch.Count);
        }
    }

    /// <summary>The user data <see cref="ReadForMove"/> read: nothing is remembered until <see cref="Remember"/>.</summary>
    public sealed class CarryBatch
    {
        internal List<CarryEntry> Entries { get; } = new();

        /// <summary>How many of the files had anything to carry.</summary>
        public int Count => Entries.Count;

        /// <summary>
        /// The same data for files whose new paths are only known after the move (a relayout): each file goes to
        /// <paramref name="newPathOf"/> of the path it was read from. A file without a new path, or with the same one, is
        /// dropped.
        /// </summary>
        public CarryBatch MovedTo(Func<string, string?> newPathOf)
        {
            ArgumentNullException.ThrowIfNull(newPathOf);
            var moved = new CarryBatch();
            foreach (var entry in Entries)
            {
                var to = entry.From == null ? null : newPathOf(entry.From);
                if (string.IsNullOrWhiteSpace(to) || string.Equals(Normalize(to), entry.From, StringComparison.Ordinal))
                {
                    continue;
                }

                moved.Entries.Add(new CarryEntry { From = entry.From, Path = Normalize(to), AddedAt = entry.AddedAt, Users = entry.Users });
            }

            return moved;
        }
    }

    // A file the plugin has just added of its own at a path waiting for carried data is another file: it gets nothing.
    private void CancelCarry(string path)
    {
        var changed = _carry.TryRemove(path, out _);
        foreach (var (id, (entry, _)) in _carryQueue.ToArray())
        {
            if (entry.Path != null && string.Equals(Normalize(entry.Path), path, StringComparison.Ordinal))
            {
                changed |= _carryQueue.TryRemove(id, out _);
            }
        }

        if (changed)
        {
            SaveCarry();
        }
    }

    private void ProcessCarry(DateTime now)
    {
        var changed = false;
        foreach (var (id, (entry, seenAt)) in _carryQueue.ToArray())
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
                    Restore(item, entry);
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _warned, 1) == 0)
                {
                    _logger.LogWarning(ex, "Could not give a moved file its watched state back");
                }
            }

            // A replaced item gets the moved file's state once: a later playback is the user's own.
            if (due >= Checks.Length || entry.Replace)
            {
                changed |= _carryQueue.TryRemove(id, out _);
            }
        }

        if (changed)
        {
            SaveCarry();
        }
    }

    /// <summary>
    /// Gives <paramref name="item"/> what each user had on the file before it moved, for a user who has nothing on the item
    /// yet. Returns how many users got something.
    /// </summary>
    internal int Restore(BaseItem item, CarryEntry entry)
    {
        var getUserData = GetUserDataMethod();
        var save = FindMethod(_userData.GetType(), "SaveUserData", 5, p => p[0].ParameterType.Name == "User" && p[1].ParameterType == typeof(BaseItem) && p[2].ParameterType == typeof(UserItemData))
            ?? FindMethod(_userData.GetType(), "SaveUserData", 5, p => p[0].ParameterType == typeof(Guid) && p[1].ParameterType == typeof(BaseItem) && p[2].ParameterType == typeof(UserItemData));
        if (getUserData == null || save == null)
        {
            throw new MissingMethodException("The user data API of this Jellyfin release is not known.");
        }

        var reasonType = save.GetParameters()[3].ParameterType;
        var reason = Enum.GetNames(reasonType).Contains("Import") ? Enum.Parse(reasonType, "Import") : Enum.GetValues(reasonType).GetValue(0)!;
        var restored = 0;
        foreach (var user in Users())
        {
            var id = UserId(user);
            var carried = entry.Users.FirstOrDefault(u => u.UserId == id) ?? (entry.Replace ? new CarriedUserData { UserId = id } : null);
            if (carried == null || getUserData.Invoke(_userData, new[] { user, item }) is not UserItemData data || (!entry.Replace && !IsEmpty(data)))
            {
                continue;
            }

            if (entry.Replace && SameState(data, carried))
            {
                continue;
            }

            data.Played = carried.Played;
            data.PlayCount = carried.PlayCount;
            data.PlaybackPositionTicks = carried.PlaybackPositionTicks;
            data.IsFavorite = carried.IsFavorite;
            data.LastPlayedDate = carried.LastPlayedDate;
            data.Rating = carried.Rating;
            var who = save.GetParameters()[0].ParameterType == typeof(Guid) ? (object)id : user;
            save.Invoke(_userData, new[] { who, item, data, reason, CancellationToken.None });
            restored++;
            _logger.LogInformation("Gave {Path} the watched state it had before it moved", item.Path);
        }

        return restored;
    }

    private static bool SameState(UserItemData data, CarriedUserData carried) =>
        data.Played == carried.Played && data.PlayCount == carried.PlayCount && data.PlaybackPositionTicks == carried.PlaybackPositionTicks &&
        data.IsFavorite == carried.IsFavorite && data.LastPlayedDate == carried.LastPlayedDate && data.Rating == carried.Rating;

    private static bool IsEmpty(UserItemData data) =>
        !data.Played && data.PlayCount == 0 && data.PlaybackPositionTicks == 0 && !data.IsFavorite && data.Rating == null;

    private MethodInfo? GetUserDataMethod() =>
        FindMethod(_userData.GetType(), "GetUserData", 2, p => p[0].ParameterType.Name == "User" && p[1].ParameterType == typeof(BaseItem));

    private static Guid UserId(object user) => user.GetType().GetProperty("Id")?.GetValue(user) is Guid id ? id : Guid.Empty;

    private string? CarryPath => StatePath is { } path ? Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "watched-carry.json") : null;

    private void LoadCarry()
    {
        var path = CarryPath;
        if (path == null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var now = Clock();
            var restored = 0;
            foreach (var entry in JsonSerializer.Deserialize<List<CarryEntry>>(File.ReadAllText(path)) ?? new List<CarryEntry>())
            {
                if (entry == null || entry.Users.Count == 0 || now - entry.AddedAt.ToUniversalTime() > FreshFor)
                {
                    continue;
                }

                if (entry.ItemId is { } id && id != Guid.Empty)
                {
                    _carryQueue[id] = (entry, now);
                    restored++;
                }
                else if (!string.IsNullOrWhiteSpace(entry.Path))
                {
                    _carry[Normalize(entry.Path)] = entry;
                    _lookupRestored = true;
                    restored++;
                }
            }

            if (restored > 0)
            {
                _logger.LogInformation("Restored the watched state of {Count} moved file(s) still to be given back", restored);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the watched state of moved files; it is not given back");
        }
    }

    private void SaveCarry()
    {
        var path = CarryPath;
        if (path == null)
        {
            return;
        }

        lock (_saveLock)
        {
            try
            {
                var entries = _carry.Values.Concat(_carryQueue.Values.Select(v => v.Entry)).ToList();
                if (entries.Count == 0)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(entries));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not save the watched state of moved files");
            }
        }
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
