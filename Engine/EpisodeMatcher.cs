using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public class EpisodeInfo
{
    public int SeasonNumber { get; set; } = 1;
    public int EpisodeNumber { get; set; } = 1;
    public int? EndEpisodeNumber { get; set; }
    public bool IsMatched { get; set; }

    /// <summary>True when the episode number was read from the path (S01E02, 1x02, "Episode 5"), not guessed.</summary>
    public bool HasEpisodeNumber { get; set; }

    /// <summary>True when the season was read from the file name or from a season directory (not defaulted / "Specials").</summary>
    public bool HasSeason { get; set; }

    /// <summary>The episode number is an anime pack's absolute number ("Show 001 - Title"), not one within a season.</summary>
    public bool IsAbsolute { get; set; }

    public string FormatEpisodeTag()
    {
        if (EndEpisodeNumber.HasValue && EndEpisodeNumber.Value > EpisodeNumber)
        {
            return $"S{SeasonNumber:D2}E{EpisodeNumber:D2}-E{EndEpisodeNumber.Value:D2}";
        }

        return $"S{SeasonNumber:D2}E{EpisodeNumber:D2}";
    }

    public string FormatSeasonFolder()
    {
        if (SeasonNumber == 0)
        {
            return "Season 00";
        }

        return $"Season {SeasonNumber:D2}";
    }
}

public static partial class EpisodeMatcher
{
    private static readonly string[] VideoExtensions =
    {
        ".mkv", ".mp4", ".avi", ".mov", ".m4v", ".webm", ".ts", ".wmv", ".iso"
    };

    // Title-level hints that a release is a TV show. "season"/"сезон" only count when followed by a number, so
    // "Season of the Witch" or "Сезон дощів" are not shows.
    [GeneratedRegex(@"(?i)\b(?:s[0-9]{1,2}(?:[ ._-]?e[0-9]{1,4})?|(?:seasons?|сезон(?:и|а|у|ів)?)[\s._\-]*[0-9]{1,2}|[0-9]{1,2}[\s._\-]*сезон(?:и|а|у|ів)?|[0-9]{1,2}x[0-9]{1,2}|e[0-9]{1,4}|ep[0-9]{1,4}|серії|серии|серія|серия|епізод(?:и|ів)?|всі\s+серії)\b", RegexOptions.Compiled)]
    private static partial Regex ShowTitleKeywordsRegex();

    public static bool IsVideoFile(string filename)
    {
        var ext = Path.GetExtension(filename);
        if (string.IsNullOrEmpty(ext))
        {
            return false;
        }

        foreach (var vExt in VideoExtensions)
        {
            if (ext.Equals(vExt, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsShowRelease(string title, IEnumerable<string>? filePaths = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (ShowTitleKeywordsRegex().IsMatch(title))
        {
            return true;
        }

        if (filePaths != null)
        {
            var absolute = 0;
            foreach (var file in filePaths.Where(IsVideoFile))
            {
                // A "Special"/"OVA" word in a file name alone does not make a release a show. An absolute number
                // ("Show 001 - Title") only counts for a pack: one such file may as well be a movie ("300 - Rise...").
                var info = ParseEpisodeInfo(file);
                if (info.IsAbsolute)
                {
                    if (++absolute >= 2)
                    {
                        return true;
                    }

                    continue;
                }

                if (info.HasEpisodeNumber || info.HasSeason)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The season and episode of a video file from its path inside the torrent (see <see cref="ReleaseNameParser.ParseEpisode"/>).</summary>
    public static EpisodeInfo ParseEpisodeInfo(string relativeFilePath, int fallbackEpisode = 1) =>
        ReleaseNameParser.ParseEpisode(relativeFilePath, fallbackEpisode);

    /// <summary>
    /// Gives every file that has no explicit episode number the next free number of its own season
    /// (1, 2, 3 ... per season, in the given order), skipping numbers that explicit episodes already use.
    /// </summary>
    public static void AssignFallbackEpisodeNumbers(IReadOnlyList<EpisodeInfo> infos)
    {
        var used = new Dictionary<int, HashSet<int>>();
        foreach (var info in infos.Where(i => i.HasEpisodeNumber))
        {
            if (!used.TryGetValue(info.SeasonNumber, out var set))
            {
                used[info.SeasonNumber] = set = new HashSet<int>();
            }

            set.Add(info.EpisodeNumber);
        }

        var lastAssigned = new Dictionary<int, int>();
        foreach (var info in infos)
        {
            if (info.HasEpisodeNumber)
            {
                continue;
            }

            if (!used.TryGetValue(info.SeasonNumber, out var set))
            {
                used[info.SeasonNumber] = set = new HashSet<int>();
            }

            lastAssigned.TryGetValue(info.SeasonNumber, out var last);
            var next = last + 1;
            while (set.Contains(next))
            {
                next++;
            }

            info.EpisodeNumber = next;
            set.Add(next);
            lastAssigned[info.SeasonNumber] = next;
        }
    }
}
