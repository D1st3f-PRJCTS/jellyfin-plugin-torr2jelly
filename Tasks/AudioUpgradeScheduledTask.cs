using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Tasks;

/// <summary>Gives movies and episodes without the preferred audio language a version in it once one appears (see <see cref="AudioUpgradeService"/>).</summary>
public class AudioUpgradeScheduledTask : IScheduledTask
{
    private readonly ILogger<AudioUpgradeScheduledTask> _logger;
    private readonly AudioUpgradeService _service;

    public AudioUpgradeScheduledTask(ILogger<AudioUpgradeScheduledTask> logger, AudioUpgradeService service)
    {
        _logger = logger;
        _service = service;
    }

    public string Name => "Torr2Jelly Preferred Audio Language";

    // The key of releases up to 1.10: Jellyfin keeps the task's schedule under it.
    public string Key => "Torr2JellyUkrUpgradeTask";

    public string Description => "Adds a version in the preferred audio language to movies and episodes that lack it, once a release appears (only while a language is set)";

    public string Category => "Library";

    /// <summary>Default trigger: every 12 hours (each item is searched at most daily, weekly after two weeks).</summary>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        var trigger = new TaskTriggerInfo { IntervalTicks = TimeSpan.FromHours(12).Ticks };
        if (!TorrSyncScheduledTask.TrySetTriggerType(trigger, "IntervalTrigger"))
        {
            _logger.LogWarning("Could not set the interval trigger type; the preferred-audio task has no default schedule");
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
            if (!config.AudioUpgradeEnabled || Search.AudioLanguages.Normalize(config.PreferredAudioLanguage).Length == 0)
            {
                _logger.LogInformation("Torr2Jelly preferred-audio check is disabled (switched off, or no audio language is preferred).");
                return;
            }

            var report = await _service.RunAsync(force: false, cancellationToken, progress);
            _logger.LogInformation(
                "Torr2Jelly preferred audio: {Waiting} waiting, {Searched} searched, {Added} version(s) added",
                report.Waiting, report.Searched, report.Added);
        }
        finally
        {
            progress?.Report(100);
        }
    }
}
