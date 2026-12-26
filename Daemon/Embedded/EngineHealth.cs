using System;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// What the admin page shows of <c>GET /t2j/health</c>. Read leniently: a missing or mistyped field is left at its
/// default instead of failing the whole status.
/// </summary>
public sealed class EngineHealth
{
    /// <summary><c>ok</c>, <c>degraded</c> or <c>starting</c>.</summary>
    public string Status { get; set; } = string.Empty;

    public string? StatusReason { get; set; }

    public string Version { get; set; } = string.Empty;

    public int Api { get; set; }

    public int Pid { get; set; }

    public string InstanceId { get; set; } = string.Empty;

    public long UptimeSeconds { get; set; }

    /// <summary>The folders the engine runs with (not shown on the page; a picked-up engine is compared by them).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DataDir { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? CacheDir { get; set; }

    public int Streams { get; set; }

    public int TorrentsStored { get; set; }

    public int TorrentsLoaded { get; set; }

    public int TorrentsSeeding { get; set; }

    public long CacheUsedBytes { get; set; }

    public long CacheBudgetBytes { get; set; }

    public long DiskFreeBytes { get; set; }

    /// <summary><c>direct</c> or <c>tunnel</c>.</summary>
    public string NetworkMode { get; set; } = string.Empty;

    public int PeerPort { get; set; }

    /// <summary><c>config</c>, <c>settings</c>, <c>natpmp</c> or <c>port-file</c>.</summary>
    public string? PortSource { get; set; }

    /// <summary><c>up</c>, <c>connecting</c> or <c>down</c>; null without a tunnel.</summary>
    public string? TunnelState { get; set; }

    public int TunnelForwardedPort { get; set; }

    public string? TunnelPublicIp { get; set; }

    public string? TunnelLastHandshake { get; set; }

    public string? TunnelError { get; set; }

    public bool IsHealthy => Status is "ok" or "degraded";

    public static EngineHealth? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        if (root == null)
        {
            return null;
        }

        var torrents = root["torrents"] as JsonObject;
        var cache = root["cache"] as JsonObject;
        var network = root["network"] as JsonObject;
        var tunnel = network?["tunnel"] as JsonObject;

        return new EngineHealth
        {
            Status = Str(root["status"]) ?? string.Empty,
            StatusReason = Str(root["status_reason"]),
            Version = Str(root["version"]) ?? string.Empty,
            Api = (int)Num(root["api"]),
            Pid = (int)Num(root["pid"]),
            InstanceId = Str(root["instance_id"]) ?? string.Empty,
            UptimeSeconds = Num(root["uptime_s"]),
            DataDir = Str(root["data_dir"]),
            CacheDir = Str(root["cache_dir"]),
            Streams = (int)Num(root["streams"]),
            TorrentsStored = (int)Num(torrents?["stored"]),
            TorrentsLoaded = (int)Num(torrents?["loaded"]),
            TorrentsSeeding = (int)Num(torrents?["seeding"]),
            CacheUsedBytes = Num(cache?["used"]),
            CacheBudgetBytes = Num(cache?["budget"]),
            DiskFreeBytes = Num(cache?["disk_free"]),
            NetworkMode = Str(network?["mode"]) ?? string.Empty,
            PeerPort = (int)Num(network?["peer_port"]),
            PortSource = Str(network?["port_source"]),
            TunnelState = Str(tunnel?["state"]),
            TunnelForwardedPort = (int)Num(tunnel?["forwarded_port"]),
            TunnelPublicIp = Str(tunnel?["public_ip"]),
            TunnelLastHandshake = Str(tunnel?["last_handshake"]),
            TunnelError = Clip(Str(tunnel?["error"]))
        };
    }

    private static string? Str(JsonNode? node)
    {
        try
        {
            return node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static long Num(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return 0;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            return (long)d;
        }

        return 0;
    }

    private static string? Clip(string? text) =>
        text == null ? null : text.Length > 300 ? text[..300] : text;
}

/// <summary><c>{data-dir}/engine.json</c>, written by a running engine as soon as its API listens.</summary>
public sealed class EngineStateFile
{
    public int Pid { get; set; }

    public string Listen { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public int Api { get; set; }

    public string InstanceId { get; set; } = string.Empty;

    public static EngineStateFile? Read(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path))
            {
                return null;
            }

            var root = JsonNode.Parse(System.IO.File.ReadAllText(path)) as JsonObject;
            if (root == null)
            {
                return null;
            }

            return new EngineStateFile
            {
                Pid = root["pid"] is JsonValue p && p.TryGetValue<int>(out var pid) ? pid : 0,
                Listen = root["listen"] is JsonValue l && l.TryGetValue<string>(out var listen) ? listen : string.Empty,
                Version = root["version"] is JsonValue v && v.TryGetValue<string>(out var version) ? version : string.Empty,
                Api = root["api"] is JsonValue a && a.TryGetValue<int>(out var api) ? api : 0,
                InstanceId = root["instance_id"] is JsonValue i && i.TryGetValue<string>(out var id) ? id : string.Empty
            };
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
