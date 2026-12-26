using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Tasks;

/// <summary>Notices torrents whose tracker replaced or dropped their release, and replaces them (see <see cref="StaleReleaseService"/>).</summary>
public class StaleReleaseScheduledTask : IScheduledTask
{
    private readonly ILogger<StaleReleaseScheduledTask> _logger;
    private readonly StaleReleaseService _service;

    public StaleReleaseScheduledTask(ILogger<StaleReleaseScheduledTask> logger, StaleReleaseService service)
    {
        _logger = logger;
        _service = service;
    }

    public string Name => "Torr2Jelly Stale Releases";

    public string Key => "Torr2JellyStaleReleaseTask";

    public string Description => "Finds torrents the tracker replaced with a new release (or removed) and replaces them";

    public string Category => "Library";

    /// <summary>Default trigger: every 6 hours (each torrent is looked at about daily; a run does a limited number of searches).</summary>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        var trigger = new TaskTriggerInfo { IntervalTicks = TimeSpan.FromHours(6).Ticks };
        if (!TorrSyncScheduledTask.TrySetTriggerType(trigger, "IntervalTrigger"))
        {
            _logger.LogWarning("Could not set the interval trigger type; the stale-release task has no default schedule");
            return Array.Empty<TaskTriggerInfo>();
        }

        return new[] { trigger };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        progress?.Report(0);
        try
        {
            if (!config.StaleCheckEnabled)
            {
                _logger.LogInformation("Torr2Jelly stale-release check is disabled.");
                return;
            }

            var report = await _service.RunAsync(force: false, cancellationToken, progress);
            _logger.LogInformation(
                "Torr2Jelly stale releases: {Torrents} torrents, {Searched} searched, {Probed} probed, {Stale} stale, {Replaced} replaced, {Versions} version(s) added",
                report.Torrents, report.Searched, report.Probed, report.Stale, report.Replaced, report.VersionsAdded);
        }
        finally
        {
            progress?.Report(100);
        }
    }
}
