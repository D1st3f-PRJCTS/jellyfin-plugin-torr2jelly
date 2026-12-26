using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Whether a user may see a library item (their library access, parental rating, blocked tags), as Jellyfin decides it
/// for its own item API with <c>BaseItem.IsVisibleStandalone(User)</c> (<c>IsVisible(User)</c> alone does not look at
/// the libraries the user may open). The user type moved between Jellyfin releases (Jellyfin.Data in 10.9/10.10,
/// Jellyfin.Database.Implementations from 10.11), so both calls are bound by reflection, the way
/// <see cref="LibraryItems"/> binds the item query. When they cannot be bound the answer is "not visible": a regular
/// user then sees less, never more.
/// </summary>
public class ItemVisibility
{
    private readonly IUserManager? _users;
    private readonly ILibraryManager? _library;
    private readonly ILogger<ItemVisibility>? _logger;
    private static readonly TimeSpan UserCacheTime = TimeSpan.FromSeconds(10);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Type Item, Type User), MethodInfo?> _isVisible = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (DateTime At, object? User)> _usersById = new();
    private MethodInfo? _getUser;
    private int _warned;

    public ItemVisibility(IUserManager users, ILibraryManager library, ILogger<ItemVisibility> logger)
    {
        _users = users;
        _library = library;
        _logger = logger;
    }

    /// <summary>For tests: a subclass overrides <see cref="CanSee(Guid, Guid)"/>.</summary>
    protected ItemVisibility()
    {
    }

    /// <summary>Whether <paramref name="userId"/> may see the item <paramref name="itemId"/>.</summary>
    public virtual bool CanSee(Guid userId, Guid itemId)
    {
        var item = _library?.GetItemById(itemId);
        return item != null && CanSee(userId, item);
    }

    /// <summary>Whether <paramref name="userId"/> may see <paramref name="item"/>.</summary>
    public virtual bool CanSee(Guid userId, BaseItem item)
    {
        try
        {
            var user = GetUser(userId);
            if (user == null)
            {
                return false;
            }

            var isVisible = _isVisible.GetOrAdd((item.GetType(), user.GetType()), key => FindIsVisible(key.Item, key.User, "IsVisibleStandalone"));
            if (isVisible == null)
            {
                Warn(null);
                return false;
            }

            var parameters = isVisible.GetParameters();
            var args = new object?[parameters.Length];
            args[0] = user;
            for (var i = 1; i < parameters.Length; i++)
            {
                args[i] = parameters[i].DefaultValue;
            }

            return isVisible.Invoke(item, args) is true;
        }
        catch (Exception ex) when (ex is TargetInvocationException or MemberAccessException or ArgumentException or InvalidCastException)
        {
            Warn(ex);
            return false;
        }
    }

    // One list of search results asks for the same user many times: the user is looked up once per few seconds.
    private object? GetUser(Guid userId)
    {
        if (_users == null)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        if (_usersById.TryGetValue(userId, out var cached) && now - cached.At < UserCacheTime)
        {
            return cached.User;
        }

        var user = LookUpUser(userId);
        if (_usersById.Count > 1000)
        {
            _usersById.Clear();
        }

        _usersById[userId] = (now, user);
        return user;
    }

    private object? LookUpUser(Guid userId)
    {
        if (_users == null)
        {
            return null;
        }

        _getUser ??= FindMethod(_users.GetType(), "GetUserById", m =>
        {
            var p = m.GetParameters();
            return p.Length == 1 && p[0].ParameterType == typeof(Guid);
        });
        if (_getUser == null)
        {
            Warn(null);
            return null;
        }

        return _getUser.Invoke(_users, new object[] { userId });
    }

    // name(User) or name(User, optional...) on the item's type.
    private static MethodInfo? FindIsVisible(Type itemType, Type userType, string name) =>
        itemType.GetMethods(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(m =>
        {
            if (m.Name != name || m.IsGenericMethod || m.ReturnType != typeof(bool))
            {
                return false;
            }

            var p = m.GetParameters();
            return p.Length >= 1 && p[0].ParameterType.IsAssignableFrom(userType) && p.Skip(1).All(x => x.IsOptional);
        });

    private static MethodInfo? FindMethod(Type type, string name, Func<MethodInfo, bool> match)
    {
        foreach (var candidate in new[] { type }.Concat(type.GetInterfaces()))
        {
            var method = candidate.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == name && !m.IsGenericMethod && match(m));
            if (method != null)
            {
                return method;
            }
        }

        return null;
    }

    private void Warn(Exception? ex)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            _logger?.LogWarning(ex, "Item visibility could not be checked on this Jellyfin release; other users are shown no library items");
        }
    }
}
