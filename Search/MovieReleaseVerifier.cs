using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Search;

/// <summary>Identity is a gate, never a score that more seeders or better quality can outweigh.</summary>
public static class MovieReleaseVerifier
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    // An edition in parentheses ("(Remastered 2021)") and a bitrate ("2000kbps") carry numbers that are not years.
    private static readonly Regex EditionGroup = Rx(@"\([^)]*(?:remaster|restor|edition|anniversary|re-?release|upscale|ремастер|реставр)[^)]*\)");
    private static readonly Regex Bitrate = Rx(@"(?<![\p{L}\d])[0-9]{3,5}\s*(?:kbps|kb/s|кбіт|кбит)");
    private static readonly Regex Packs = Rx(@"(?:^|[^\p{L}\d])(?:collection|anthology|duology|trilogy|tetralogy|колекція|коллекция|трилогія|трилогия)(?:$|[^\p{L}\d])");
    private static readonly Regex Extras = Rx(@"(?:^|[/\\])(?:samples?|trailers?|extras?|featurettes?|bonus)(?:[/\\]|\.(?:mkv|mp4|avi|mov|m4v|webm|ts|wmv)$)");
    // A language token on its own, or behind a track count ("2xUkr/Eng", "[3xUKR_ENG]").
    private static readonly Regex Ukrainian = Rx(@"(?:(?<=^|[^\p{L}])|(?<=\d[xх]))(?:ukr|ua|ukrainian|укр|українська|українською)(?=$|[^\p{L}])");
    private static readonly Regex Subtitles = Rx(@"(?<!\p{L})(?:sub|subs|subtitles?|суб|субтитри)(?!\p{L})");
    private static readonly Regex SubtitlesAhead = Rx(@"^[\s._-]*(?:sub|subs|subtitles?|суб|субтитри)(?!\p{L})");
    private static readonly char[] SegmentSeparators = { '|', '[', ']', '(', ')' };
    private static readonly Regex Tech = Rx(@"(?:^|[\s._(\[-])(?:\d{3,4}[pi]|[248]k|web[ ._-]?dl|web[ ._-]?rip|blu[ ._-]?ray|bdrip|brrip|remux|h[ .]?26[45]|x26[45]|hevc|avc|dvdrip)(?:$|[^\p{L}\d])");
    private static readonly Regex Brackets = Rx(@"\[[^\]]*\]");
    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>
    /// Null when <paramref name="release"/> may be added as <paramref name="movie"/> automatically, otherwise the reason
    /// it may not. A release without ids is refused unless <paramref name="allowTitleMatch"/> is on (trackers that file
    /// no ids): then its name must carry the movie's exact title followed by its year, like every other release.
    /// </summary>
    public static string? CheckResult(DiscoveryMovieDto movie, TorrentSearchResult release, bool allowTitleMatch = false)
    {
        if (!release.IsFreeleech) return "not_freeleech";
        if (release.Seeders <= 0) return "no_seeders";
        var hasImdb = !string.IsNullOrWhiteSpace(release.ImdbId);
        var hasTmdb = release.TmdbId.HasValue;
        if ((hasImdb && !string.Equals(release.ImdbId, movie.ImdbId, StringComparison.OrdinalIgnoreCase)) ||
            (hasTmdb && release.TmdbId != movie.TmdbId)) return "id_conflict";
        if (!hasImdb && !hasTmdb && !allowTitleMatch) return "id_missing";
        if (ReleaseNameParser.HasEpisodeMarker(release.Title) || Packs.IsMatch(release.Title)) return "not_single_movie";
        return TitleMatches(movie, release.Title, requireYear: true) ? null : "title_or_year_mismatch";
    }

    public static string? CheckFiles(DiscoveryMovieDto movie, TorrentMetadata metadata, out TorrTorrentFile? main)
    {
        main = null;
        if (metadata.Files.Any(f => ReleaseNameParser.HasEpisodeMarker(f.Path) || Packs.IsMatch(f.Path))) return "not_single_movie";
        if (metadata.Files.Any(f => new[] { ".exe", ".scr", ".bat", ".cmd", ".com", ".lnk" }.Contains(Path.GetExtension(f.Path).ToLowerInvariant()))) return "unsafe_files";
        // ISO / disc images need their own verification; a misleading disc filename is insufficient evidence.
        var videos = metadata.Files.Where(f => EpisodeMatcher.IsVideoFile(f.Path) && !Extras.IsMatch(f.Path)).ToList();
        if (videos.Count != 1 || videos[0].Length <= 0 || Path.GetExtension(videos[0].Path).Equals(".iso", StringComparison.OrdinalIgnoreCase)) return "ambiguous_files";
        var file = videos[0];
        var name = Path.GetFileNameWithoutExtension(file.Path.Replace('\\', '/'));
        if (!TitleMatches(movie, name, requireYear: false)) return "file_title_mismatch";
        main = file;
        return null;
    }

    /// <summary>
    /// True when the release name lists Ukrainian among its audio tracks. A name usually lists the audio first and
    /// the subtitles after a separator ("2xUkr/Eng | Sub Ukr/Eng"), so a Ukrainian token only counts when it is not
    /// part of a subtitle list: no "Sub" before it in its own segment, and none right after it ("UKR Sub").
    /// </summary>
    public static bool HasUkrainianAudioHint(TorrentSearchResult release)
    {
        var title = release.Title ?? string.Empty;
        if (title.Length > 2048) return false;
        foreach (Match token in Ukrainian.Matches(title))
        {
            var segmentStart = token.Index == 0 ? 0 : title.LastIndexOfAny(SegmentSeparators, token.Index - 1) + 1;
            if (Subtitles.IsMatch(title[segmentStart..token.Index])) continue;
            if (SubtitlesAhead.IsMatch(title[(token.Index + token.Length)..])) continue;
            return true;
        }
        return false;
    }

    public static bool TitleMatches(DiscoveryMovieDto movie, string title, bool requireYear)
    {
        if (title.Length > 2048 || !movie.Year.HasValue) return false;
        var aliases = movie.Titles.Concat(new[] { movie.Title, movie.OriginalTitle ?? "" }).Select(Normalize).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        title = Bitrate.Replace(EditionGroup.Replace(Brackets.Replace(title, " "), " "), " ");
        var year = movie.Year.Value.ToString(CultureInfo.InvariantCulture);
        var yearMatches = Regex.Matches(title, @"(?<!\d)" + year + @"(?!\d)", RegexOptions.CultureInvariant, RegexTimeout);
        foreach (Match yearMatch in yearMatches)
        {
            var prefix = title[..yearMatch.Index];
            if (prefix.Split(new[] { '/', '|' }).Any(p => aliases.Contains(Normalize(p))))
            {
                // Another year after the release year is a pack/remake conflict, not a quality hint. The same year again
                // ("Сагайдак (1999) / The Quiver (1999)") is the other title's.
                var later = Regex.Matches(title[(yearMatch.Index + 4)..], @"(?<![\dx])(?:18|19|20)[0-9]{2}(?![\dx])", RegexOptions.IgnoreCase, RegexTimeout);
                if (later.Any(m => m.Value != year)) return false;
                return true;
            }
        }
        if (requireYear) return false;
        var tech = Tech.Match(title);
        var bare = tech.Success ? title[..tech.Index] : title;
        return aliases.Contains(Normalize(bare));
    }

    private static string Normalize(string text) => TitleNormalizer.Normalize(text);
}
