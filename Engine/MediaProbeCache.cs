using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>What a probe of one file of a torrent found: duration and the video, audio and subtitle tracks.</summary>
public sealed class MediaProbeResult
{
    public long? DurationSeconds { get; set; }

    public string? Container { get; set; }

    public ProbeVideoTrack? Video { get; set; }

    public List<ProbeAudioTrack> Audio { get; set; } = new();

    public List<ProbeSubtitleTrack> Subtitles { get; set; } = new();

    public DateTime ProbedUtc { get; set; }

    /// <summary>True when the result says anything worth writing down (a duration or a video track).</summary>
    [JsonIgnore]
    public bool IsUseful => DurationSeconds is > 0 || Video != null;
}

public sealed class ProbeVideoTrack
{
    public string? Codec { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public string? AspectRatio { get; set; }

    public double? FrameRate { get; set; }

    public int? BitRate { get; set; }

    public bool Interlaced { get; set; }

    /// <summary>Kodi's hdrtype: <c>hdr10</c>, <c>hdr10plus</c>, <c>hlg</c>, <c>dolbyvision</c>; null for SDR or unknown.</summary>
    public string? Hdr { get; set; }

    public int? DvProfile { get; set; }
}

public sealed class ProbeAudioTrack
{
    public string? Codec { get; set; }

    public string? Language { get; set; }

    public string? Title { get; set; }

    public int? Channels { get; set; }

    public int? SampleRate { get; set; }

    public bool IsDefault { get; set; }

    public bool IsForced { get; set; }
}

public sealed class ProbeSubtitleTrack
{
    public string? Codec { get; set; }

    public string? Language { get; set; }

    public string? Title { get; set; }

    public bool IsDefault { get; set; }

    public bool IsForced { get; set; }
}

/// <summary>When a probe of one torrent file failed, and how many times in a row.</summary>
public sealed class ProbeFailure
{
    public DateTime LastUtc { get; set; }

    public int Count { get; set; }
}

/// <summary>On disk: the results and the failures, both by <c>hash:index</c>.</summary>
internal sealed class MediaProbeCacheFile
{
    public Dictionary<string, MediaProbeResult> Results { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ProbeFailure> Failures { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Probe results by torrent file (<c>hash:index</c>), kept in <c>{DataPath}/torr2jelly/media-probe.json</c>, plus the
/// files whose probe failed, so a dead torrent is not woken again every night (back-off of 1, 3, then 7 days).
/// A result outlives the library item it was made for: when a .strm is rewritten, moved or its item recreated, the
/// stream details come from here instead of waking the torrent again. A missing or corrupt file is treated as empty.
/// Changes stay in memory until <see cref="Flush"/>: a pass over many files writes the file once.
/// </summary>
public sealed class MediaProbeCache
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly TimeSpan[] FailureBackoff = { TimeSpan.FromDays(1), TimeSpan.FromDays(3), TimeSpan.FromDays(7) };

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly ILogger _logger;
    private MediaProbeCacheFile? _data;
    private bool _dirty;

    public MediaProbeCache(IApplicationPaths appPaths, ILogger<MediaProbeCache> logger)
        : this(appPaths.DataPath, logger)
    {
    }

    internal MediaProbeCache(string dataPath, ILogger logger)
    {
        _filePath = Path.Combine(dataPath, "torr2jelly", "media-probe.json");
        _logger = logger;
    }

    public static string Key(string hash, int fileIndex)
        => TorrentHash.Normalize(hash) + ":" + fileIndex.ToString(CultureInfo.InvariantCulture);

    /// <summary>How long a file is left alone after <paramref name="failures"/> failed probes in a row.</summary>
    public static TimeSpan BackoffFor(int failures)
        => failures <= 0 ? TimeSpan.Zero : FailureBackoff[Math.Min(failures, FailureBackoff.Length) - 1];

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return Load().Results.Count;
            }
        }
    }

    public MediaProbeResult? Get(string? hash, int fileIndex)
    {
        if (string.IsNullOrWhiteSpace(hash) || fileIndex < 0)
        {
            return null;
        }

        lock (_gate)
        {
            return Load().Results.TryGetValue(Key(hash, fileIndex), out var result) ? result : null;
        }
    }

    /// <summary>Stores a result (and forgets earlier failures of the file). Saved by the next <see cref="Flush"/>.</summary>
    public void Set(string hash, int fileIndex, MediaProbeResult result)
    {
        if (!TorrentHash.IsValid(TorrentHash.Normalize(hash)) || fileIndex < 0 || !result.IsUseful)
        {
            return;
        }

        lock (_gate)
        {
            var data = Load();
            var key = Key(hash, fileIndex);
            data.Results[key] = result;
            data.Failures.Remove(key);
            _dirty = true;
        }
    }

    /// <summary>Notes a failed probe of the file. Saved by the next <see cref="Flush"/>.</summary>
    public void RecordFailure(string hash, int fileIndex, DateTime nowUtc)
    {
        if (!TorrentHash.IsValid(TorrentHash.Normalize(hash)) || fileIndex < 0)
        {
            return;
        }

        lock (_gate)
        {
            var failures = Load().Failures;
            var key = Key(hash, fileIndex);
            var count = failures.TryGetValue(key, out var old) ? old.Count + 1 : 1;
            failures[key] = new ProbeFailure { LastUtc = nowUtc, Count = count };
            _dirty = true;
        }
    }

    /// <summary>True while the file is in its back-off after failed probes.</summary>
    public bool IsBackedOff(string hash, int fileIndex, DateTime nowUtc)
    {
        lock (_gate)
        {
            return Load().Failures.TryGetValue(Key(hash, fileIndex), out var failure)
                && nowUtc - failure.LastUtc < BackoffFor(failure.Count);
        }
    }

    /// <summary>Drops results and failures of torrents for which <paramref name="keepHash"/> is false. Returns how many.</summary>
    public int Prune(Func<string, bool> keepHash)
    {
        lock (_gate)
        {
            var data = Load();
            var removed = 0;
            foreach (var map in new IDictionary[] { data.Results, data.Failures })
            {
                var drop = map.Keys.Cast<string>().Where(k => !keepHash(k.Split(':')[0])).ToList();
                foreach (var key in drop)
                {
                    map.Remove(key);
                }

                removed += drop.Count;
            }

            _dirty |= removed > 0;
            return removed;
        }
    }

    /// <summary>Writes the changes since the last flush, if any.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty || _data == null)
            {
                return;
            }

            var tmp = _filePath + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                File.WriteAllText(tmp, JsonSerializer.Serialize(_data, JsonOptions));
                File.Move(tmp, _filePath, overwrite: true);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save the media probe cache {Path}", _filePath);
            }
        }
    }

    private MediaProbeCacheFile Load()
    {
        if (_data != null)
        {
            return _data;
        }

        try
        {
            if (File.Exists(_filePath))
            {
                _data = JsonSerializer.Deserialize<MediaProbeCacheFile>(File.ReadAllText(_filePath), JsonOptions);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read the media probe cache {Path}; starting with an empty one", _filePath);
        }

        _data ??= new MediaProbeCacheFile();
        _data.Results = new Dictionary<string, MediaProbeResult>(_data.Results ?? new(), StringComparer.OrdinalIgnoreCase);
        _data.Failures = new Dictionary<string, ProbeFailure>(_data.Failures ?? new(), StringComparer.OrdinalIgnoreCase);
        return _data;
    }
}
