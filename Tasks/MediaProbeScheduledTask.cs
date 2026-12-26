using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Tasks;

/// <summary>
/// Fills in duration and tracks of library items added before the plugin probed new files (see
/// <see cref="MediaProbeService"/>), a bounded number per run because every probe of a closed torrent wakes it.
/// </summary>
public class MediaProbeScheduledTask : IScheduledTask
{
    private readonly ILogger<MediaProbeScheduledTask> _logger;
    private readonly MediaProbeService _probe;

    public MediaProbeScheduledTask(ILogger<MediaProbeScheduledTask> logger, MediaProbeService probe)
    {
        _logger = logger;
        _probe = probe;
    }

    public string Name => "Torr2Jelly Stream Details Backfill";

    public string Key => "Torr2JellyMediaProbeTask";

    public string Description => "Reads duration, video, audio and subtitle tracks of existing .strm items that were never played; wakes a limited number of torrents per run";

    public string Category => "Library";

    /// <summary>Default trigger: daily at 04:00 server time.</summary>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        var trigger = new TaskTriggerInfo { TimeOfDayTicks = TimeSpan.FromHours(4).Ticks };
        if (!TorrSyncScheduledTask.TrySetTriggerType(trigger, "DailyTrigger"))
        {
            _logger.LogWarning("Could not set the daily trigger type; the stream details backfill has no default schedule");
            return Array.Empty<TaskTriggerInfo>();
        }

        return new[] { trigger };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var maxTorrents = Math.Clamp(config.ProbeBackfillMaxTorrents, 0, 50);
        var maxFiles = Math.Clamp(config.ProbeBackfillMaxFiles, 0, 500);
        var report = await _probe.RunBackfillAsync(maxTorrents, maxFiles, progress, cancellationToken);
        _logger.LogInformation(
            "Torr2Jelly stream details: {Files} files, {Probed} probed ({Woken} torrents woken), {Failed} failed, {Known} taken from playback, {Nfo} NFOs updated, {Remaining} left for later runs",
            report.Files, report.Probed, report.TorrentsWoken, report.Failed, report.FromLibrary, report.NfoUpdated, report.Remaining);
    }
}
