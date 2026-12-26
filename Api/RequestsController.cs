using System.Security.Claims;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>
/// "I want to watch" requests. Any logged-in user looks titles up on TMDb (never on the trackers), sends requests and
/// sees their own; administrators see all of them and approve or reject. The class policy lets every user in; the
/// administrator actions add the elevation policy (ASP.NET Core requires both to pass).
/// </summary>
[ApiController]
[Route("Plugins/Torr2Jelly/Requests")]
[Authorize]
public sealed class RequestsController : ControllerBase
{
    private const int MaxQueryLength = 100;

    private readonly RequestService _requests;
    private readonly TmdbClient _tmdb;
    private readonly ILogger<RequestsController> _logger;

    public RequestsController(RequestService requests, TmdbClient tmdb, ILogger<RequestsController> logger)
    {
        _requests = requests;
        _tmdb = tmdb;
        _logger = logger;
    }

    /// <summary>The caller as a request user: id and name from Jellyfin's claims.</summary>
    internal static RequestUser? CurrentUser(ClaimsPrincipal user)
    {
        var id = user.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(id, out var userId) || userId == Guid.Empty)
        {
            return null;
        }

        var name = user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value ?? string.Empty;
        return new RequestUser(userId, name, user.IsInRole(ApiPolicies.AdministratorRole));
    }

    [HttpGet("Config")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<RequestConfigDto> GetConfig()
    {
        var user = CurrentUser(User);
        if (user == null)
        {
            return Unauthorized(new { error = "Unknown user.", code = "no_user" });
        }

        return Ok(_requests.GetConfig(user));
    }

    /// <summary>TMDb search (movies and series) with library and request state. Never touches the trackers.</summary>
    [HttpGet("Search")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<List<RequestSearchResultDto>>> Search(
        [FromQuery] string? query = null,
        [FromQuery] string? type = null,
        CancellationToken cancellationToken = default)
    {
        var user = CurrentUser(User);
        if (user == null)
        {
            return Unauthorized(new { error = "Unknown user.", code = "no_user" });
        }

        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        if (!user.IsAdmin && !config.RequestsEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Requests are turned off.", code = "requests_disabled" });
        }

        query = (query ?? string.Empty).Trim();
        if (query.Length < 2)
        {
            return Ok(new List<RequestSearchResultDto>());
        }

        if (query.Length > MaxQueryLength)
        {
            query = query[..MaxQueryLength];
        }

        try
        {
            var kind = (type ?? string.Empty).Trim().ToLowerInvariant() is "movie" or "tv" ? type!.Trim().ToLowerInvariant() : "all";
            var matches = await _tmdb.SearchAsync(query, kind, null, null, cancellationToken);
            var results = matches.Select(m => m.Dto.Clone()).ToList();
            return Ok(results.Count == 0 ? new List<RequestSearchResultDto>() : await Task.Run(() => _requests.Annotate(results, user), cancellationToken));
        }
        catch (TmdbException ex)
        {
            return TmdbError(ex.Code);
        }
    }

    /// <summary>The caller's requests; <c>all=true</c> lists everybody's (administrators only).</summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<List<RequestViewDto>>> List([FromQuery] bool all = false, CancellationToken cancellationToken = default)
    {
        var user = CurrentUser(User);
        if (user == null)
        {
            return Unauthorized(new { error = "Unknown user.", code = "no_user" });
        }

        if (all && !user.IsAdmin)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrators only.", code = "forbidden" });
        }

        return Ok(await Task.Run(() => _requests.List(user, all), cancellationToken));
    }

    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<RequestViewDto>> Create([FromBody] CreateRequestDto? body, CancellationToken cancellationToken)
    {
        var user = CurrentUser(User);
        if (user == null)
        {
            return Unauthorized(new { error = "Unknown user.", code = "no_user" });
        }

        RequestCreateResult result;
        try
        {
            result = await _requests.CreateAsync(user, body?.Kind, body?.TmdbId ?? 0, body?.PosterUrl, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Creating a request failed");
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "The request could not be saved.", code = "request_failed" });
        }

        return result.Error switch
        {
            null => Ok(result.Request),
            "requests_disabled" => StatusCode(StatusCodes.Status403Forbidden, new { error = "Requests are turned off.", code = result.Error }),
            "invalid_kind" or "invalid_id" => BadRequest(new { error = "Invalid title.", code = result.Error }),
            "in_library" => Conflict(new { error = "Already in the library.", code = result.Error, itemId = result.ItemId }),
            "quota_exceeded" => StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Request limit reached.", code = result.Error }),
            _ => TmdbError(result.Error)
        };
    }

    [HttpPost("{id:guid}/Approve")]
    [Authorize(Policy = ApiPolicies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RequestViewDto>> Approve([FromRoute] Guid id, CancellationToken cancellationToken)
    {
        var user = CurrentUser(User);
        if (user == null)
        {
            return Unauthorized(new { error = "Unknown user.", code = "no_user" });
        }

        var view = await _requests.ApproveAsync(id, user, cancellationToken);
        return view == null ? NotFound(new { error = "No such request.", code = "not_found" }) : Ok(view);
    }

    [HttpPost("{id:guid}/Reject")]
    [Authorize(Policy = ApiPolicies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<RequestViewDto> Reject([FromRoute] Guid id, [FromBody] RejectRequestDto? body)
    {
        var user = CurrentUser(User);
        if (user == null)
        {
            return Unauthorized(new { error = "Unknown user.", code = "no_user" });
        }

        var view = _requests.Reject(id, user, body?.Note);
        return view == null ? NotFound(new { error = "No such request.", code = "not_found" }) : Ok(view);
    }

    /// <summary>Withdraws the caller's request (administrators: removes any). The library is never touched.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Withdraw([FromRoute] Guid id)
    {
        var user = CurrentUser(User);
        if (user == null)
        {
            return Unauthorized(new { error = "Unknown user.", code = "no_user" });
        }

        return _requests.Withdraw(id, user) switch
        {
            null => Ok(new { success = true }),
            "forbidden" => StatusCode(StatusCodes.Status403Forbidden, new { error = "Not your request.", code = "forbidden" }),
            _ => NotFound(new { error = "No such request.", code = "not_found" })
        };
    }

    private ObjectResult TmdbError(string code) => code switch
    {
        TmdbClient.CodeKeyMissing => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "No TMDb API key is configured.", code }),
        TmdbClient.CodeKeyInvalid => StatusCode(StatusCodes.Status502BadGateway, new { error = "TMDb rejected the API key.", code }),
        _ => StatusCode(StatusCodes.Status502BadGateway, new { error = "TMDb could not be reached.", code = TmdbClient.CodeFailed })
    };
}
