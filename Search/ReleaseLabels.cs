using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Search;

/// <summary>
/// Reads the labels a release name carries: Ukrainian audio and subtitles, resolution, HDR / Dolby Vision, source,
/// codec and, for packs, how many episodes are inside. Names are written by hand on every tracker, so this is a hint
/// for ranking and for the user, never proof: the quality profile decides on these hints, and the torrent's files
/// decide what is inside.
/// </summary>
public static class ReleaseLabels
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    // "(?<![\p{L}\d])" ... "(?![\p{L}\d])": a token on its own, so "HDRip" is not HDR and "DVDRip" is not DV.
    private static readonly (Regex Pattern, int Height)[] Resolutions =
    {
        (Rx(@"(?<![\p{L}\d])(?:2160[pi]|4k|uhd|3840\s*[x×]\s*\d{3,4})(?![\p{L}\d])"), 2160),
        (Rx(@"(?<![\p{L}\d])(?:1440[pi]|2560\s*[x×]\s*1440)(?![\p{L}\d])"), 1440),
        (Rx(@"(?<![\p{L}\d])(?:1080[pi]|1920\s*[x×]\s*\d{3,4}|fhd)(?![\p{L}\d])"), 1080),
        (Rx(@"(?<![\p{L}\d])(?:720[pi]|1280\s*[x×]\s*\d{3,4})(?![\p{L}\d])"), 720),
        (Rx(@"(?<![\p{L}\d])576[pi](?![\p{L}\d])"), 576),
        (Rx(@"(?<![\p{L}\d])480[pi](?![\p{L}\d])"), 480)
    };

    private static readonly Regex DolbyVision = Rx(@"(?<![\p{L}\d])(?:dv|dovi|dolby[ ._-]?vision)(?![\p{L}\d])");
    private static readonly Regex Hdr10Plus = Rx(@"(?<![\p{L}\d])hdr[ ._-]?10(?:\+|plus|p(?![\p{L}\d]))");
    private static readonly Regex Hdr10 = Rx(@"(?<![\p{L}\d])hdr[ ._-]?10(?![\p{L}\d+])");
    private static readonly Regex Hdr = Rx(@"(?<![\p{L}\d])hdr(?![\p{L}\d])");
    private static readonly Regex Hlg = Rx(@"(?<![\p{L}\d])hlg(?![\p{L}\d])");

    private static readonly (Regex Pattern, string Name)[] Sources =
    {
        (Rx(@"(?<![\p{L}\d])(?:bd)?remux(?![\p{L}\d])"), "Remux"),
        (Rx(@"(?<![\p{L}\d])web[ ._-]?dl(?:rip)?(?![\p{L}\d])"), "WEB-DL"),
        (Rx(@"(?<![\p{L}\d])web[ ._-]?rip(?![\p{L}\d])"), "WEBRip"),
        (Rx(@"(?<![\p{L}\d])(?:bd|br)[ ._-]?rip(?![\p{L}\d])"), "BDRip"),
        (Rx(@"(?<![\p{L}\d])(?:blu[ ._-]?ray|bd(?:25|50|66|100)|uhd[ ._-]?bd)(?![\p{L}\d])"), "BluRay"),
        (Rx(@"(?<![\p{L}\d])hdrip(?![\p{L}\d])"), "HDRip"),
        (Rx(@"(?<![\p{L}\d])hdtv(?:rip)?(?![\p{L}\d])"), "HDTV"),
        (Rx(@"(?<![\p{L}\d])(?:dvd[ ._-]?rip|dvd5|dvd9)(?![\p{L}\d])"), "DVDRip"),
        (Rx(@"(?<![\p{L}\d])(?:cam|camrip|hdcam|tsrip|hdts|telesync|telecine)(?![\p{L}\d])"), "CAM")
    };

    private static readonly (Regex Pattern, string Name)[] Codecs =
    {
        (Rx(@"(?<![\p{L}\d])(?:hevc|x[ .]?265|h[ .]?265)(?![\p{L}\d])"), "HEVC"),
        (Rx(@"(?<![\p{L}\d])av1(?![\p{L}\d])"), "AV1"),
        (Rx(@"(?<![\p{L}\d])(?:avc|x[ .]?264|h[ .]?264)(?![\p{L}\d])"), "AVC")
    };

    // Same token as MovieReleaseVerifier's audio hint; here it is counted when it IS part of a subtitle list.
    private static readonly Regex UkrainianToken = Rx(@"(?:(?<=^|[^\p{L}])|(?<=\d[xх]))(?:ukr|ua|ukrainian|укр|українська|українською|українські)(?=$|[^\p{L}])");
    private static readonly Regex SubtitleWord = Rx(@"(?<!\p{L})(?:sub|subs|subtitles?|суб|субтитри|субтитрами)(?!\p{L})");
    private static readonly Regex SubtitleAhead = Rx(@"^[\s._-]*(?:sub|subs|subtitles?|суб|субтитри)(?!\p{L})");
    private static readonly char[] SegmentSeparators = { '|', '[', ']', '(', ')' };

    // Episode counts: "S02E01-07", "S02E05", "серії 1-5 з 8", "Episodes 1-10", "1-5 of 8".
    private static readonly Regex SxxExxRange = Rx(@"(?<![\p{L}\d])s\d{1,2}[ ._-]?e(\d{1,3})(?:\s*[-–—]\s*(?:s\d{1,2})?e?(\d{1,3}))?(?![\p{L}\d])");
    private static readonly Regex EpisodeWordRange = Rx(@"(?<![\p{L}\d])(?:episodes?|eps?|сері[їяйи]|серия|серии|серий|епізод[иі]?|эпизод[ыи]?)[\s._:#-]*(\d{1,3})(?:\s*[-–—]\s*(\d{1,3}))?");

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    /// <summary>Sets <see cref="TorrentSearchResult.Labels"/> on every result that has none yet.</summary>
    public static void Annotate(IEnumerable<TorrentSearchResult> results)
    {
        foreach (var result in results)
        {
            if (result != null && result.Labels == null)
            {
                result.Labels = Parse(result);
            }
        }
    }

    public static ReleaseLabelsDto Parse(TorrentSearchResult release) => Parse(release.Title, release.Size, release);

    /// <summary>The labels of a release name; <paramref name="size"/> gives the per-episode size of a pack.</summary>
    public static ReleaseLabelsDto Parse(string? title, long size = 0, TorrentSearchResult? release = null)
    {
        var labels = new ReleaseLabelsDto();
        var text = title ?? string.Empty;
        if (text.Length == 0 || text.Length > 2048)
        {
            return labels;
        }

        try
        {
            labels.Ukrainian = release != null ? MovieReleaseVerifier.HasUkrainianAudioHint(release) : MovieReleaseVerifier.HasUkrainianAudioHint(new TorrentSearchResult { Title = text });
            labels.UkrainianSubtitles = HasUkrainianSubtitles(text);

            var height = Height(text);
            labels.Resolution = height == null ? null : height.Value.ToString(CultureInfo.InvariantCulture) + "p";

            if (DolbyVision.IsMatch(text)) labels.Hdr.Add("DV");
            if (Hdr10Plus.IsMatch(text)) labels.Hdr.Add("HDR10+");
            else if (Hdr10.IsMatch(text)) labels.Hdr.Add("HDR10");
            if (Hdr.IsMatch(text) && !labels.Hdr.Contains("HDR10") && !labels.Hdr.Contains("HDR10+")) labels.Hdr.Add("HDR");
            if (Hlg.IsMatch(text)) labels.Hdr.Add("HLG");

            labels.Source = Sources.FirstOrDefault(s => s.Pattern.IsMatch(text)).Name;
            labels.Codec = Codecs.FirstOrDefault(c => c.Pattern.IsMatch(text)).Name;

            labels.EpisodeCount = EpisodeCount(text);
            if (labels.EpisodeCount is > 0 && size > 0)
            {
                labels.SizePerEpisode = size / labels.EpisodeCount.Value;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological name: whatever was read so far stands.
        }

        return labels;
    }

    /// <summary>The labels in a few words for a message: "UKR · 1080p · HDR10 · WEB-DL".</summary>
    public static string Summary(ReleaseLabelsDto? labels)
    {
        if (labels == null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (labels.Ukrainian) parts.Add("UKR");
        else if (labels.UkrainianSubtitles) parts.Add("суб. UKR");
        if (labels.Resolution != null) parts.Add(labels.Resolution);
        parts.AddRange(labels.Hdr);
        if (labels.Source != null) parts.Add(labels.Source);
        return string.Join(" · ", parts);
    }

    /// <summary>The resolution of <paramref name="labels"/> as a number of lines, or null when unknown.</summary>
    public static int? Height(ReleaseLabelsDto? labels)
    {
        var value = labels?.Resolution;
        return value != null && value.EndsWith('p') && int.TryParse(value[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) ? height : null;
    }

    private static int? Height(string text)
    {
        foreach (var (pattern, height) in Resolutions)
        {
            if (pattern.IsMatch(text))
            {
                return height; // highest first: "2160p (+1080p)" is a 2160p release
            }
        }

        return null;
    }

    private static bool HasUkrainianSubtitles(string title)
    {
        foreach (Match token in UkrainianToken.Matches(title))
        {
            var segmentStart = token.Index == 0 ? 0 : title.LastIndexOfAny(SegmentSeparators, token.Index - 1) + 1;
            if (SubtitleWord.IsMatch(title[segmentStart..token.Index]) || SubtitleAhead.IsMatch(title[(token.Index + token.Length)..]))
            {
                return true;
            }
        }

        return false;
    }

    private static int? EpisodeCount(string text)
    {
        var tag = SeasonTag.Parse(text);
        if (tag.Seasons.Count > 1)
        {
            return null; // a multi-season pack: the name does not say how many episodes in all
        }

        int? count = null;
        foreach (Match m in SxxExxRange.Matches(text))
        {
            var first = int.Parse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            var last = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture) : first;
            if (last >= first && last - first < 200)
            {
                count = Math.Max(count ?? 0, last - first + 1);
            }
        }

        if (count != null)
        {
            return count;
        }

        foreach (Match m in EpisodeWordRange.Matches(text))
        {
            var first = int.Parse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            var last = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture) : first;
            if (last >= first && last - first < 200)
            {
                count = Math.Max(count ?? 0, last - first + 1);
            }
        }

        return count;
    }
}
