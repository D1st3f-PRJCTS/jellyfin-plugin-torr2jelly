using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>The movies and seasons waiting for a version with Ukrainian audio, and "check now". Administrators only.</summary>
[ApiController]
[Route("Plugins/Torr2Jelly/UkrUpgrade")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public class UkrUpgradeController : ControllerBase
{
    private static int _running;

    private readonly UkrUpgradeService _service;
    private readonly ILogger<UkrUpgradeController> _logger;

    public UkrUpgradeController(UkrUpgradeService service, ILogger<UkrUpgradeController> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <summary>Every movie or season known to lack Ukrainian audio, with the releases the last search looked at.</summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Status()
    {
        var items = _service.Status();
        foreach (var item in items)
        {
            item.Key = string.Empty; // server paths stay on the server
        }

        var enabled = Plugin.Instance?.Configuration?.UkrUpgradeEnabled ?? true;
        return Ok(new { running = Volatile.Read(ref _running) > 0, enabled, items });
    }

    /// <summary>Starts a check in the background, ignoring the per-item schedule; <c>GET UkrUpgrade</c> shows the result.</summary>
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
                _logger.LogInformation("Manual Ukrainian-audio check: {Searched} searched, {Added} added", report.Searched, report.Added);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Manual Ukrainian-audio check failed ({Type})", ex.GetType().Name);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });

        return Accepted(new { started = true });
    }
}
