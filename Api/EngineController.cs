using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>
/// The embedded engine: status, settings, the write-only VPN configuration, the explicit switch between the external
/// TorrServer and the engine, and the import from TorrServer. Administrators only.
/// </summary>
[ApiController]
[Route("Plugins/Torr2Jelly/Engine")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public class EngineController : ControllerBase
{
    // A copy of TorrServer's config.db (88 MB on a library of ~270 torrents) with room to spare.
    private const long MaxDbUpload = 1024L * 1024 * 1024;

    private readonly ILogger<EngineController> _logger;
    private readonly EngineManager _engine;
    private readonly EngineModeService _modes;
    private readonly EngineApiClient _api;
    private readonly EnginePaths _paths;

    public EngineController(ILogger<EngineController> logger, EngineManager engine, EngineModeService modes, EngineApiClient api, EnginePaths paths)
    {
        _logger = logger;
        _engine = engine;
        _modes = modes;
        _api = api;
        _paths = paths;
    }

    private static EngineConfiguration Settings() =>
        (Plugin.Instance?.Configuration?.Engine ?? new EngineConfiguration()).Normalized();

    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<EngineStatusDto> GetStatus()
    {
        return Ok(BuildStatus());
    }

    private EngineStatusDto BuildStatus()
    {
        var engine = Settings();
        var runtime = _engine.GetStatus();
        return new EngineStatusDto
        {
            Mode = engine.Mode,
            Settings = ToDto(engine),
            State = runtime.State.ToString(),
            Message = runtime.Message,
            Pid = runtime.Pid,
            Adopted = runtime.Adopted,
            BinaryVersion = runtime.BinaryVersion,
            BinaryIsManual = runtime.BinaryIsManual,
            BundledVersion = runtime.BundledVersion,
            Platform = runtime.Platform,
            LastExitCode = runtime.LastExitCode,
            Restarts = runtime.Restarts,
            NextAttemptUtc = runtime.NextAttemptUtc,
            RestartPending = runtime.RestartPending,
            BaseUrl = runtime.BaseUrl,
            Health = runtime.Health,
            HealthCheckedUtc = runtime.HealthCheckedUtc,
            HasWireGuardConfig = _paths.HasWireGuardConfig,
            WireGuardEndpoint = WireGuardConfig.ReadEndpoint(_paths.WireGuardFile),
            DataDirectoryEffective = _paths.DataDirectory(engine),
            CacheDirectoryEffective = _paths.CacheDirectory(engine),
            StreamBase = _modes.GetStreamBaseStatus(),
            ModeSwitch = _modes.GetSwitchStatus(),
            Warning = JoinWarnings(
                engine.IsEmbedded && Plugin.Instance?.Configuration.RouteStreamsThroughJellyfin == false ? EngineModeService.RoutingRequired : null,
                _paths.DataFolderWarning(engine))
        };
    }

    private static string? JoinWarnings(params string?[] warnings)
    {
        var present = warnings.Where(w => !string.IsNullOrWhiteSpace(w)).ToArray();
        return present.Length == 0 ? null : string.Join(" ", present);
    }

    internal static EngineSettingsDto ToDto(EngineConfiguration e) => new()
    {
        Enabled = e.Enabled,
        ApiPort = e.ApiPort,
        DataDirectory = e.DataDirectory,
        CacheDirectory = e.CacheDirectory,
        CacheBudgetGb = e.CacheBudgetGb,
        MinFreeGb = e.MinFreeGb,
        UploadLimitKbps = e.UploadLimitKbps,
        DownloadLimitKbps = e.DownloadLimitKbps,
        SeedRatio = e.SeedRatio,
        SeedHours = e.SeedHours,
        SeedLimitWhileStreamingKbps = e.SeedLimitWhileStreamingKbps,
        PeerPort = e.PeerPort,
        KeepRunningAcrossRestarts = e.KeepRunningAcrossRestarts,
        BinaryPath = e.BinaryPath,
        Dht = e.Dht,
        PrivateTrackerHosts = e.PrivateTrackerHosts,
        VpnEnabled = e.VpnEnabled,
        NatPmp = e.NatPmp,
        NatPmpGateway = e.NatPmpGateway
    };

    /// <summary>Checks the settings the admin sent; null when they are fine.</summary>
    internal static string? Validate(EngineSettingsDto dto, bool hasWireGuard)
    {
        if (dto.ApiPort is < 1024 or > 65535)
        {
            return "The engine port must be between 1024 and 65535.";
        }

        foreach (var (name, value) in new[] { ("data folder", dto.DataDirectory), ("cache folder", dto.CacheDirectory), ("binary path", dto.BinaryPath) })
        {
            var v = (value ?? string.Empty).Trim();
            if (v.Length > 0 && (!Path.IsPathRooted(v) || v.Split('/', '\\').Any(s => s == "..")))
            {
                return $"The engine {name} must be an absolute path without '..'.";
            }
        }

        if (dto.CacheBudgetGb < 1)
        {
            return "The cache budget must be at least 1 GB.";
        }

        if (dto.MinFreeGb < 0 || dto.UploadLimitKbps < 0 || dto.DownloadLimitKbps < 0 || dto.SeedHours < 0 ||
            dto.SeedLimitWhileStreamingKbps < 0 || dto.PeerPort is < 0 or > 65535)
        {
            return "Limits, hours and ports must not be negative (ports up to 65535).";
        }

        if (!double.IsFinite(dto.SeedRatio) || dto.SeedRatio < 0 || dto.SeedRatio > 100)
        {
            return "The seeding ratio must be between 0 and 100.";
        }

        EngineConfiguration.ParseHosts(dto.PrivateTrackerHosts, out var badHosts);
        if (badHosts.Count > 0)
        {
            return "Not a host name: " + string.Join(", ", badHosts.Take(5)) + ". List the private trackers' hosts, separated by commas (for example tracker.example.org).";
        }

        if (dto.VpnEnabled && !hasWireGuard)
        {
            return "Store a WireGuard configuration before switching the VPN on.";
        }

        return null;
    }

    [HttpPost("Settings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> SaveSettings([FromBody] EngineSettingsDto dto, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "The plugin is not initialised." });
        }

        var error = Validate(dto, _paths.HasWireGuardConfig);
        if (error != null)
        {
            return BadRequest(new { error });
        }

        string oldStreamBase;
        string newStreamBase;
        bool portChanged;
        await Torr2JellyApiController.SettingsLock.WaitAsync(cancellationToken);
        try
        {
            var config = plugin.Configuration;
            oldStreamBase = EngineEndpoints.StreamBase(config);
            var engine = config.Engine ?? new EngineConfiguration();
            portChanged = engine.Normalized().ApiPort != dto.ApiPort;
            engine.Enabled = dto.Enabled;
            engine.ApiPort = dto.ApiPort;
            engine.DataDirectory = dto.DataDirectory ?? string.Empty;
            engine.CacheDirectory = dto.CacheDirectory ?? string.Empty;
            engine.CacheBudgetGb = dto.CacheBudgetGb;
            engine.MinFreeGb = dto.MinFreeGb;
            engine.UploadLimitKbps = dto.UploadLimitKbps;
            engine.DownloadLimitKbps = dto.DownloadLimitKbps;
            engine.SeedRatio = dto.SeedRatio;
            engine.SeedHours = dto.SeedHours;
            engine.SeedLimitWhileStreamingKbps = dto.SeedLimitWhileStreamingKbps;
            engine.PeerPort = dto.PeerPort;
            engine.KeepRunningAcrossRestarts = dto.KeepRunningAcrossRestarts;
            engine.BinaryPath = dto.BinaryPath ?? string.Empty;
            engine.Dht = dto.Dht;
            engine.PrivateTrackerHosts = dto.PrivateTrackerHosts ?? string.Empty;
            engine.VpnEnabled = dto.VpnEnabled;
            engine.NatPmp = dto.NatPmp;
            engine.NatPmpGateway = dto.NatPmpGateway ?? string.Empty;
            config.Engine = engine.Normalized();
            plugin.SaveConfiguration();
            newStreamBase = EngineEndpoints.StreamBase(config);
        }
        finally
        {
            Torr2JellyApiController.SettingsLock.Release();
        }

        var applied = await _engine.ApplySettingsAsync(cancellationToken);
        if (portChanged)
        {
            // A deliberate change of the address: restart now rather than when no stream plays, or new playback
            // would go to a port nobody listens on yet.
            _engine.RequestRestart(force: true);
        }

        // In the embedded mode a new engine port is a new address in every .strm.
        int? rewritten = null;
        if (!string.Equals(StreamBaseHistory.NormalizeBase(oldStreamBase), StreamBaseHistory.NormalizeBase(newStreamBase), StringComparison.OrdinalIgnoreCase))
        {
            var pass = await _modes.OnStreamBaseChangedAsync(oldStreamBase, cancellationToken);
            rewritten = pass?.Rewritten;
        }

        return Ok(new { success = true, applied, rewritten, status = BuildStatus() });
    }

    [HttpPost("WireGuard")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> SaveWireGuard([FromBody] EngineWireGuardRequest request, CancellationToken cancellationToken)
    {
        var result = WireGuardConfig.Validate(request?.Config);
        if (!result.Ok)
        {
            return BadRequest(new { error = result.Error });
        }

        try
        {
            _paths.EnsureRoot();
            EnginePaths.WritePrivateFile(_paths.WireGuardFile, result.Normalized!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Conflict(new { error = ex.Message });
        }

        _logger.LogInformation("A WireGuard configuration was stored for the embedded engine (peer {Endpoint})", result.Endpoint);

        // The engine re-reads the file named in the patch and reconnects only if it changed.
        var applied = await _engine.ApplySettingsAsync(cancellationToken);
        return Ok(new { success = true, applied, status = BuildStatus() });
    }

    [HttpDelete("WireGuard")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> DeleteWireGuard(CancellationToken cancellationToken)
    {
        await Torr2JellyApiController.SettingsLock.WaitAsync(cancellationToken);
        try
        {
            // The VPN setting is left as it is: while it is on, the engine has no tunnel and so no swarm traffic at
            // all (fail-closed). A direct connection needs the admin to switch the VPN off explicitly.
            if (System.IO.File.Exists(_paths.WireGuardFile))
            {
                System.IO.File.Delete(_paths.WireGuardFile);
            }
        }
        finally
        {
            Torr2JellyApiController.SettingsLock.Release();
        }

        _logger.LogInformation("The WireGuard configuration of the embedded engine was removed");
        var applied = await _engine.ApplySettingsAsync(cancellationToken);
        return Ok(new { success = true, applied, status = BuildStatus() });
    }

    [HttpPost("Restart")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public ActionResult Restart([FromQuery] bool force = false)
    {
        _engine.RequestRestart(force);
        return Accepted(BuildStatus());
    }

    [HttpGet("Mode/Preview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<EngineModeReport>> PreviewMode([FromQuery] string mode, CancellationToken cancellationToken)
    {
        return Ok(await _modes.PreviewAsync(mode, cancellationToken));
    }

    /// <summary>The explicit switch between the external TorrServer and the embedded engine.</summary>
    [HttpPost("Mode")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<EngineModeSwitchStatus> SwitchMode([FromBody] EngineModeRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Mode))
        {
            return BadRequest(new { error = "Name the backend: External or Embedded." });
        }

        // Runs in the background (a library scan can outlast a reverse proxy's timeout); the page polls the status.
        if (!_modes.StartSwitch(request.Mode, request.AllowMissing))
        {
            return Conflict(_modes.GetSwitchStatus());
        }

        return Accepted(_modes.GetSwitchStatus());
    }

    [HttpPost("StreamBase/Rewrite")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> RewriteStreamBase(CancellationToken cancellationToken)
    {
        var pass = await _modes.RunPendingPassAsync(CancellationToken.None);
        return Ok(new { rewritten = pass?.Rewritten ?? 0, remaining = pass?.Remaining ?? 0, streamBase = _modes.GetStreamBaseStatus() });
    }

    [HttpGet("Import/Preview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<EngineImportPreviewDto>> ImportPreview(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var torrserver = await _api.ListAsync(EngineEndpoints.ExternalApiBase(config), cancellationToken);
        var engineHashes = _engine.IsAvailable ? await _api.ListHashesAsync(EngineApiClient.BaseUrl(Settings()), cancellationToken) : null;

        var dto = new EngineImportPreviewDto
        {
            TorrServerReachable = torrserver != null,
            EngineReachable = engineHashes != null,
            TorrServerTorrents = torrserver?.Count ?? 0
        };

        if (torrserver != null)
        {
            dto.AlreadyInEngine = engineHashes == null ? 0 : torrserver.Count(t => engineHashes.Contains(Engine.TorrentHash.Normalize(t.Hash)));
            dto.ToImport = dto.TorrServerTorrents - dto.AlreadyInEngine;
            foreach (var group in torrserver.GroupBy(t => string.IsNullOrWhiteSpace(t.Category) ? "(none)" : t.Category!.Trim()))
            {
                dto.Categories[group.Key] = group.Count();
            }
        }

        return Ok(dto);
    }

    /// <summary>Imports TorrServer's torrents (with their .torrent metadata and trackers) from a copy of its config.db.</summary>
    [HttpPost("Import/TorrServer")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> ImportFromPath([FromBody] EngineImportPathRequest request, CancellationToken cancellationToken)
    {
        var path = request?.Path?.Trim() ?? string.Empty;
        if (!Path.IsPathRooted(path) || path.Split('/', '\\').Any(s => s == ".."))
        {
            return BadRequest(new { error = "Give the absolute path of a copy of TorrServer's config.db." });
        }

        if (!System.IO.File.Exists(path))
        {
            return BadRequest(new { error = "No file at that path (as seen by the Jellyfin server)." });
        }

        if (!_engine.IsAvailable)
        {
            return Conflict(new { error = "The embedded engine is not running." });
        }

        return await RunImportAsync(() => _api.ImportTorrServerFromPathAsync(EngineApiClient.BaseUrl(Settings()), path, CancellationToken.None));
    }

    [HttpPost("Import/TorrServer/Upload")]
    [RequestSizeLimit(MaxDbUpload)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxDbUpload)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> ImportUpload(IFormFile db, CancellationToken cancellationToken)
    {
        if (db == null || db.Length == 0)
        {
            return BadRequest(new { error = "Choose a copy of TorrServer's config.db." });
        }

        if (!_engine.IsAvailable)
        {
            return Conflict(new { error = "The embedded engine is not running." });
        }

        return await RunImportAsync(async () =>
        {
            await using var stream = db.OpenReadStream();
            return await _api.ImportTorrServerUploadAsync(EngineApiClient.BaseUrl(Settings()), stream, CancellationToken.None);
        });
    }

    private async Task<ActionResult> RunImportAsync(Func<Task<JsonObject>> import)
    {
        try
        {
            var result = await import();
            _logger.LogInformation("Imported torrents from TorrServer into the embedded engine: {Result}", result.ToJsonString());
            return Ok(result);
        }
        catch (EngineApiException ex)
        {
            return StatusCode(PassThroughStatus(ex), new { error = ex.Message });
        }
    }

    // The engine's own verdict on a request (a bad path, an import already running) reaches the page as it is;
    // anything else is the engine failing: 502.
    private static int PassThroughStatus(EngineApiException ex) =>
        ex.Status is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict
            ? (int)ex.Status.Value
            : StatusCodes.Status502BadGateway;

    /// <summary>Copies TorrServer's cached pieces into the engine, each checked against its hash. Optional.</summary>
    [HttpPost("Import/Cache")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<ActionResult> ImportCache([FromBody] EngineCacheImportRequest request, CancellationToken cancellationToken)
    {
        var path = request?.Path?.Trim() ?? string.Empty;
        if (!Path.IsPathRooted(path) || path.Split('/', '\\').Any(s => s == "..") || !Directory.Exists(path))
        {
            return BadRequest(new { error = "Give the absolute path of TorrServer's cache folder (as seen by the Jellyfin server)." });
        }

        if (!_engine.IsAvailable)
        {
            return Conflict(new { error = "The embedded engine is not running." });
        }

        try
        {
            var result = await _api.ImportCacheAsync(EngineApiClient.BaseUrl(Settings()), path, null, cancellationToken);
            if (result == null)
            {
                return StatusCode(StatusCodes.Status501NotImplemented, new { error = "This engine version cannot import TorrServer's cache yet." });
            }

            return Accepted(result);
        }
        catch (EngineApiException ex)
        {
            return StatusCode(PassThroughStatus(ex), new { error = ex.Message });
        }
    }

    /// <summary>
    /// A suggestion for the private tracker hosts: the registered domains of the trackers of the engine's private
    /// torrents. Nothing is saved; the admin checks the list and saves the settings.
    /// </summary>
    [HttpGet("PrivateTrackerHosts")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<ActionResult> SuggestPrivateTrackerHosts(CancellationToken cancellationToken)
    {
        if (!_engine.IsAvailable)
        {
            return Conflict(new { error = "The embedded engine is not running." });
        }

        try
        {
            var result = await _api.GetPrivateTrackerHostsAsync(EngineApiClient.BaseUrl(Settings()), cancellationToken);
            return result == null
                ? StatusCode(StatusCodes.Status501NotImplemented, new { error = "This engine version cannot list the trackers of its private torrents yet." })
                : Ok(result);
        }
        catch (EngineApiException ex)
        {
            return StatusCode(PassThroughStatus(ex), new { error = ex.Message });
        }
    }

    [HttpGet("Import/Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> ImportStatus(CancellationToken cancellationToken)
    {
        if (!_engine.IsAvailable)
        {
            return Ok(new { available = false });
        }

        var status = await _api.GetImportStatusAsync(EngineApiClient.BaseUrl(Settings()), cancellationToken);
        return Ok(status == null ? new JsonObject { ["available"] = false } : new JsonObject { ["available"] = true, ["status"] = status });
    }
}
