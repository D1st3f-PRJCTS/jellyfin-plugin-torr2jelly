using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>
/// What any logged-in user may ask about the library: the configured categories (names only) and why an item has no
/// stream yet ("why is it missing" on the item page). Release candidates and their links are only given to
/// administrators.
/// </summary>
[ApiController]
[Route("Plugins/Torr2Jelly")]
[Authorize]
public sealed class ItemStatusController : ControllerBase
{
    // Series states that are worth explaining even when the series has episodes.
    private static readonly HashSet<string> ExplainedSeriesStates = new(StringComparer.Ordinal)
    {
        "missing", "duplicate", "error", "no_id", "placeholder"
    };

    // The only fields of the automatic checks' state a regular user gets (no release names, links or candidates).
    private static readonly HashSet<string> UserFields = new(StringComparer.Ordinal)
    {
        "State", "Missing", "Message", "LastAdded", "LastCheckedUtc", "NextCheckUtc", "WaitingSinceUtc", "MissingSinceUtc", "Name", "TmdbId"
    };

    private readonly ILibraryManager _library;
    private readonly StrmEngine _engine;
    private readonly NewEpisodesService _episodes;
    private readonly PlaceholderMoviesService _movies;
    private readonly RequestService _requests;
    private readonly RequestStore _requestStore;
    private readonly ItemVisibility _visibility;
    private readonly ILogger<ItemStatusController> _logger;

    public ItemStatusController(
        ILibraryManager library,
        StrmEngine engine,
        NewEpisodesService episodes,
        PlaceholderMoviesService movies,
        RequestService requests,
        RequestStore requestStore,
        ItemVisibility visibility,
        ILogger<ItemStatusController> logger)
    {
        _visibility = visibility;
        _library = library;
        _engine = engine;
        _episodes = episodes;
        _movies = movies;
        _requests = requests;
        _requestStore = requestStore;
        _logger = logger;
    }

