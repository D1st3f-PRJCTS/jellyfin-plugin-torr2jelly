using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;

/// <summary>
/// Watches for the failures worth a message: TorrServer unreachable for a while, little free disk space, and a
/// Torr2Jelly scheduled task that failed. Only transitions are reported (down, then back), never every check.
/// </summary>
public sealed class HealthMonitor : IHostedService, IDisposable
{
    internal static readonly TimeSpan DownFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DiskEvery = TimeSpan.FromMinutes(30);
    private static readonly Regex Query = new(@"\?\S*", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private const string TorrServerKey = "torrserver-down";

    private readonly Notifier _notifier;
    private readonly TorrServerDaemonManager _daemon;
    private readonly ITaskManager _tasks;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<HealthMonitor> _logger;
    private Timer? _timer;
    private DateTime? _downSince;
    private bool _downReported;
    private DateTime _lastDiskCheck = DateTime.MinValue;
    private int _busy;

    public HealthMonitor(Notifier notifier, TorrServerDaemonManager daemon, ITaskManager tasks, IApplicationPaths paths, ILogger<HealthMonitor> logger)
    {
        _notifier = notifier;
        _daemon = daemon;
        _tasks = tasks;
        _paths = paths;
        _logger = logger;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Whether TorrServer answers (tests replace it).</summary>
    internal Func<bool>? IsTorrServerUp { get; set; }

    /// <summary>Free bytes of the disk holding a path, or null when unknown (tests replace it).</summary>
    internal Func<string, long?>? FreeBytes { get; set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _tasks.TaskCompleted += OnTaskCompleted;
        // The daemon manager needs a moment after start to reach TorrServer for the first time.
        _timer = new Timer(_ => Check(), null, TimeSpan.FromMinutes(2), CheckEvery);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _tasks.TaskCompleted -= OnTaskCompleted;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    internal void Check()
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return;
        }

        try
        {
            CheckTorrServer();
            var now = Clock();
            if (now - _lastDiskCheck >= DiskEvery)
            {
                _lastDiskCheck = now;
                CheckDisk();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Health check failed");
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private void CheckTorrServer()
    {
        var now = Clock();
        var up = IsTorrServerUp?.Invoke() ?? _daemon.IsRunning;
        if (up)
        {
            if (_downReported)
            {
                var since = _downSince ?? now;
                _notifier.Forget(TorrServerKey);
                _notifier.Publish(NotificationKind.Recovery, $"✅ {BackendNames.UkTitle()} знову доступний (не відповідав {Minutes(now - since)}).");
            }

            _downSince = null;
            _downReported = false;
            return;
        }

        _downSince ??= now;
        if (!_downReported && now - _downSince.Value >= DownFor)
        {
            _downReported = true;
            _notifier.Publish(NotificationKind.Failure, $"⚠️ {BackendNames.UkTitle()} недоступний уже {Minutes(now - _downSince.Value)}: перегляд і додавання не працюють.", TorrServerKey);
        }
    }

    private void CheckDisk()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (config.NotifyLowDiskSpaceGb <= 0)
        {
            return;
        }

        var limit = config.NotifyLowDiskSpaceGb * 1024L * 1024 * 1024;
        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.MediaRootPath)) paths.Add(config.MediaRootPath);
        if (!string.IsNullOrWhiteSpace(config.DiskCachePath)) paths.Add(config.DiskCachePath);
        paths.Add(_paths.DataPath);
        foreach (var category in config.Categories ?? new List<CategoryMapping>())
        {
            if (category?.Folder is { Length: > 0 } folder && Path.IsPathRooted(folder)) paths.Add(folder);
        }

        // The same disk under several paths is reported once: by its size and free space.
        var low = new Dictionary<string, (string Path, long Free)>(StringComparer.Ordinal);
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            var free = FreeBytes != null ? FreeBytes(path) : Free(path);
            if (free != null && free < limit)
            {
                low.TryAdd(free.Value.ToString(CultureInfo.InvariantCulture), (path, free.Value));
            }
        }

        if (low.Count == 0)
        {
            _notifier.Forget("low-disk");
            return;
        }

        var lines = string.Join("\n", low.Values.Select(d => $"• {d.Path}: вільно {Gb(d.Free)}"));
        _notifier.Publish(NotificationKind.Failure, $"⚠️ Мало місця на диску (поріг {config.NotifyLowDiskSpaceGb} GB):\n{lines}", "low-disk");
    }

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs e)
    {
        try
        {
            var result = e.Result;
            if (result == null || result.Status != TaskCompletionStatus.Failed ||
                result.Key == null || !result.Key.StartsWith("Torr2Jelly", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // The message may carry a URL; its query string may carry a key.
            var error = string.IsNullOrWhiteSpace(result.ErrorMessage) ? null : Query.Replace(result.ErrorMessage, "?…");
            if (error != null && error.Length > 300) error = error[..300] + "…";
            _notifier.Publish(NotificationKind.Failure, $"⚠️ Задача «{result.Name}» завершилася з помилкою{(error == null ? "." : ": " + error)}", "task-failed:" + result.Key);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read a task result");
        }
    }

    private static long? Free(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return null;
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Gb(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    private static string Minutes(TimeSpan span) => span.TotalMinutes < 120
        ? $"{Math.Max(1, (int)span.TotalMinutes)} хв"
        : $"{(int)span.TotalHours} год";
}
