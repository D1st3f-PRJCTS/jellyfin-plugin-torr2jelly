using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>The notification channels (Telegram). Administrators only.</summary>
[ApiController]
[Route("Plugins/Torr2Jelly/Notifications")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public class NotificationsController : ControllerBase
{
    private readonly Notifier _notifier;

    public NotificationsController(Notifier notifier)
    {
        _notifier = notifier;
    }

    /// <summary>
    /// Sends a test message with the saved settings. <c>ok</c> tells whether it was delivered; <c>code</c> otherwise:
    /// not_configured, unauthorized (wrong token), chat_not_found (wrong chat id, or the bot was never started in it),
    /// rate_limited, timeout, failed.
    /// </summary>
    [HttpPost("Test")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> Test(CancellationToken cancellationToken)
    {
        var error = await _notifier.SendTestAsync(cancellationToken);
        return Ok(new { ok = error == null, code = error });
    }
}
