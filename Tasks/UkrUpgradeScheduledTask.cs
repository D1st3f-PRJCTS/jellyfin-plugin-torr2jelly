using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Tasks;

/// <summary>Gives movies and episodes without Ukrainian audio a Ukrainian version once one appears (see <see cref="UkrUpgradeService"/>).</summary>
public class UkrUpgradeScheduledTask : IScheduledTask
{
    private readonly ILogger<UkrUpgradeScheduledTask> _logger;
    private readonly UkrUpgradeService _service;

    public UkrUpgradeScheduledTask(ILogger<UkrUpgradeScheduledTask> logger, UkrUpgradeService service)
    {
        _logger = logger;
        _service = service;
    }

    public string Name => "Torr2Jelly Ukrainian Audio";

    public string Key => "Torr2JellyUkrUpgradeTask";

    public string Description => "Adds a version with Ukrainian audio to movies and episodes that have none, once a release appears";

    public string Category => "Library";

    /// <summary>Default trigger: every 12 hours (each item is searched at most daily, weekly after two weeks).</summary>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        var trigger = new TaskTriggerInfo { IntervalTicks = TimeSpan.FromHours(12).Ticks };
        if (!TorrSyncScheduledTask.TrySetTriggerType(trigger, "IntervalTrigger"))
        {
            _logger.LogWarning("Could not set the interval trigger type; the Ukrainian-audio task has no default schedule");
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
            if (!config.UkrUpgradeEnabled)
            {
                _logger.LogInformation("Torr2Jelly Ukrainian-audio check is disabled.");
                return;
            }

            var report = await _service.RunAsync(force: false, cancellationToken, progress);
            _logger.LogInformation(
                "Torr2Jelly Ukrainian audio: {Waiting} waiting, {Searched} searched, {Added} version(s) added",
                report.Waiting, report.Searched, report.Added);
        }
        finally
        {
            progress?.Report(100);
        }
    }
}
