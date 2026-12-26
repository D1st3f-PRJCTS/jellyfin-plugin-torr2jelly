using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>What a release name says about the seasons and episodes inside it.</summary>
public sealed record SeasonEpisodeHint(IReadOnlySet<int> Seasons, int? LastEpisode);

/// <summary>
/// The one parser of season and episode markers in release names and file paths (audit S2, S4, S5). It replaces four
/// regex sets that disagreed (file episodes, title season tags, title cleaning, movie verification). Every number is
/// read as ASCII digits [0-9] after compatibility folding (fullwidth "１２" counts as 12), and never with int.Parse, so a
/// digit of another script cannot throw.
///
/// Understood, among others: S02E05, S02.E05, S02 E05, s02e05-07, 2x05, "Season 2" / "Сезон 2" / "2 сезон" / "2 season",
/// "Сезони 1, 3" (a list), "Seasons 1 to 3" (a range), "Episode 5" / "Серія 5" / "Епізод 05" / "05 серія",
/// "S1E1-220 of 220", and the absolute numbering of anime packs ("Show 001 - Title", "[Group] Show - 05 [1080p]").
/// </summary>
public static class ReleaseNameParser
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    private const string SeasonWord = @"(?:seasons?|сезон(?:и|а|у|ів|ы|ов)?|сезоны)";
    private const string EpisodeWord = @"(?:episodes?|eps?|сері[яїйиі]|серия|серии|серий|епізод(?:и|ів|у)?|эпизод(?:ы|ов|а)?|епизод)";
    private const string CountWord = @"(?:сері[йїя]|серии|серий|серия|епізод(?:и|ів)?|эпизод(?:ы|ов)?|episodes?|eps?)";

    // S01E02, S01.E02, S01 E02, S01E02E03, S01E02-E03, S01E02-03. The end episode must not be followed by a digit or a
    // resolution marker, so "S01E01-720p" / "S01E01-4K" stay a single episode.
    private static readonly Regex FileSxxExx = Rx(@"(?<![\p{L}\d])s([0-9]{1,2})[ ._-]?e([0-9]{1,4})(?:(?:[-–]e?|e)([0-9]{1,4})(?![0-9pik]))?");
    private static readonly Regex FileNxNN = Rx(@"(?<![\p{L}\d])([0-9]{1,2})x([0-9]{1,3})(?![\p{L}\d])");

    // "Season 2", "Season.2", "Season02", "Сезон 2", "2 сезон", "2-й сезон", "2nd season" (inside one folder name).
    private static readonly Regex SeasonBefore = Rx(@"(?<![\p{L}\d])" + SeasonWord + @"[\s._:#-]*([0-9]{1,2})(?![0-9])");
    private static readonly Regex SeasonAfter = Rx(@"(?<![\p{L}\d])([0-9]{1,2})(?:-?(?:й|ий|st|nd|rd|th))?[\s._-]*" + SeasonWord + @"(?![\p{L}])");

    // A bare season token inside a folder name: "S02", "Show.Name.S02.1080p". Not "DTS5.1" and not "S02E01".
    private static readonly Regex SeasonToken = Rx(@"(?<![\p{L}\d])s([0-9]{1,2})(?![\p{L}\d])");

    // "Episode 05", "Ep 05", "E05", "Серія 5", "Епізод 05", "Серия №5".
    private static readonly Regex EpisodeBefore = Rx(@"(?<![\p{L}\d])(?:e|ep|episode|серія|серия|епізод|эпизод|епизод)[\s._]*[#№]?[\s._]*([0-9]{1,4})(?![0-9])");

    // "05 серія", "5-та серія", "05 episode".
    private static readonly Regex EpisodeAfter = Rx(@"(?<![\p{L}\d])([0-9]{1,4})(?:-?(?:а|та|я|й|st|nd|rd|th))?[\s._-]*(?:серія|серия|епізод|эпизод|episode)(?![\p{L}])");

    // Absolute numbering of anime packs: "Show 001 - Title" (three or four digits, then " - ") or
    // "[Group] Show - 05 [1080p]" / "Show - 105v2.mkv" (a dash, then the number, then the end or a tag).
    private static readonly Regex AbsolutePadded = Rx(@"(?<![\p{L}\d])(0[0-9]{2,3}|[1-9][0-9]{2,3})(?:v[0-9])?[ ._]+-[ ._]");
    private static readonly Regex AbsoluteDashed = Rx(@"[ ._]-[ ._]+([0-9]{2,4})(?:v[0-9])?(?=[ ._]*(?:\[|\(|$))");

    private static readonly Regex Specials = Rx(@"(?<![\p{L}\d])(?:special|specials|ova|sp)(?![\p{L}\d])");

    // Title-level markers.
    private static readonly Regex TitleSxxExx = Rx(@"(?<![\p{L}\d])s([0-9]{1,2})[ ._-]?e([0-9]{1,4})(?:\s*[-–—]\s*(?:s[0-9]{1,2})?e?([0-9]{1,4}))?(?![\p{L}\d])");
    private static readonly Regex TitleSeasonRange = Rx(@"(?<![\p{L}\d])s([0-9]{1,2})\s*[-–—]\s*s?([0-9]{1,2})(?![\p{L}\d])");
    private static readonly Regex TitleSeasonOnly = Rx(@"(?<![\p{L}\d])s([0-9]{1,2})(?![\p{L}\d])");
    private static readonly Regex TitleSeasonList = Rx(@"(?<![\p{L}\d])" + SeasonWord + @"[\s._:#-]*(?<list>[0-9]{1,2}(?:\s*(?:[-–—]|,|&|\+|to|по|до|and|і|та|и)\s*[0-9]{1,2})*)");
    private static readonly Regex TitleSeasonAfter = Rx(@"(?<![\p{L}\d])(?<list>[0-9]{1,2}(?:\s*(?:[-–—]|,|&|\+)\s*[0-9]{1,2})*)(?:-?(?:й|ий|st|nd|rd|th))?[\s._-]*" + SeasonWord + @"(?![\p{L}])");
    private static readonly Regex TitleEpisodeRange = Rx(@"(?<![\p{L}\d])" + EpisodeWord + @"[\s._:#-]*([0-9]{1,4})(?:\s*[-–—]\s*([0-9]{1,4}))?");
    private static readonly Regex TitleOfTotal = Rx(@"(?<![\p{L}\d])(?:([0-9]{1,4})\s*[-–—]\s*)?([0-9]{1,4})\s*(?:з|із|из|of)\s*([0-9]{1,4})(?![\p{L}\d])");
    private static readonly Regex ListPart = Rx(@"([0-9]{1,2})|([-–—]|to|по|до)|(,|&|\+|and|і|та|и)");
    private static readonly Regex CountAfter = Rx(@"^\s*" + CountWord + @"(?![\p{L}])");
    private static readonly Regex TitleEpisodeCount = Rx(@"(?<![\p{L}\d])([0-9]{1,4})\s*" + CountWord + @"(?![\p{L}])");

    // Anything that marks a release as episodes rather than a single movie.
    // ("Episode" alone is left out: "Star Wars Episode 1" is a movie.)
    private static readonly Regex EpisodeMarker = Rx(@"(?:^|[^\p{L}\d])(?:s[0-9]{1,2}(?:[ ._-]?e[0-9]+)?|[0-9]{1,2}x[0-9]{1,2}|(?:season|сезон|епізод|серія|серия)[\s._-]*[0-9]+|[0-9]{1,3}[\s._-]*(?:сезон|серія|серия|епізод))(?:$|[^\p{L}\d])");

    // Season markers to cut from a title: "(Сезон 1-8)", "(Season 1-3)", "(S1-8)", "(S1E1-220 of 220)", "2 сезон", "S02".
    private static readonly Regex SeasonNoiseRegex = Rx(
        @"\(?(?<![\p{L}\d])(?:" + SeasonWord + @"\s*[0-9][0-9\-\s,+–—]*|[0-9]{1,2}(?:\s*[-–—]\s*[0-9]{1,2})?[\s._-]*" + SeasonWord +
        @"|s[0-9]+(?:e[0-9]+)?(?:\s*[-–—]\s*s?[0-9]+(?:e[0-9]+)?)?(?:\s*(?:of|з|із|из)\s*[0-9]+)?)(?![\p{L}])\)?");

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, Timeout);

    /// <summary>Compatibility-folded text (fullwidth letters and digits become ASCII), capped in length.</summary>
    private static string Fold(string? text)
    {
        var value = text ?? string.Empty;
        if (value.Length > 2048)
        {
            value = value[..2048];
        }

        try
        {
            return value.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return value;
        }
    }

    /// <summary>A number made of ASCII digits; anything else (or too big) gives <paramref name="fallback"/>.</summary>
    public static int Number(string? digits, int fallback = 0) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    // ------------------------------------------------------------------------------------------------------------
    // Files
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The season and episode of a video file from its path inside the torrent ("Show S2/Show.S02E05.mkv"). Episode
    /// markers in the file name win; the season may also come from a folder ("2 сезон/05 серія.mkv"). Without any
    /// episode marker, an anime pack's absolute number is used (<see cref="EpisodeInfo.IsAbsolute"/>); otherwise the
    /// episode stays <paramref name="fallbackEpisode"/> (see <see cref="EpisodeMatcher.AssignFallbackEpisodeNumbers"/>).
    /// </summary>
    public static EpisodeInfo ParseEpisode(string? relativeFilePath, int fallbackEpisode = 1)
    {
        var result = new EpisodeInfo { EpisodeNumber = fallbackEpisode, SeasonNumber = 1, IsMatched = false };
        var normalizedPath = Fold(relativeFilePath).Replace('\\', '/');
        var slashIdx = normalizedPath.LastIndexOf('/');
        var fileName = slashIdx >= 0 ? normalizedPath[(slashIdx + 1)..] : normalizedPath;
        var dirName = slashIdx >= 0 ? normalizedPath[..slashIdx] : string.Empty;
        var stem = StripExtension(fileName);

        try
        {
            var match = FileSxxExx.Match(fileName);
            if (match.Success)
            {
                result.SeasonNumber = Number(match.Groups[1].Value, 1);
                result.EpisodeNumber = Number(match.Groups[2].Value, fallbackEpisode);
                if (match.Groups[3].Success)
                {
                    var end = Number(match.Groups[3].Value, -1);
                    if (end > result.EpisodeNumber)
                    {
                        result.EndEpisodeNumber = end;
                    }
                }

                result.IsMatched = result.HasSeason = result.HasEpisodeNumber = true;
                return result;
            }

            match = FileNxNN.Match(stem);
            if (match.Success)
            {
                result.SeasonNumber = Number(match.Groups[1].Value, 1);
                result.EpisodeNumber = Number(match.Groups[2].Value, fallbackEpisode);
                result.IsMatched = result.HasSeason = result.HasEpisodeNumber = true;
                return result;
            }

            // The season: the file name ("Show 2 сезон 05 серія.mkv"), else the deepest folder that names one.
            var nameSeason = FindSeason(stem, allowToken: false);
            var season = nameSeason ?? FindSeasonInDirectories(dirName);
            if (season.HasValue)
            {
                result.SeasonNumber = season.Value;
                result.IsMatched = result.HasSeason = true;
            }
            else if (Specials.IsMatch(dirName) || Specials.IsMatch(stem))
            {
                result.SeasonNumber = 0;
                result.IsMatched = true;
            }

            var episode = EpisodeBefore.Match(stem);
            if (!episode.Success)
            {
                episode = EpisodeAfter.Match(stem);
            }

            if (episode.Success)
            {
                result.EpisodeNumber = Number(episode.Groups[1].Value, fallbackEpisode);
                result.IsMatched = result.HasEpisodeNumber = true;
                return result;
            }

            // Absolute numbering (anime packs), only without any other marker in the name.
            if (!nameSeason.HasValue)
            {
                var absolute = AbsolutePadded.Match(stem);
                if (!absolute.Success)
                {
                    absolute = AbsoluteDashed.Match(stem);
                }

                var number = absolute.Success ? Number(absolute.Groups[1].Value, -1) : -1;
                if (number is > 0 and < 1900)
                {
                    result.EpisodeNumber = number;
                    result.IsMatched = result.HasEpisodeNumber = result.IsAbsolute = true;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // An unparseable name keeps the defaults.
        }

        return result;
    }

    private static string StripExtension(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        return dot > 0 && fileName.Length - dot <= 6 ? fileName[..dot] : fileName;
    }

    // The season a single name gives ("Season 2", "Сезон 2", "2 сезон", or with allowToken "S02").
    private static int? FindSeason(string segment, bool allowToken)
    {
        var m = SeasonBefore.Match(segment);
        if (!m.Success)
        {
            m = SeasonAfter.Match(segment);
        }

        if (!m.Success && allowToken)
        {
            m = SeasonToken.Match(segment);
        }

        if (!m.Success)
        {
            return null;
        }

        var season = Number(m.Groups[1].Value, -1);
        return season >= 0 ? season : null;
    }

    private static int? FindSeasonInDirectories(string dirName)
    {
        if (string.IsNullOrEmpty(dirName))
        {
            return null;
        }

        var segments = dirName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            var season = FindSeason(segments[i], allowToken: true);
            if (season.HasValue)
            {
                return season;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Release names
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The seasons a release name says it holds and, for one season, the last episode ("S02E01-07" → {2}, 7;
    /// "Сезони 1, 3" → {1, 3}; "Seasons 1 to 3" → {1, 2, 3}; "Сезон 1, 8 серій" → {1}, 8). Only a hint: the file list decides.
    /// </summary>
    public static SeasonEpisodeHint ParseSeasonHint(string? title)
    {
        var seasons = new SortedSet<int>();
        int? lastEpisode = null;
        var text = Fold(title);
        if ((title?.Length ?? 0) > 2048)
        {
            return new SeasonEpisodeHint(seasons, null);
        }

        try
        {
            foreach (Match m in TitleSxxExx.Matches(text))
            {
                seasons.Add(Number(m.Groups[1].Value));
                var end = m.Groups[3].Success ? Number(m.Groups[3].Value) : Number(m.Groups[2].Value);
                lastEpisode = Math.Max(lastEpisode ?? 0, end);
            }

            foreach (Match m in TitleSeasonRange.Matches(text))
            {
                AddRange(seasons, Number(m.Groups[1].Value), Number(m.Groups[2].Value));
            }

            foreach (Match m in TitleSeasonOnly.Matches(text))
            {
                seasons.Add(Number(m.Groups[1].Value));
            }

            foreach (var regex in new[] { TitleSeasonList, TitleSeasonAfter })
            {
                foreach (Match m in regex.Matches(text))
                {
                    var listGroup = m.Groups["list"];
                    var after = text[(listGroup.Index + listGroup.Length)..];
                    foreach (var season in ReadSeasonList(listGroup.Value, after))
                    {
                        seasons.Add(season);
                    }
                }
            }

            foreach (Match m in TitleEpisodeRange.Matches(text))
            {
                var end = m.Groups[2].Success ? Number(m.Groups[2].Value) : Number(m.Groups[1].Value);
                lastEpisode = Math.Max(lastEpisode ?? 0, end);
            }

            foreach (Match m in TitleOfTotal.Matches(text))
            {
                lastEpisode = Math.Max(lastEpisode ?? 0, Number(m.Groups[2].Value));
            }

            // "Сезон 1, 8 серій": a number that counts episodes says how many there are.
            foreach (Match m in TitleEpisodeCount.Matches(text))
            {
                lastEpisode ??= Number(m.Groups[1].Value);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new SeasonEpisodeHint(new SortedSet<int>(), null);
        }

        // An episode count only means something for one season.
        return new SeasonEpisodeHint(seasons, seasons.Count == 1 ? lastEpisode : null);
    }

    // "1, 3" → 1, 3; "1-3" / "1 to 3" → 1, 2, 3; a number followed by "серій"/"episodes" counts episodes, not seasons.
    private static IEnumerable<int> ReadSeasonList(string list, string after)
    {
        var parts = ListPart.Matches(list).ToList();
        var result = new List<int>();
        int? previous = null;
        var range = false;
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.Groups[1].Success)
            {
                // The last number of the list followed by an episode word ("Сезон 1, 8 серій").
                var isLast = !parts.Skip(i + 1).Any(p => p.Groups[1].Success);
                if (isLast && i > 0 && CountAfter.IsMatch(after))
                {
                    break;
                }

                var number = Number(part.Groups[1].Value, -1);
                if (number < 0)
                {
                    continue;
                }

                if (range && previous.HasValue && number > previous.Value && number - previous.Value <= 60)
                {
                    for (var s = previous.Value + 1; s <= number; s++)
                    {
                        result.Add(s);
                    }
                }
                else
                {
                    result.Add(number);
                }

                previous = number;
                range = false;
            }
            else if (part.Groups[2].Success)
            {
                range = true;
            }
            else
            {
                range = false;
            }
        }

        return result;
    }

    private static void AddRange(ISet<int> set, int first, int last)
    {
        if (last < first || last - first > 60)
        {
            set.Add(first);
            return;
        }

        for (var i = first; i <= last; i++)
        {
            set.Add(i);
        }
    }

    /// <summary>True when the text carries an episode or season marker (so it is not a single movie).</summary>
    public static bool HasEpisodeMarker(string? text)
    {
        try
        {
            return EpisodeMarker.IsMatch(Fold(text));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>The text with its season markers removed ("Show (Сезон 1-8)" → "Show ").</summary>
    public static string RemoveSeasonMarkers(string text)
    {
        try
        {
            return SeasonNoiseRegex.Replace(text, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }
}
