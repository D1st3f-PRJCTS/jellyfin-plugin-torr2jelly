using System;
using System.Collections.Generic;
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

/// <summary>
/// Probe results by torrent file (<c>hash:index</c>), kept in <c>{DataPath}/torr2jelly/media-probe.json</c>.
/// A result outlives the library item it was made for: when a .strm is rewritten, moved or its item recreated, the
/// stream details come from here instead of waking the torrent again. A missing or corrupt file is treated as empty.
/// </summary>
public sealed class MediaProbeCache
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly ILogger _logger;
    private Dictionary<string, MediaProbeResult>? _entries;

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

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return Load().Count;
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
            return Load().TryGetValue(Key(hash, fileIndex), out var result) ? result : null;
        }
    }

    public void Set(string hash, int fileIndex, MediaProbeResult result)
    {
        if (!TorrentHash.IsValid(TorrentHash.Normalize(hash)) || fileIndex < 0 || !result.IsUseful)
        {
            return;
        }

        lock (_gate)
        {
            Load()[Key(hash, fileIndex)] = result;
            Save();
        }
    }

    private Dictionary<string, MediaProbeResult> Load()
    {
        if (_entries != null)
        {
            return _entries;
        }

        try
        {
            if (File.Exists(_filePath))
            {
                _entries = JsonSerializer.Deserialize<Dictionary<string, MediaProbeResult>>(File.ReadAllText(_filePath), JsonOptions);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read the media probe cache {Path}; starting with an empty one", _filePath);
        }

        _entries ??= new Dictionary<string, MediaProbeResult>(StringComparer.OrdinalIgnoreCase);
        if (_entries.Comparer != StringComparer.OrdinalIgnoreCase)
        {
            _entries = new Dictionary<string, MediaProbeResult>(_entries, StringComparer.OrdinalIgnoreCase);
        }

        return _entries;
    }

    private void Save()
    {
        var tmp = _filePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries, JsonOptions));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save the media probe cache {Path}", _filePath);
        }
    }
}
