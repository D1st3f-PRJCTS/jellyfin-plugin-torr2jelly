using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Search;

/// <summary>
/// What a release name says about the seasons and episodes inside ("S02E01-07", "Сезон 2, серії 1-5 з 8",
/// "Season 1-3"). Only a hint for picking candidates: the torrent's file list decides.
/// </summary>
public sealed record SeasonTag(IReadOnlySet<int> Seasons, int? LastEpisode)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex SxxExx = Rx(@"(?<![\p{L}\d])s(\d{1,2})[ ._-]?e(\d{1,3})(?:\s*[-–—]\s*(?:s\d{1,2})?e?(\d{1,3}))?(?![\p{L}\d])");
    private static readonly Regex SeasonRange = Rx(@"(?<![\p{L}\d])s(\d{1,2})\s*[-–—]\s*s?(\d{1,2})(?![\p{L}\d])");
    private static readonly Regex SeasonOnly = Rx(@"(?<![\p{L}\d])s(\d{1,2})(?![\p{L}\d])");
    private static readonly Regex SeasonWord = Rx(@"(?<![\p{L}\d])(?:seasons?|сезон[иі]?|сезоны)[\s._:#-]*(\d{1,2})(?:\s*[-–—,]\s*(\d{1,2}))?(?![\p{L}\d])");
    private static readonly Regex SeasonWordAfter = Rx(@"(?<![\p{L}\d])(\d{1,2})(?:\s*[-–—]\s*(\d{1,2}))?[\s._-]*(?:seasons?|сезон[иі]?|сезоны)(?![\p{L}])");
    private static readonly Regex EpisodeRange = Rx(@"(?<![\p{L}\d])(?:episodes?|eps?|сері[їяйи]|серия|серии|серий|епізод[иі]?|эпизод[ыи]?)[\s._:#-]*(\d{1,3})(?:\s*[-–—]\s*(\d{1,3}))?");
    private static readonly Regex OfTotal = Rx(@"(?<![\p{L}\d])(?:(\d{1,3})\s*[-–—]\s*)?(\d{1,3})\s*(?:з|із|из|of)\s*(\d{1,3})(?![\p{L}\d])");
    private static readonly Regex Quality = Rx(@"(?<![\p{L}\d])(?:\d{3,4}[pi]|[248]k|h[ .]?26[45]|x26[45])(?![\p{L}\d])");
    private static readonly Regex Digits = Rx(@"\d+");
    private static readonly Regex NonWord = Rx(@"[^\p{L}\d]+");

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    public static SeasonTag Parse(string? title)
    {
        var seasons = new SortedSet<int>();
        int? lastEpisode = null;
        var text = title ?? string.Empty;
        if (text.Length > 2048)
        {
            return new SeasonTag(seasons, null);
        }

        try
        {
            foreach (Match m in SxxExx.Matches(text))
            {
                seasons.Add(Num(m.Groups[1]));
                var end = m.Groups[3].Success ? Num(m.Groups[3]) : Num(m.Groups[2]);
                lastEpisode = Math.Max(lastEpisode ?? 0, end);
            }

            foreach (Match m in SeasonRange.Matches(text))
            {
                AddRange(seasons, Num(m.Groups[1]), Num(m.Groups[2]));
            }

            foreach (Match m in SeasonOnly.Matches(text))
            {
                seasons.Add(Num(m.Groups[1]));
            }

            foreach (var regex in new[] { SeasonWord, SeasonWordAfter })
            {
                foreach (Match m in regex.Matches(text))
                {
                    var first = Num(m.Groups[1]);
                    AddRange(seasons, first, m.Groups[2].Success ? Num(m.Groups[2]) : first);
                }
            }

            foreach (Match m in EpisodeRange.Matches(text))
            {
                var end = m.Groups[2].Success ? Num(m.Groups[2]) : Num(m.Groups[1]);
                lastEpisode = Math.Max(lastEpisode ?? 0, end);
            }

            foreach (Match m in OfTotal.Matches(text))
            {
                lastEpisode = Math.Max(lastEpisode ?? 0, Num(m.Groups[2]));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new SeasonTag(new SortedSet<int>(), null);
        }

        // An episode count only means something for one season.
        return new SeasonTag(seasons, seasons.Count == 1 ? lastEpisode : null);
    }

    /// <summary>
    /// The release name without its counters: two names with the same key are the same release at different moments
    /// ("... S02E01-05 of 8 1080p" and "... S02E01-06 of 8 1080p"). The picture quality stays part of the key.
    /// </summary>
    public static string ReleaseKey(string? title)
    {
        var text = (title ?? string.Empty).ToLowerInvariant();
        if (text.Length > 2048)
        {
            return text;
        }

        try
        {
            var quality = string.Join(' ', Quality.Matches(text).Select(m => NonWord.Replace(m.Value, string.Empty)).Distinct().OrderBy(q => q, StringComparer.Ordinal));
            var words = NonWord.Replace(Digits.Replace(Quality.Replace(text, " "), " "), " ").Trim();
            return words + "|" + quality;
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private static int Num(Group group) => int.Parse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture);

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
}
