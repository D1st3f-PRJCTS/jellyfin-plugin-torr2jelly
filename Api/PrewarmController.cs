using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>What the next-episode prewarm did lately (since the server started). Administrators only.</summary>
[ApiController]
[Route("Plugins/Torr2Jelly/Prewarm")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public class PrewarmController : ControllerBase
{
    private readonly NextEpisodePrewarmer _prewarmer;

    public PrewarmController(NextEpisodePrewarmer prewarmer)
    {
        _prewarmer = prewarmer;
    }

    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Recent()
    {
        var enabled = Plugin.Instance?.Configuration?.PrewarmNextEpisodeEnabled ?? true;
        return Ok(new { enabled, recent = _prewarmer.Recent() });
    }
}
