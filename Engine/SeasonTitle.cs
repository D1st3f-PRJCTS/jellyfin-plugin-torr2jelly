using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// A season that the trackers release as a title of its own, numbered from one: TMDb lists "Other Worlds" as season 2
/// of "Synthetic Show", the trackers have "Synthetic Show: Other Worlds (2021) S01". Its releases are taken with the
/// season map {1: season}, so the episode files are named as the series' season.
///
/// The identity is strict, because a wrong renumbering names other episodes: a release counts only when its name holds
/// the series' title together with the season's name as a whole part of it, the year the season first aired, no TMDb
/// or TVDB id of another title (an IMDb id may differ: IMDb lists such a season as a title of its own), and no season
/// but the first; its files must hold season one only and no more episodes than TMDb gives the season.
/// </summary>
public sealed class SeasonTitle
{
    private static readonly HashSet<string> GenericWords = new(StringComparer.Ordinal)
    {
        "season", "seasons", "series", "serie", "saison", "staffel", "temporada", "stagione", "part", "book", "chapter",
        "volume", "vol", "specials", "special", "сезон", "сезону", "сезони", "частина", "книга", "глава", "розділ",
        "спецвипуски", "спецвипуск", "сезона", "часть"
    };

    private readonly List<string[]> _phrases;

    private SeasonTitle(int season, IReadOnlyList<string> names, int year, int episodeCount, List<string[]> phrases)
    {
        Season = season;
        Names = names;
        Year = year;
        EpisodeCount = episodeCount;
        _phrases = phrases;
    }

    public int Season { get; }

    /// <summary>The season's own names (TMDb, in the configured language and in English).</summary>
    public IReadOnlyList<string> Names { get; }

    public int Year { get; }

    public int EpisodeCount { get; }

    /// <summary>The map its releases are added with: their season one is this season.</summary>
    public IReadOnlyDictionary<int, int> SeasonMap => new Dictionary<int, int> { [1] = Season };

    /// <summary>
    /// The season <paramref name="season"/> of a series as a title of its own, or null when it is not one: the first
    /// season, no air year, or only generic names ("Season 2", "Сезон 2", the series' own title).
    /// </summary>
    public static SeasonTitle? For(int season, TmdbSeasonInfo? info, IEnumerable<string?> seasonNames, IEnumerable<string?> seriesNames)
    {
        if (season < 2 || info?.Year is not > 0)
        {
            return null;
        }

        var series = seriesNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => SearchTitles.Tokenize(n)).Where(t => t.Length > 0).ToList();
        if (series.Count == 0)
        {
            return null;
        }

        var names = seasonNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !IsGeneric(n, series)).ToList();
        if (names.Count == 0)
        {
            return null;
        }

        // "{series} {season}" as one phrase, and the season's name alone when it already holds the series' title.
        var phrases = new List<string[]>();
        foreach (var name in names)
        {
            var words = SearchTitles.Tokenize(name);
            if (series.Any(s => Contains(words, s)))
            {
                phrases.Add(words);
                continue;
            }

            phrases.AddRange(series.Select(s => s.Concat(words).ToArray()));
        }

        return new SeasonTitle(season, names, info.Year.Value, info.EpisodeCount, phrases.DistinctBy(p => string.Join(' ', p)).ToList());
    }

    /// <summary>A name that says nothing of its own: "Season 2", "Сезон 2", "Specials", or the series' title.</summary>
    internal static bool IsGeneric(string name, IReadOnlyList<string[]> seriesPhrases)
    {
        var words = SearchTitles.Tokenize(name);
        var own = words.Where(w => !GenericWords.Contains(w) && !w.All(char.IsDigit)).ToArray();
        if (own.Length == 0)
        {
            return true;
        }

        // Every word is one of the series' title: the season is named after the series.
        return seriesPhrases.Any(s => own.All(w => s.Contains(w, StringComparer.Ordinal)));
    }

    /// <summary>
    /// Whether <paramref name="release"/> is this season released as a title of its own (by its name and ids; its
    /// files are checked with <see cref="CheckFiles"/>). <paramref name="detail"/> says why not, for a release whose name
    /// does hold the season's title.
    /// </summary>
    public bool Matches(TorrentSearchResult release, int seriesTmdbId, int? seriesTvdbId, out string? detail)
    {
        detail = null;
        var title = release.Title ?? string.Empty;
        if (SearchTitles.Match(title, _phrases) != TitleMatch.Exact)
        {
            return false;
        }

        if (!SearchTitles.ContainsYear(title, Year))
        {
            detail = $"немає року сезону {Year}";
            return false;
        }

        if (release.TmdbId is { } tmdb && tmdb != seriesTmdbId)
        {
            detail = $"TMDb {tmdb} ≠ {seriesTmdbId}";
            return false;
        }

        if (release.TvdbId is { } tvdb && seriesTvdbId is { } own && tvdb != own)
        {
            detail = $"TVDB {tvdb} ≠ {own}";
            return false;
        }

        var tag = SeasonTag.Parse(title);
        if (tag.Seasons.Any(s => s != 1))
        {
            detail = $"у назві {string.Join(", ", tag.Seasons.Take(5).Select(s => $"S{s:D2}"))}";
            return false;
        }

        if (tag.LastEpisode is { } last && EpisodeCount > 0 && last > EpisodeCount)
        {
            detail = $"до E{last:D2}, а в сезоні {EpisodeCount} серій";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Null when the torrent's video files fit this season (season one only, at most <see cref="EpisodeCount"/>
    /// episodes, a map the library accepts), otherwise a short reason.
    /// </summary>
    public string? CheckFiles(IReadOnlyList<string> videoPaths)
    {
        var raw = LayoutPlanner.EpisodesOf(videoPaths);
        if (raw.Count == 0)
        {
            return "немає відеофайлів";
        }

        var seasons = raw.Select(e => e.Season).Distinct().OrderBy(s => s).ToList();
        if (seasons.Any(s => s != 1))
        {
            return $"у файлах сезони {string.Join(", ", seasons.Select(s => $"S{s:D2}"))}";
        }

        var last = raw.Max(e => e.LastEpisode);
        if (EpisodeCount > 0 && last > EpisodeCount)
        {
            return $"у файлах до E{last:D2}, а в сезоні {EpisodeCount} серій";
        }

        return LayoutPlanner.TryNormalizeSeasonMap(SeasonMap, seasons, out _, out var error) ? null : error;
    }

    private static bool Contains(string[] words, string[] phrase)
    {
        for (var start = 0; start + phrase.Length <= words.Length; start++)
        {
            if (phrase.Select((w, i) => string.Equals(words[start + i], w, StringComparison.Ordinal)).All(x => x))
            {
                return true;
            }
        }

        return false;
    }
}
