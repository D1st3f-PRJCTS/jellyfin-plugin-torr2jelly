using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

namespace Jellyfin.Plugin.Torr2Jelly.Api.Dtos;

/// <summary>The engine settings as the admin page edits them (everything but the mode, which has its own action).</summary>
public class EngineSettingsDto
{
    public bool Enabled { get; set; }

    public int ApiPort { get; set; }

    public string DataDirectory { get; set; } = string.Empty;

    public string CacheDirectory { get; set; } = string.Empty;

    public int CacheBudgetGb { get; set; }

    public int MinFreeGb { get; set; }

    public int UploadLimitKbps { get; set; }

    public int DownloadLimitKbps { get; set; }

    public double SeedRatio { get; set; }

    public int SeedHours { get; set; }

    public int SeedLimitWhileStreamingKbps { get; set; }

    public int PeerPort { get; set; }

    public bool KeepRunningAcrossRestarts { get; set; }

    public string BinaryPath { get; set; } = string.Empty;

    public bool Dht { get; set; }

    /// <summary>Private tracker hosts, comma-separated; empty: no filter.</summary>
    public string PrivateTrackerHosts { get; set; } = string.Empty;

    public bool VpnEnabled { get; set; }

    public bool NatPmp { get; set; }

    public string NatPmpGateway { get; set; } = string.Empty;
}

/// <summary>Everything the engine section of the admin page shows. Never carries a secret.</summary>
public class EngineStatusDto
{
    /// <summary><c>External</c> or <c>Embedded</c>.</summary>
    public string Mode { get; set; } = string.Empty;

    public EngineSettingsDto Settings { get; set; } = new();

    public string State { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public int? Pid { get; set; }

    public bool Adopted { get; set; }

    public string? BinaryVersion { get; set; }

    public bool BinaryIsManual { get; set; }

    /// <summary>Engine version shipped with this plugin build; null for a development build.</summary>
    public string? BundledVersion { get; set; }

    public string? Platform { get; set; }

    public int? LastExitCode { get; set; }

    public int Restarts { get; set; }

    public DateTime? NextAttemptUtc { get; set; }

    public bool RestartPending { get; set; }

    public string BaseUrl { get; set; } = string.Empty;

    public EngineHealth? Health { get; set; }

    public DateTime? HealthCheckedUtc { get; set; }

    /// <summary>A WireGuard configuration is stored (its content is never returned).</summary>
    public bool HasWireGuardConfig { get; set; }

    /// <summary>The peer endpoint of the stored configuration (host:port), to tell configurations apart.</summary>
    public string? WireGuardEndpoint { get; set; }

    public string DataDirectoryEffective { get; set; } = string.Empty;

    public string CacheDirectoryEffective { get; set; } = string.Empty;

    public StreamBaseStatus StreamBase { get; set; } = new();

    /// <summary>Something the admin should fix (the embedded mode without playback routing); null when all is well.</summary>
    public string? Warning { get; set; }

    /// <summary>The last (or running) switch between the backends.</summary>
    public EngineModeSwitchStatus ModeSwitch { get; set; } = new();
}

public class EngineWireGuardRequest
{
    /// <summary>The whole WireGuard configuration ([Interface] and [Peer]).</summary>
    public string Config { get; set; } = string.Empty;
}

public class EngineModeRequest
{
    /// <summary><c>External</c> or <c>Embedded</c>.</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>Switch even though the target backend lacks some of the library's torrents.</summary>
    public bool AllowMissing { get; set; }
}

public class EngineImportPathRequest
{
    /// <summary>Absolute path of a copy of TorrServer's config.db (the live file is locked by TorrServer).</summary>
    public string Path { get; set; } = string.Empty;
}

public class EngineCacheImportRequest
{
    /// <summary>TorrServer's cache folder (its TorrentsSavePath), absolute.</summary>
    public string Path { get; set; } = string.Empty;
}

/// <summary>What importing from the external TorrServer would bring.</summary>
public class EngineImportPreviewDto
{
    public bool TorrServerReachable { get; set; }

    public bool EngineReachable { get; set; }

    public int TorrServerTorrents { get; set; }

    public int AlreadyInEngine { get; set; }

    public int ToImport { get; set; }

    /// <summary>Torrents per category in TorrServer.</summary>
    public Dictionary<string, int> Categories { get; set; } = new();
}