    /// <summary>The configured categories without their folders (the search page's "Add to" picker).</summary>
    [HttpGet("Categories")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<List<CategoryInfoDto>> Categories()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var categories = config.Categories is { Count: > 0 } ? config.Categories : PluginConfiguration.GetDefaultCategories();
        return Ok(categories
            .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Name))
            .Select(c => new CategoryInfoDto
            {
                Name = c.Name.Trim(),
                Type = string.Equals(c.Type, "show", StringComparison.OrdinalIgnoreCase) ? "show" : "movie",
                IsDefault = c.IsDefault
            })
            .ToList());
    }

    /// <summary>
    /// Why a movie or series has no stream (yet): whether it is a placeholder, what the automatic check found last
    /// time, when it looks again, and who requested it. 204 when there is nothing to explain (a movie with a stream,
    /// a series that is complete, any other item type).
    /// </summary>
    [HttpGet("Items/{itemId:guid}/Availability")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Availability([FromRoute] Guid itemId)
    {
        var item = _library.GetItemById(itemId);
        if (item == null)
        {
            return NotFound(new { error = "Item not found.", code = "not_found" });
        }

        var isAdmin = User.IsInRole(ApiPolicies.AdministratorRole);
        var user = RequestsController.CurrentUser(User);

        // An item the caller may not see does not exist for them.
        if (!isAdmin && (user == null || !_visibility.CanSee(user.Id, item)))
        {
            return NotFound(new { error = "Item not found.", code = "not_found" });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var tmdb = int.TryParse(item.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tmdb), out var parsed) && parsed > 0 ? parsed : (int?)null;
        var result = new JsonObject
        {
            ["ItemId"] = itemId,
            ["Name"] = item.Name,
            ["IsAdmin"] = isAdmin,
            ["Running"] = EpisodesController.IsRunning,
            ["RequestsEnabled"] = config.RequestsEnabled
        };

        object? watch;
        string kind;
        try
        {
            if (item is Movie)
            {
                kind = "movie";
                var dir = _engine.ResolveItemDirectory(itemId);
                if (string.IsNullOrEmpty(dir) || !IsMoviePlaceholder(dir))
                {
                    return NoContent();
                }

                watch = _movies.Status().FirstOrDefault(m => SamePath(m.Key, dir));
                result["IsPlaceholder"] = true;
                result["AutoSearch"] = config.AutoMoviesFillPlaceholders;
            }
            else if (item is Series)
            {
                kind = "series";
                var dir = item.Path;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                {
                    return NoContent();
                }

                var state = _episodes.Status().FirstOrDefault(s => s.ItemId == itemId || SamePath(s.Key, dir));
                var (show, placeholder, real) = DecideSeries(_engine, dir, state);
                if (!show)
                {
                    return NoContent();
                }

                watch = state;
                result["IsPlaceholder"] = placeholder;
                result["MissingCount"] = state?.Missing?.Count ?? 0;
                result["AutoSearch"] = config.AutoEpisodesEnabled &&
                    (real > 0 || config.AutoEpisodesFillPlaceholders || _requestStore.IsRequestedSeries(state?.TmdbId ?? tmdb));
            }
            else
            {
                return NoContent();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "The availability of item {ItemId} could not be read", itemId);
            return NoContent();
        }

        result["Kind"] = kind;
        result["TmdbId"] = tmdb;
        result["Watch"] = watch == null ? null : Sanitize(JsonSerializer.SerializeToNode(watch, watch.GetType()), isAdmin);

        if (user != null && tmdb != null)
        {
            var request = _requests.FindForTitle(kind, tmdb.Value, user);
            if (request != null)
            {
                result["Request"] = JsonSerializer.SerializeToNode(request);
            }
        }

        return Ok(result);
    }

    /// <summary>
    /// Whether a series is worth explaining: its folder must be one the plugin manages (as for the new-episode check),
    /// and a series without a single torrent episode only counts when it really is a placeholder (a series of video
    /// files or of other .strm files is not "only a placeholder"). A series with episodes is explained when the check
    /// says something is missing or wrong.
    /// </summary>
    internal static (bool Show, bool IsPlaceholder, int RealEpisodes) DecideSeries(StrmEngine engine, string dir, EpisodeWatchDto? state)
    {
        if (!engine.IsValidSeriesDirectory(dir, out _))
        {
            return (false, false, 0);
        }

        var real = engine.ListSeriesEpisodes(dir).Count(e => e.Hash != null);
        if (real == 0)
        {
            var placeholder = StrmEngine.ClassifyLibraryDirectory(dir) == LibraryIdSnapshot.AsPlaceholder;
            return (placeholder, placeholder, 0);
        }

        var missing = state?.Missing?.Count ?? 0;
        var explain = missing > 0 || (state != null && ExplainedSeriesStates.Contains(state.State));
        return (explain, false, real);
    }

    // The movie folder holds a placeholder and no real stream.
    private static bool IsMoviePlaceholder(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return false;
        }

        var placeholder = false;
        foreach (var file in Directory.EnumerateFiles(dir, "*.strm"))
        {
            var text = System.IO.File.ReadAllText(file);
            if (TorrentHash.TryExtractFromStrm(text, out _))
            {
                return false;
            }

            placeholder |= StrmEngine.IsPlaceholderStrmText(text);
        }

        return placeholder;
    }

    /// <summary>
    /// The state as the caller may see it: without the server path, and for a regular user only the fields of
    /// <see cref="UserFields"/> (whatever the automatic checks add to their state later stays with administrators).
    /// </summary>
    internal static JsonNode? Sanitize(JsonNode? node, bool isAdmin)
    {
        if (node is not JsonObject obj)
        {
            return node;
        }

        obj.Remove("Key");
        if (!isAdmin)
        {
            foreach (var field in obj.Select(p => p.Key).Where(k => !UserFields.Contains(k)).ToList())
            {
                obj.Remove(field);
            }
        }

        return obj;
    }

    private static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
