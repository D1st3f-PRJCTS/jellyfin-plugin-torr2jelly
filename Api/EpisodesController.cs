using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
    private readonly ILogger<EpisodesController> _logger;

    public EpisodesController(NewEpisodesService service, PlaceholderMoviesService movies, ILogger<EpisodesController> logger)
    {
        _service = service;
        _movies = movies;
        _logger = logger;
    }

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

        return Ok(new { running = Volatile.Read(ref _running) > 0, series, movies });
    }

    /// <summary>
    /// Starts a check in the background, for one series (<paramref name="itemId"/>) or for all series and then the
    /// movie placeholders (as many as one scheduled run takes), ignoring the per-item schedule. Returns at once;
    /// <c>GET Episodes</c> shows the result.
    /// </summary>
    [HttpPost("Check")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult Check([FromQuery] Guid? itemId)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return Conflict(new { error = "A check is already running." });
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var report = await _service.RunAsync(force: true, onlyItem: itemId, CancellationToken.None);
                _logger.LogInformation("Manual new-episode check: {Checked} checked, {Added} episode(s) added", report.Checked, report.Added);
                var config = Plugin.Instance?.Configuration;
                if (itemId == null && config?.AutoMoviesFillPlaceholders == true)
                {
                    var movies = await _movies.RunAsync(force: true, CancellationToken.None);
                    _logger.LogInformation("Manual placeholder-movie check: {Checked} checked, {Added} filled", movies.Checked, movies.Added);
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
}
