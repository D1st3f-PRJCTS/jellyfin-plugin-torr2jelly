using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>
/// The movies and seasons waiting for a version in the preferred audio language, and "check now". Administrators only.
/// Also answers on the route of releases up to 1.10 (<c>UkrUpgrade</c>) for one release.
/// </summary>
[ApiController]
[Route("Plugins/Torr2Jelly/AudioUpgrade")]
[Route("Plugins/Torr2Jelly/UkrUpgrade")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public class AudioUpgradeController : ControllerBase
{
    private static int _running;

    private readonly AudioUpgradeService _service;
    private readonly ILogger<AudioUpgradeController> _logger;

    public AudioUpgradeController(AudioUpgradeService service, ILogger<AudioUpgradeController> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <summary>Every movie or season known to lack the preferred audio language, with the releases the last search looked at.</summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Status()
    {
        var items = _service.Status();
        foreach (var item in items)
        {
            item.Key = string.Empty; // server paths stay on the server
        }

        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var language = Search.AudioLanguages.Normalize(config.PreferredAudioLanguage);
        var enabled = config.AudioUpgradeEnabled && language.Length > 0;
        return Ok(new { running = Volatile.Read(ref _running) > 0, enabled, language, items });
    }

    /// <summary>
    /// Sends a movie or season that needs attention (a version in the language was added and did not bring it) back to the
    /// search; it is looked at in the next run (or <c>POST Check</c>). <paramref name="season"/> narrows a series to one
    /// season. 404 when the item has nothing to reset.
    /// </summary>
    [HttpPost("Reset")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Reset([FromQuery] Guid itemId, [FromQuery] int? season)
    {
        var reset = _service.Reset(itemId, season);
        return reset > 0 ? Ok(new { reset }) : NotFound(new { error = "Nothing to reset for this item." });
    }

    /// <summary>Starts a check in the background, ignoring the per-item schedule; <c>GET AudioUpgrade</c> shows the result.</summary>
    [HttpPost("Check")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult Check()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return Conflict(new { error = "A check is already running." });
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var report = await _service.RunAsync(force: true, CancellationToken.None);
                _logger.LogInformation("Manual preferred-audio check: {Searched} searched, {Added} added", report.Searched, report.Added);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Manual preferred-audio check failed ({Type})", ex.GetType().Name);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });

        return Accepted(new { started = true });
    }
}
