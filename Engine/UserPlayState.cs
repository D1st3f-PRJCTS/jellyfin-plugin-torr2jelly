using System.Collections;
using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Whether every user of the server has watched an item. The user API differs between Jellyfin releases (the
/// <c>User</c> type moved to another assembly in 10.11), so users and the per-user data are read by reflection, as
/// <see cref="WatchedStateGuard"/> does.
/// </summary>
internal sealed class UserPlayState
{
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;

    public UserPlayState(IUserManager users, IUserDataManager userData)
    {
        _users = users;
        _userData = userData;
    }

    /// <summary>True when there is at least one user and every user has <paramref name="item"/> marked watched.</summary>
    public bool PlayedByAll(BaseItem item)
    {
        var getUserData = FindMethod(_userData.GetType(), "GetUserData", 2, p => p[0].ParameterType.Name == "User" && p[1].ParameterType == typeof(BaseItem));
        if (getUserData == null)
        {
            return false;
        }

        var any = false;
        foreach (var user in Users())
        {
            any = true;
            if (getUserData.Invoke(_userData, new[] { user, item }) is not UserItemData { Played: true })
            {
                return false;
            }
        }

        return any;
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
