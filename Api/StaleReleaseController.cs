using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>Torrents whose release the tracker replaced or dropped, what was done about them, and "check now". Administrators only.</summary>
[ApiController]
[Route("Plugins/Torr2Jelly/Stale")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public class StaleReleaseController : ControllerBase
{
    private static int _running;

    private readonly StaleReleaseService _service;
    private readonly ILogger<StaleReleaseController> _logger;

    public StaleReleaseController(StaleReleaseService service, ILogger<StaleReleaseController> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <summary>
    /// The torrents with something to say (stale, replaced, suspect...), with their signals and the candidates of the
    /// last replacement search. <paramref name="all"/> lists the healthy ones too; <paramref name="itemId"/> narrows the
    /// list to one movie or series.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Status([FromQuery] bool all = false, [FromQuery] Guid? itemId = null)
    {
        var items = _service.Status(all, itemId);
        foreach (var item in items)
        {
            item.Dir = null; // server paths stay on the server
        }

        var enabled = Plugin.Instance?.Configuration?.StaleCheckEnabled ?? true;
        return Ok(new { running = Volatile.Read(ref _running) > 0, enabled, items });
    }

    /// <summary>Forgets what the check found about one torrent: it is looked at from scratch in the next run. 404 when unknown.</summary>
    [HttpPost("Reset")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Reset([FromQuery] string hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || !TorrentHash.IsValid(TorrentHash.Normalize(hash)))
        {
            return BadRequest(new { error = "A torrent hash is required." });
        }

        return _service.Reset(hash) ? Ok(new { reset = true }) : NotFound(new { error = "The check does not know this torrent." });
    }

    /// <summary>
    /// Starts a check in the background, ignoring the per-torrent schedule (only the item of <paramref name="hash"/>
    /// when given); <c>GET Stale</c> shows the result.
    /// </summary>
    [HttpPost("Check")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult Check([FromQuery] string? hash = null)
    {
        if (hash != null && !TorrentHash.IsValid(TorrentHash.Normalize(hash)))
        {
            return BadRequest(new { error = "Not a torrent hash." });
        }

        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return Conflict(new { error = "A check is already running." });
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var report = await _service.RunAsync(force: true, CancellationToken.None, onlyHash: hash);
                _logger.LogInformation("Manual stale-release check: {Searched} searched, {Stale} stale, {Replaced} replaced", report.Searched, report.Stale, report.Replaced);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Manual stale-release check failed ({Type})", ex.GetType().Name);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });

        return Accepted(new { started = true });
    }
}
