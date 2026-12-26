using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Common.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>The admin status tab: TorrServer, storage, the last runs and the automatic jobs' backlog. Administrators only.</summary>
[ApiController]
[Route("Plugins/Torr2Jelly")]
[Authorize(Policy = ApiPolicies.RequiresElevation)]
public sealed class StatusController : ControllerBase
{
    private static readonly TimeSpan TorrServerTimeout = TimeSpan.FromSeconds(3);

    private readonly TorrServerDaemonManager _daemon;
    private readonly TorrClientService _torr;
    private readonly NewEpisodesService _episodes;
    private readonly PlaceholderMoviesService _movies;
    private readonly RequestStore _requests;
    private readonly RunJournal _journal;
    private readonly StorageProbe _storage;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<StatusController> _logger;

    public StatusController(
        TorrServerDaemonManager daemon,
        TorrClientService torr,
        NewEpisodesService episodes,
        PlaceholderMoviesService movies,
        RequestStore requests,
        RunJournal journal,
        StorageProbe storage,
        IApplicationPaths paths,
        ILogger<StatusController> logger)
    {
        _daemon = daemon;
        _torr = torr;
        _episodes = episodes;
        _movies = movies;
        _requests = requests;
        _journal = journal;
        _storage = storage;
        _paths = paths;
        _logger = logger;
    }

    [HttpGet("Overview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<StatusOverviewDto>> Overview(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        int? active = null;
        if (_daemon.IsRunning)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TorrServerTimeout);
                active = (await _torr.ListTorrentsAsync(cts.Token))?.Count;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // TorrServer is slow: the count stays unknown, the page still loads
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "The torrent list could not be read for the status tab");
            }
        }

        var requests = _requests.All();
        var overview = new StatusOverviewDto
        {
            TorrServer = new TorrServerHealthDto
            {
                Online = _daemon.IsRunning,
                Version = _daemon.DaemonVersion,
                Message = _daemon.StatusMessage,
                ActiveTorrents = active
            },
            Storage = _storage.Describe(StoragePaths(config)),
            Cache = _storage.Cache(config),
            Runs = _journal.Recent(30),
            Running = EpisodesController.IsRunning,
            Series = _episodes.Status().GroupBy(s => string.IsNullOrEmpty(s.State) ? "unknown" : s.State).ToDictionary(g => g.Key, g => g.Count()),
            Movies = _movies.Status().GroupBy(m => string.IsNullOrEmpty(m.State) ? "unknown" : m.State).ToDictionary(g => g.Key, g => g.Count()),
            RequestsPending = requests.Count(r => r.Status == RequestStatus.Pending),
            RequestsOpen = requests.Count(r => r.Status == RequestStatus.Approved && r.ReadyUtc == null),
            AutoSyncTorrents = config.AutoSyncTorrents,
            AutoEpisodesEnabled = config.AutoEpisodesEnabled,
            AutoEpisodesFillPlaceholders = config.AutoEpisodesFillPlaceholders,
            AutoMoviesFillPlaceholders = config.AutoMoviesFillPlaceholders,
            FreeleechOnly = config.FreeleechOnly
        };

        return Ok(overview);
    }

    private IEnumerable<(string Use, string? Path)> StoragePaths(PluginConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(config.DiskCachePath))
        {
            yield return ("cache", config.DiskCachePath.Trim());
        }

        var root = string.IsNullOrWhiteSpace(config.MediaRootPath) ? null : config.MediaRootPath.Trim();
        foreach (var category in config.Categories ?? new List<CategoryMapping>())
        {
            var folder = (category?.Folder ?? string.Empty).Trim();
            if (folder.Length == 0)
            {
                continue;
            }

            yield return ("media", Path.IsPathRooted(folder) ? folder : root == null ? null : Path.Combine(root, folder));
        }

        yield return ("media", root);
        yield return ("data", _paths.DataPath);
    }
}
