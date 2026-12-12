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

public partial class TmdbClient
{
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
        foreach (var season in JsonArray(root, "seasons"))
        {
            var number = Int(season, "season_number");
            if (number > 0)
            {
                counts[number] = Int(season, "episode_count");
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
        return new TmdbSeriesState(tmdbId, GetString(root, "name"), GetString(root, "original_name"), year, ended, lastSeason, lastEpisode, counts);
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
