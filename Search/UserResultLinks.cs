using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Search;

/// <summary>
/// Search results for users who are not administrators never carry the release links themselves (a Torznab feed of a
/// tracker or a magnet's announce URL can hold a personal passkey). They get an opaque <c>t2j-result:{id}</c> instead;
/// the server keeps the link for a few hours and swaps it back when the user adds the release.
/// </summary>
public static class UserResultLinks
{
    public const string Prefix = "t2j-result:";

    internal const int MaxEntries = 20000;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    private static readonly ConcurrentDictionary<string, (string Link, DateTime ExpiresUtc)> Links = new(StringComparer.Ordinal);

    /// <summary>A copy of <paramref name="result"/> whose links (and id) are opaque.</summary>
    public static TorrentSearchResult Redact(TorrentSearchResult result)
    {
        var copy = result.ShallowCopy();
        copy.DownloadUrl = Store(result.DownloadUrl);
        copy.MagnetUrl = Store(result.MagnetUrl);
        copy.Id = string.IsNullOrEmpty(result.Id)
            ? string.Empty
            : "r" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(result.Id)))[..24].ToLowerInvariant();
        return copy;
    }

    public static bool IsOpaque(string? link) => link != null && link.Trim().StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The link behind an opaque <c>t2j-result:</c> value, or <c>null</c> when it is unknown or expired.</summary>
    public static string? Resolve(string? opaque)
    {
        if (!IsOpaque(opaque))
        {
            return null;
        }

        var id = opaque!.Trim().Substring(Prefix.Length);
        return Links.TryGetValue(id, out var entry) && entry.ExpiresUtc > DateTime.UtcNow ? entry.Link : null;
    }

    private static string Store(string? link)
    {
        if (string.IsNullOrWhiteSpace(link))
        {
            return string.Empty;
        }

        if (Links.Count >= MaxEntries)
        {
            var now = DateTime.UtcNow;
            foreach (var key in Links.Where(p => p.Value.ExpiresUtc <= now).Select(p => p.Key).ToList())
            {
                Links.TryRemove(key, out _);
            }

            if (Links.Count >= MaxEntries)
            {
                // Still full: drop the oldest tenth, so the results a user is looking at right now keep working.
                foreach (var key in Links.OrderBy(p => p.Value.ExpiresUtc).Take(Math.Max(1, MaxEntries / 10)).Select(p => p.Key).ToList())
                {
                    Links.TryRemove(key, out _);
                }
            }
        }

        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Links[id] = (link.Trim(), DateTime.UtcNow + Lifetime);
        return Prefix + id;
    }
}
