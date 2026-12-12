using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Tasks;

/// <summary>Adds the episodes of the library's series as they air (see <see cref="NewEpisodesService"/>).</summary>
public class NewEpisodesScheduledTask : IScheduledTask
{
    private const int MinIntervalMinutes = 15;

    private readonly ILogger<NewEpisodesScheduledTask> _logger;
    private readonly NewEpisodesService _service;

    public NewEpisodesScheduledTask(ILogger<NewEpisodesScheduledTask> logger, NewEpisodesService service)
    {
        _logger = logger;
        _service = service;
    }

    public string Name => "Torr2Jelly New Episodes";

    public string Key => "Torr2JellyNewEpisodesTask";

    public string Description => "Adds newly aired episodes of the library's series from the trackers";

    public string Category => "Library";

    /// <summary>Default trigger: every <c>AutoEpisodesIntervalMinutes</c> (at least 15), see <see cref="TorrSyncScheduledTask"/>.</summary>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var trigger = new TaskTriggerInfo
        {
            IntervalTicks = TimeSpan.FromMinutes(Math.Max(MinIntervalMinutes, config.AutoEpisodesIntervalMinutes)).Ticks
        };

        if (!TorrSyncScheduledTask.TrySetTriggerType(trigger, "IntervalTrigger"))
        {
            _logger.LogWarning("Could not set the interval trigger type; the new-episode task has no default schedule");
            return Array.Empty<TaskTriggerInfo>();
        }

        return new[] { trigger };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.AutoEpisodesEnabled)
        {
            _logger.LogInformation("Torr2Jelly new-episode check is disabled. Skipping task.");
            return;
        }

        progress?.Report(0);
        try
        {
            var report = await _service.RunAsync(force: false, onlyItem: null, cancellationToken, progress);
            _logger.LogInformation(
                "Torr2Jelly new-episode check: {Checked} series checked, {Searched} searched, {Added} episode(s) added",
                report.Checked, report.Searched, report.Added);
        }
        finally
        {
            progress?.Report(100);
        }
    }
}
