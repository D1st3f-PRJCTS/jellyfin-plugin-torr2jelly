using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public partial class StrmEngine
{
    // ------------------------------------------------------------------------------------------------------------
    // What is already in the library, by id (TMDb search "in library" marker)
    // ------------------------------------------------------------------------------------------------------------

    // The index keys of the ids an NFO carries.
    private static List<string> NfoIdKeys(string? nfo, bool isSeries) => LibraryIndex.NfoIdKeys(nfo, isSeries);

    private static string? TryReadSmallText(string path) => LibraryIndex.ReadText(path, 16384);

    // "placeholder" when the folder holds a placeholder .strm and nothing real, otherwise "stream" (a real stream, a
    // video file, or just a folder). Read from the library index.
    private static string ClassifyLibraryDirectory(LibraryIndexSnapshot snapshot, string dir)
    {
        var sawPlaceholder = false;
        foreach (var strm in snapshot.StrmsBelow(dir))
        {
            if (strm.IsPlaceholder)
            {
                sawPlaceholder = true;
            }
            else
            {
                return LibraryIdSnapshot.AsStream;
            }
        }

        if (sawPlaceholder && snapshot.HasVideoBelow(dir))
        {
            return LibraryIdSnapshot.AsStream;
        }

        return sawPlaceholder ? LibraryIdSnapshot.AsPlaceholder : LibraryIdSnapshot.AsStream;
    }

    // The same, read from disk: for a folder outside the indexed roots.
    internal static string ClassifyLibraryDirectory(string dir)
    {
        var sawPlaceholder = false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.strm", SafeTreeEnumeration))
            {
                if (IsPlaceholderStrmFile(file))
                {
                    sawPlaceholder = true;
                }
                else
                {
                    return LibraryIdSnapshot.AsStream;
                }
            }

            if (sawPlaceholder && Directory.EnumerateFiles(dir, "*", SafeTreeEnumeration).Any(EpisodeMatcher.IsVideoFile))
            {
                return LibraryIdSnapshot.AsStream;
            }
        }
        catch (Exception)
        {
            return LibraryIdSnapshot.AsStream;
        }

        return sawPlaceholder ? LibraryIdSnapshot.AsPlaceholder : LibraryIdSnapshot.AsStream;
    }

    /// <summary>
    /// The movies and series that exist by external id: found on disk (movie.nfo / tvshow.nfo and placeholder .strm
    /// files in the category folders) and in Jellyfin's library. Read-only; any failure only leaves entries out.
    /// </summary>
    public LibraryIdSnapshot BuildLibraryIdSnapshot()
    {
        var snapshot = new LibraryIdSnapshot();
        try
        {
            AddDiskEntries(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the library ids from disk");
        }

        try
        {
            AddJellyfinEntries(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the library ids from Jellyfin");
        }

        return snapshot;
    }

    private static void AddKeys(LibraryIdSnapshot snapshot, IEnumerable<string> keys, string status)
    {
        foreach (var key in keys)
        {
            if (key.StartsWith(KeyTmdbSeries, StringComparison.Ordinal))
            {
                snapshot.Add("series-tmdb:" + key[KeyTmdbSeries.Length..], status);
            }
            else if (key.StartsWith(KeyTmdbMovie, StringComparison.Ordinal))
            {
                snapshot.Add("movie-tmdb:" + key[KeyTmdbMovie.Length..], status);
            }
            else if (key.StartsWith(KeyTvdb, StringComparison.Ordinal))
            {
                snapshot.Add("series-tvdb:" + key[KeyTvdb.Length..], status);
            }
            else
            {
                snapshot.Add("imdb:" + key.ToLowerInvariant(), status);
            }
        }
    }

    private void AddDiskEntries(LibraryIdSnapshot snapshot)
    {
        var roots = GetCategoryRoots();
        var scanRoots = GetScanRoots(roots);
        var index = Index();

        foreach (var nfo in index.Nfos)
        {
            var dir = Path.GetDirectoryName(nfo.Path);
            if (!string.IsNullOrEmpty(dir) && nfo.Keys.Count > 0 && scanRoots.Any(r => IsInsideOrEqual(r, dir)))
            {
                AddKeys(snapshot, nfo.Keys, ClassifyLibraryDirectory(index, dir));
            }
        }

        // Placeholders whose NFO is missing or carries no ids.
        foreach (var (key, folder) in BuildPlaceholderIndex(roots))
        {
            AddKeys(snapshot, new[] { key }, ClassifyLibraryDirectory(index, folder));
        }
    }

    // Kept apart (and never inlined) so that a Jellyfin version without these members only fails inside the caller's try.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void AddJellyfinEntries(LibraryIdSnapshot snapshot)
    {
        var items = LibraryItems.Query(_libraryManager, new MediaBrowser.Controller.Entities.InternalItemsQuery
        {
            IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Series },
            Recursive = true
        });

        foreach (var item in items ?? new List<MediaBrowser.Controller.Entities.BaseItem>())
        {
            var isSeries = item is MediaBrowser.Controller.Entities.TV.Series;
            var keys = new List<string>();
            var tmdb = MediaBrowser.Model.Entities.ProviderIdsExtensions.GetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Tmdb);
            var tvdb = MediaBrowser.Model.Entities.ProviderIdsExtensions.GetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Tvdb);
            var imdb = MediaBrowser.Model.Entities.ProviderIdsExtensions.GetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Imdb);
            if (!string.IsNullOrEmpty(tmdb) && tmdb.All(char.IsAsciiDigit))
            {
                keys.Add((isSeries ? KeyTmdbSeries : KeyTmdbMovie) + tmdb);
            }

            if (isSeries && !string.IsNullOrEmpty(tvdb) && tvdb.All(char.IsAsciiDigit))
            {
                keys.Add(KeyTvdb + tvdb);
            }

            if (!string.IsNullOrEmpty(imdb) && PlaceholderRequestImdbRegex.IsMatch(imdb.ToLowerInvariant()))
            {
                keys.Add(imdb);
            }

            if (keys.Count == 0)
            {
                continue;
            }

            var status = LibraryIdSnapshot.AsStream;
            var path = item.Path;
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (isSeries && Directory.Exists(path))
                {
                    var index = Index();
                    status = index.ScanRoots.Any(r => IsInsideOrEqual(r, path)) ? ClassifyLibraryDirectory(index, path) : ClassifyLibraryDirectory(path);
                }
                else if (File.Exists(path) && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) && IsPlaceholderStrmFile(path))
                {
                    status = LibraryIdSnapshot.AsPlaceholder;
                }
            }

            AddKeys(snapshot, keys, status);
        }
    }

    /// <summary>The name of the default category of <paramref name="type"/> ("movie" or "show"): the first default one, else the first of that type.</summary>
    public string? GetDefaultCategoryName(string type)
    {
        var categories = GetEffectiveCategories(Plugin.Instance?.Configuration ?? new PluginConfiguration());
        var ofType = categories.Where(c => string.Equals(c.Type, type, StringComparison.OrdinalIgnoreCase)).ToList();
        return (ofType.FirstOrDefault(c => c.IsDefault) ?? ofType.FirstOrDefault())?.Name;
    }

    /// <summary>The type ("movie" or "show") of the category called <paramref name="name"/>; null when there is none.</summary>
    public string? GetCategoryType(string? name)
    {
        var categories = GetEffectiveCategories(Plugin.Instance?.Configuration ?? new PluginConfiguration());
        var category = categories.FirstOrDefault(c => c.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase));
        return category == null ? null : (string.Equals(category.Type, "show", StringComparison.OrdinalIgnoreCase) ? "show" : "movie");
    }

}
