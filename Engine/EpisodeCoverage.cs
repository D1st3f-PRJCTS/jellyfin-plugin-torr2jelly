using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// How the episodes in the library compare with what TMDb says has aired, beyond the plain "season and episode"
/// numbering: anime packs numbered from 1 to N across all seasons ("Show 001 ... Show 220"), and how long to wait before
/// searching again for episodes that stay missing.
/// </summary>
public static class EpisodeCoverage
{
    /// <summary>
    /// True when the library numbers the series absolutely: every episode sits in season 1, there are clearly more of
    /// them than TMDb's first season has, and TMDb splits the series into several seasons. Comparing such a library with
    /// TMDb's seasons would report nearly every later season as missing (audit: Naruto, 326 "missing" episodes).
    /// </summary>
    public static bool LooksAbsolute(IEnumerable<StrmEngine.SeriesEpisodeFile> files, TmdbSeriesState airing)
    {
        var real = files.Where(f => f.Hash != null).ToList();
        if (real.Count == 0 || airing.LastSeason < 2 || real.Any(f => f.Season > 1))
        {
            return false;
        }

        var firstSeason = airing.Aired(1);
        var episodes = new HashSet<int>();
        foreach (var file in real.Where(f => f.Season == 1))
        {
            for (var e = file.Episode; e <= Math.Max(file.Episode, file.LastEpisode); e++)
            {
                episodes.Add(e);
            }
        }

        return firstSeason > 0 && episodes.Count > firstSeason + 5 && episodes.Count * 2 > firstSeason * 3;
    }

    /// <summary>Every episode TMDb says has aired, over all regular seasons.</summary>
    public static int AiredTotal(TmdbSeriesState airing)
    {
        var total = 0;
        for (var season = 1; season <= airing.LastSeason; season++)
        {
            total += airing.Aired(season);
        }

        return total;
    }

    /// <summary>The highest episode number the library has in season 1 (the absolute count of an anime pack).</summary>
    public static int AbsoluteCount(IEnumerable<StrmEngine.SeriesEpisodeFile> files) =>
        files.Where(f => f.Hash != null && f.Season <= 1).Select(f => Math.Max(f.Episode, f.LastEpisode)).DefaultIfEmpty(0).Max();

    /// <summary>
    /// How long to wait before the next search for episodes missing since <paramref name="waited"/> ago: every few
    /// hours at first, then daily, then every 3, 7 and 14 days, so a release that never comes does not cost a tracker
    /// search four times a day forever.
    /// </summary>
    public static TimeSpan RetryAfter(TimeSpan waited) => waited switch
    {
        _ when waited < TimeSpan.FromDays(7) => TimeSpan.FromHours(6),
        _ when waited < TimeSpan.FromDays(14) => TimeSpan.FromDays(1),
        _ when waited < TimeSpan.FromDays(30) => TimeSpan.FromDays(3),
        _ when waited < TimeSpan.FromDays(60) => TimeSpan.FromDays(7),
        _ => TimeSpan.FromDays(14)
    };
}
