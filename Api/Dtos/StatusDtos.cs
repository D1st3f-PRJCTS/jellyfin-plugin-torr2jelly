using Jellyfin.Plugin.Torr2Jelly.Engine;

namespace Jellyfin.Plugin.Torr2Jelly.Api.Dtos;

/// <summary>A configured category without its folder: what any user may know to pick a target.</summary>
public sealed class CategoryInfoDto
{
    public string Name { get; set; } = string.Empty;

    /// <summary>movie | show.</summary>
    public string Type { get; set; } = "movie";

    public bool IsDefault { get; set; }
}

/// <summary>The admin status tab: health, storage, the last runs and what the automatic jobs are waiting for.</summary>
public sealed class StatusOverviewDto
{
    public TorrServerHealthDto TorrServer { get; set; } = new();
    public List<StorageInfoDto> Storage { get; set; } = new();
    public CacheInfoDto Cache { get; set; } = new();
    public List<RunRecordDto> Runs { get; set; } = new();

    /// <summary>A manual "check now" is running.</summary>
    public bool Running { get; set; }

    /// <summary>Series by state (complete, missing, placeholder, duplicate, error, ...).</summary>
    public Dictionary<string, int> Series { get; set; } = new();

    /// <summary>Movie placeholders by state (waiting, added, error, ...).</summary>
    public Dictionary<string, int> Movies { get; set; } = new();

    public int RequestsPending { get; set; }
    public int RequestsOpen { get; set; }

    public bool AutoSyncTorrents { get; set; }
    public bool AutoEpisodesEnabled { get; set; }
    public bool AutoEpisodesFillPlaceholders { get; set; }
    public bool AutoMoviesFillPlaceholders { get; set; }
    public bool FreeleechOnly { get; set; }
}

public sealed class TorrServerHealthDto
{
    public bool Online { get; set; }
    public string? Version { get; set; }
    public string? Message { get; set; }

    /// <summary>Torrents TorrServer holds; null when its list could not be read.</summary>
    public int? ActiveTorrents { get; set; }

    /// <summary>Download speed of all torrents together (bytes per second); null when the list could not be read.</summary>
    public double? DownloadBytesPerSecond { get; set; }

    /// <summary>Upload speed of all torrents together (bytes per second); null when the list could not be read.</summary>
    public double? UploadBytesPerSecond { get; set; }
}

/// <summary>One file system the plugin writes to, with what is on it (cache, media, data).</summary>
public sealed class StorageInfoDto
{
    public List<string> Uses { get; set; } = new();
    public string Path { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
}

public sealed class CacheInfoDto
{
    /// <summary>The disk cache folder as configured (empty when TorrServer caches in memory or manages it itself).</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The configured cache size (MB).</summary>
    public int BudgetMb { get; set; }

    public bool UseDiskCache { get; set; }

    /// <summary>Bytes in the cache folder when Jellyfin can see it; null while unknown.</summary>
    public long? UsedBytes { get; set; }

    public DateTime? MeasuredUtc { get; set; }
}
