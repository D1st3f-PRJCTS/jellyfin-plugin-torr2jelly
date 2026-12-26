using System.Diagnostics;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Free space of the file systems the plugin uses and the size of TorrServer's cache folder. The folder size is
/// measured in the background, at most every ten minutes and within a time budget, so the status tab never waits on
/// a walk of a large cache.
/// </summary>
public sealed class StorageProbe
{
    private static readonly TimeSpan MeasureEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WalkBudget = TimeSpan.FromSeconds(5);

    // A dead network mount can block statvfs indefinitely: a path that does not answer in time is left out.
    private static readonly TimeSpan DriveTimeout = TimeSpan.FromSeconds(2);

    private readonly ILogger<StorageProbe> _logger;
    private readonly object _lock = new();

    // The probe of each path that has not answered yet: a dead mount keeps at most one blocked thread, not one per call.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<DriveSample?>> _probes = new(StringComparer.Ordinal);

    private sealed record DriveSample(long TotalSize, long AvailableFreeSpace, string Root);
    private string? _measuredPath;
    private long? _usedBytes;
    private DateTime? _measuredUtc;
    private bool _measuring;

    public StorageProbe(ILogger<StorageProbe> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// One entry per file system. Paths on the same device (bind mounts of one disk into the container included) are
    /// one entry; the device comes from <c>/proc/self/mountinfo</c>, else from the total size.
    /// </summary>
    public List<StorageInfoDto> Describe(IEnumerable<(string Use, string? Path)> paths)
    {
        var mounts = ReadMounts();
        var list = new List<(StorageInfoDto Info, string Device)>();
        foreach (var (use, path) in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                if (_probes.TryGetValue(path, out var stuck) && !stuck.IsCompleted)
                {
                    continue; // still waiting for the path from an earlier call
                }

                var probe = Task.Run(() =>
                {
                    if (!Directory.Exists(path))
                    {
                        return (DriveSample?)null;
                    }

                    var info = new DriveInfo(path);
                    return new DriveSample(info.TotalSize, info.AvailableFreeSpace, info.RootDirectory.FullName);
                });
                _probes[path] = probe;
                if (!probe.Wait(DriveTimeout) || probe.Result == null)
                {
                    continue;
                }

                var total = probe.Result.TotalSize;
                var free = probe.Result.AvailableFreeSpace;

                // Linux: the device of the mount (bind mounts of one disk are one entry). Windows: the drive root.
                var device = DeviceOf(mounts, Path.GetFullPath(path))
                    ?? (OperatingSystem.IsWindows() ? "root:" + probe.Result.Root.ToUpperInvariant() : "size:" + total.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var same = list.FirstOrDefault(e => e.Device == device);
                if (same.Info != null)
                {
                    if (!same.Info.Uses.Contains(use))
                    {
                        same.Info.Uses.Add(use);
                    }

                    continue;
                }

                list.Add((new StorageInfoDto { Uses = new List<string> { use }, Path = path, TotalBytes = total, FreeBytes = free }, device));
            }
            catch (AggregateException ex)
            {
                _logger.LogDebug(ex.InnerException ?? ex, "Free space of {Path} could not be read", path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _logger.LogDebug(ex, "Free space of {Path} could not be read", path);
            }
        }

        return list.Select(e => e.Info).ToList();
    }

    // (mount point, "major:minor") of every mount; empty where /proc is not there (Windows, macOS).
    private static List<(string MountPoint, string Device)> ReadMounts()
    {
        var mounts = new List<(string, string)>();
        try
        {
            const string MountInfo = "/proc/self/mountinfo";
            if (!File.Exists(MountInfo))
            {
                return mounts;
            }

            foreach (var line in File.ReadLines(MountInfo))
            {
                // "36 35 98:0 /mnt1 /mnt/parent rw,noatime master:1 - ext3 /dev/root rw": device 3rd, mount point 5th.
                var fields = line.Split(' ');
                if (fields.Length > 4 && fields[2].Contains(':', StringComparison.Ordinal))
                {
                    mounts.Add((Unescape(fields[4]), fields[2]));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            mounts.Clear();
        }

        return mounts;
    }

    // mountinfo writes space, tab, newline and backslash in mount points as octal escapes (\040, \011, \012, \134).
    internal static string Unescape(string field) => field
        .Replace("\\040", " ", StringComparison.Ordinal)
        .Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\012", "\n", StringComparison.Ordinal)
        .Replace("\\134", "\\", StringComparison.Ordinal);

    private static string? DeviceOf(List<(string MountPoint, string Device)> mounts, string path)
    {
        string? best = null;
        var bestLength = -1;
        foreach (var (mountPoint, device) in mounts)
        {
            var root = mountPoint.TrimEnd('/');
            if ((path == mountPoint || path == root || path.StartsWith(root + "/", StringComparison.Ordinal)) && root.Length > bestLength)
            {
                best = device;
                bestLength = root.Length;
            }
        }

        return best;
    }

    /// <summary>The cache folder's last measured size; starts a new measurement when it is due.</summary>
    public CacheInfoDto Cache(PluginConfiguration config)
    {
        var path = (config.DiskCachePath ?? string.Empty).Trim();
        var info = new CacheInfoDto { Path = path, BudgetMb = config.CacheSizeMb, UseDiskCache = config.UseDiskCache };
        if (path.Length == 0 || !Directory.Exists(path))
        {
            return info;
        }

        lock (_lock)
        {
            if (_measuredPath == path)
            {
                info.UsedBytes = _usedBytes;
                info.MeasuredUtc = _measuredUtc;
            }

            var due = _measuredPath != path || _measuredUtc == null || DateTime.UtcNow - _measuredUtc >= MeasureEvery;
            if (due && !_measuring)
            {
                _measuring = true;
                _ = Task.Run(() => Measure(path));
            }
        }

        return info;
    }

    private void Measure(string path)
    {
        long? total = 0;
        try
        {
            var watch = Stopwatch.StartNew();
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                total += file.Length;
                if (watch.Elapsed > WalkBudget)
                {
                    total = null; // too large to walk quickly: report it as unknown rather than a wrong number
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "The cache folder could not be measured");
            total = null;
        }
        finally
        {
            lock (_lock)
            {
                _measuredPath = path;
                _usedBytes = total;
                _measuredUtc = DateTime.UtcNow;
                _measuring = false;
            }
        }
    }
}
