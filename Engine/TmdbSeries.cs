using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// What TMDb knows about a series' run: how far it has aired. <see cref="SeasonEpisodeCounts"/> holds the announced
/// length of every regular season (specials, season 0, are left out).
/// </summary>
public sealed record TmdbSeriesState(
    int TmdbId,
    string? Name,
    string? OriginalName,
    int? FirstAirYear,
    bool Ended,
    int LastSeason,
    int LastEpisode,
    IReadOnlyDictionary<int, int> SeasonEpisodeCounts)
{
    /// <summary>The regular seasons' names (in the configured language), first air years and lengths.</summary>
    public IReadOnlyDictionary<int, TmdbSeasonInfo> Seasons { get; init; } = new Dictionary<int, TmdbSeasonInfo>();

    /// <summary>The series' description (configured language).</summary>
    public string? Overview { get; init; }

    /// <summary>Episodes of <paramref name="season"/> that have aired: the whole season for earlier ones.</summary>
    public int Aired(int season)
    {
        if (season < 1 || season > LastSeason)
        {
            return 0;
        }

        if (season == LastSeason)
        {
            return LastEpisode;
        }

        return SeasonEpisodeCounts.TryGetValue(season, out var count) ? count : 0;
    }
}

/// <summary>One season as TMDb lists it under the series: its name, the year it first aired, its length.</summary>
public sealed record TmdbSeasonInfo(string? Name, int? Year, int EpisodeCount);

public partial class TmdbClient
{
    /// <summary>The names of a series' regular seasons in <paramref name="language"/> (<c>/tv/{id}</c>).</summary>
    public async Task<IReadOnlyDictionary<int, string>> GetSeasonNamesAsync(int tmdbId, string language, CancellationToken ct = default)
    {
        var key = GetKey();
        var path = "/tv/" + tmdbId.ToString(CultureInfo.InvariantCulture);
        using var doc = await GetJsonAsync(key, path, new[] { ("language", language) }, ct);
        var names = new Dictionary<int, string>();
        foreach (var season in JsonArray(doc.RootElement, "seasons"))
        {
            var number = Int(season, "season_number");
            var name = GetString(season, "name");
            if (number > 0 && !string.IsNullOrWhiteSpace(name))
            {
                names[number] = name.Trim();
            }
        }

        return names;
    }

    /// <summary>How far a series has aired (<c>/tv/{id}</c>). Throws <see cref="TmdbException"/> like every lookup.</summary>
    public async Task<TmdbSeriesState> GetSeriesStateAsync(int tmdbId, CancellationToken ct = default)
    {
        var key = GetKey();
        var path = "/tv/" + tmdbId.ToString(CultureInfo.InvariantCulture);
        using var doc = await GetJsonAsync(key, path, new[] { ("language", ConfiguredLanguage()) }, ct);
        var root = doc.RootElement;

        var lastSeason = 0;
        var lastEpisode = 0;
        if (root.TryGetProperty("last_episode_to_air", out var last) && last.ValueKind == JsonValueKind.Object)
        {
            lastSeason = Int(last, "season_number");
            lastEpisode = Int(last, "episode_number");
        }

        var counts = new Dictionary<int, int>();
        var seasons = new Dictionary<int, TmdbSeasonInfo>();
        foreach (var season in JsonArray(root, "seasons"))
        {
            var number = Int(season, "season_number");
            if (number > 0)
            {
                counts[number] = Int(season, "episode_count");
                var aired = GetString(season, "air_date");
                int? airYear = aired != null && aired.Length >= 4 && int.TryParse(aired.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y) ? y : null;
                seasons[number] = new TmdbSeasonInfo(GetString(season, "name"), airYear, counts[number]);
            }
        }

        int? year = null;
        var date = GetString(root, "first_air_date");
        if (date != null && date.Length >= 4 && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            year = parsed;
        }

        var status = GetString(root, "status") ?? string.Empty;
        var ended = status.Equals("Ended", StringComparison.OrdinalIgnoreCase) || status.Equals("Canceled", StringComparison.OrdinalIgnoreCase);
        return new TmdbSeriesState(tmdbId, GetString(root, "name"), GetString(root, "original_name"), year, ended, lastSeason, lastEpisode, counts) { Seasons = seasons, Overview = GetString(root, "overview") };
    }

    /// <summary>The TMDb id of the movie an IMDb id names (<c>/find</c>), or null.</summary>
    public async Task<int?> FindMovieIdAsync(string imdbId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return null;
        }

        var key = GetKey();
        using var doc = await GetJsonAsync(key, "/find/" + Uri.EscapeDataString(imdbId.Trim()), new[] { ("external_source", "imdb_id") }, ct);
        var found = JsonArray(doc.RootElement, "movie_results").Select(e => Int(e, "id")).FirstOrDefault(v => v > 0);
        return found > 0 ? found : null;
    }

    /// <summary>The TMDb id of the series an IMDb or TVDB id names (<c>/find</c>), or null.</summary>
    public async Task<int?> FindSeriesIdAsync(string? imdbId, int? tvdbId, CancellationToken ct = default)
    {
        var key = GetKey();
        var lookups = new List<(string Id, string Source)>();
        if (!string.IsNullOrWhiteSpace(imdbId))
        {
            lookups.Add((imdbId.Trim(), "imdb_id"));
        }

        if (tvdbId is > 0)
        {
            lookups.Add((tvdbId.Value.ToString(CultureInfo.InvariantCulture), "tvdb_id"));
        }

        foreach (var (id, source) in lookups)
        {
            using var doc = await GetJsonAsync(key, "/find/" + Uri.EscapeDataString(id), new[] { ("external_source", source) }, ct);
            var found = JsonArray(doc.RootElement, "tv_results").Select(e => Int(e, "id")).FirstOrDefault(v => v > 0);
            if (found > 0)
            {
                return found;
            }
        }

        return null;
    }
}
