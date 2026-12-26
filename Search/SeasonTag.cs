using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Search;

/// <summary>
/// What a release name says about the seasons and episodes inside ("S02E01-07", "Сезон 2, серії 1-5 з 8",
/// "Season 1-3"). Only a hint for picking candidates: the torrent's file list decides. Parsed by
/// <see cref="Engine.ReleaseNameParser.ParseSeasonHint"/>.
/// </summary>
public sealed record SeasonTag(IReadOnlySet<int> Seasons, int? LastEpisode)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex Quality = Rx(@"(?<![\p{L}\d])(?:\d{3,4}[pi]|[248]k|h[ .]?26[45]|x26[45])(?![\p{L}\d])");
    private static readonly Regex Digits = Rx(@"\d+");
    private static readonly Regex NonWord = Rx(@"[^\p{L}\d]+");

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    public static SeasonTag Parse(string? title)
    {
        var hint = Engine.ReleaseNameParser.ParseSeasonHint(title);
        return new SeasonTag(hint.Seasons, hint.LastEpisode);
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
}
