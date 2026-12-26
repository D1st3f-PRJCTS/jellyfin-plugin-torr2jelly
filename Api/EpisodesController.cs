using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>What the new-episode check knows about every series, and the "check now" button. Administrators only.</summary>
[ApiController]
[Route("Plugins/Torr2Jelly/Episodes")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public class EpisodesController : ControllerBase
{
    private static int _running;

    private readonly NewEpisodesService _service;
    private readonly PlaceholderMoviesService _movies;
    private readonly ILibraryManager _library;
    private readonly StrmEngine _engine;
    private readonly RunJournal? _journal;
    private readonly ILogger<EpisodesController> _logger;
    private readonly CancellationToken _stopping;

    public EpisodesController(
        NewEpisodesService service,
        PlaceholderMoviesService movies,
        ILibraryManager library,
        StrmEngine engine,
        ILogger<EpisodesController> logger,
        IHostApplicationLifetime lifetime,
        RunJournal? journal = null)
    {
        _service = service;
        _movies = movies;
        _library = library;
        _engine = engine;
        _logger = logger;
        _journal = journal;

        // A background check stops with Jellyfin: a stop in the middle of a write takes that write back (audit F5).
        _stopping = lifetime.ApplicationStopping;
    }

    /// <summary>A manual check started here is still running.</summary>
    internal static bool IsRunning => Volatile.Read(ref _running) > 0;

    /// <summary>Every series the check has seen: what is missing, what was added last, when it is looked at next.</summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Status()
    {
        var series = _service.Status();
        foreach (var entry in series)
        {
            entry.Key = string.Empty; // server paths stay on the server
        }

        var movies = _movies.Status();
        foreach (var entry in movies)
        {
            entry.Key = string.Empty;
        }

        return Ok(new { running = IsRunning, series, movies });
    }

    /// <summary>
    /// Starts a check in the background, ignoring the per-item schedule: for one series or one movie placeholder
    /// (<paramref name="itemId"/>), or for all series and then the movie placeholders (as many as one scheduled run
    /// takes). Returns at once; <c>GET Episodes</c> shows the result.
    /// </summary>
    [HttpPost("Check")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult Check([FromQuery] Guid? itemId)
    {
        // A movie placeholder is checked by its folder; anything else goes to the new-episode check (which ignores
        // an id that is not one of its series).
        string? movieFolder = null;
        if (itemId != null && _library.GetItemById(itemId.Value) is Movie)
        {
            movieFolder = _engine.ResolveItemDirectory(itemId.Value);
            if (string.IsNullOrEmpty(movieFolder))
            {
                return BadRequest(new { error = "The folder of this movie could not be resolved." });
            }
        }

        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return Conflict(new { error = "A check is already running." });
        }

        var stopping = _stopping;
        _ = Task.Run(async () =>
        {
            try
            {
                if (movieFolder != null)
                {
                    await RunMoviesAsync(movieFolder, stopping);
                    return;
                }

                using (var run = _journal?.Begin("episodes", "manual"))
                {
                    try
                    {
                        var report = await _service.RunAsync(force: true, onlyItem: itemId, stopping);
                        _logger.LogInformation("Manual new-episode check: {Checked} checked, {Added} episode(s) added", report.Checked, report.Added);
                        run?.Succeed(RunSummaries.Episodes(report));
                    }
                    catch (Exception ex)
                    {
                        run?.Fail(ex);
                        throw;
                    }
                }

                var config = Plugin.Instance?.Configuration;
                if (itemId == null && config?.AutoMoviesFillPlaceholders == true)
                {
                    await RunMoviesAsync(null, stopping);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Manual new-episode check failed ({Type})", ex.GetType().Name);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });

        return Accepted(new { started = true });
    }

    private async Task RunMoviesAsync(string? onlyFolder, CancellationToken ct)
    {
        using var run = _journal?.Begin("movies", "manual");
        try
        {
            var movies = await _movies.RunAsync(force: true, ct, onlyFolder);
            _logger.LogInformation("Manual placeholder-movie check: {Checked} checked, {Added} filled", movies.Checked, movies.Added);
            run?.Succeed(RunSummaries.Movies(movies));
        }
        catch (Exception ex)
        {
            run?.Fail(ex);
            throw;
        }
    }
}
