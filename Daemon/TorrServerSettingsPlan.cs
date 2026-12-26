using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon;

/// <summary>
/// What the plugin manages in TorrServer's <c>/settings</c>, and the comparison that decides whether a
/// <c>set</c> is needed at all. Pure functions, so the decision can be tested without a TorrServer.
/// </summary>
internal static class TorrServerSettingsPlan
{
    /// <summary>
    /// The managed TorrServer fields and the values the plugin wants for them, already normalised the way
    /// TorrServer's <c>SetBTSets</c> stores them (so a value it would change never looks like a difference).
    /// <c>TorrentsSavePath</c> is only managed when <see cref="PluginConfiguration.DiskCachePath"/> is set (an empty
    /// path is never pushed), and <c>PeersListenPort</c> only when a forwarded port was read. <c>UseDisk</c> is not
    /// managed when the path is not managed and TorrServer's own path (<paramref name="current"/>) is empty:
    /// TorrServer turns UseDisk off without a path.
    /// </summary>
    public static List<KeyValuePair<string, object>> Desired(PluginConfiguration config, int? targetPort, JsonObject? current = null)
    {
        var path = config.DiskCachePath?.Trim();
        var pathManaged = !string.IsNullOrEmpty(path);
        var serverPath = current?["TorrentsSavePath"] is JsonValue pv && pv.TryGetValue<string>(out var sp) ? sp : null;

        // SetBTSets: CacheSize 0 -> 64 MiB, TorrentDisconnectTimeout 0 -> 30 s, ReaderReadAHead 5..100, PreloadCache 0..100.
        var cacheBytes = (long)config.CacheSizeMb * 1024 * 1024;
        var desired = new List<KeyValuePair<string, object>>();
        if (pathManaged || current == null || !string.IsNullOrEmpty(serverPath))
        {
            desired.Add(new("UseDisk", config.UseDiskCache));
        }

        desired.AddRange(new KeyValuePair<string, object>[]
        {
            new("CacheSize", cacheBytes <= 0 ? 64L * 1024 * 1024 : cacheBytes),
            new("PreloadCache", (long)Math.Clamp(config.PreloadCachePercent, 0, 100)),
            new("ReaderReadAHead", (long)Math.Clamp(config.ReaderReadAHeadPercent, 5, 100)),
            new("TorrentDisconnectTimeout", config.TorrentDisconnectTimeout <= 0 ? 30L : config.TorrentDisconnectTimeout),
            new("RemoveCacheOnDrop", false),
            new("DisableDHT", config.DisableDht),
            new("DisablePEX", config.DisablePex),
            new("UploadRateLimit", (long)Math.Max(0, config.UploadRateLimitKbps))
        });

        if (pathManaged)
        {
            desired.Add(new("TorrentsSavePath", path!));
        }

        if (targetPort.HasValue)
        {
            desired.Add(new("PeersListenPort", (long)targetPort.Value));
        }

        return desired;
    }

    /// <summary>
    /// The desired fields TorrServer knows: a field missing from its <c>/settings get</c> answer (an older version
    /// without DisableDHT, DisablePEX or UploadRateLimit) is not supported there and is not managed;
    /// <paramref name="unsupported"/> names those fields.
    /// </summary>
    public static List<KeyValuePair<string, object>> SupportedBy(JsonObject current, IReadOnlyList<KeyValuePair<string, object>> desired,
        out List<string> unsupported)
    {
        unsupported = desired.Where(p => !current.ContainsKey(p.Key)).Select(p => p.Key).ToList();
        return desired.Where(p => current.ContainsKey(p.Key)).ToList();
    }

    /// <summary>The managed fields whose current TorrServer value differs from the desired one (a missing field differs).</summary>
    public static List<string> Mismatched(JsonObject current, IReadOnlyList<KeyValuePair<string, object>> desired)
    {
        var result = new List<string>();
        foreach (var (key, value) in desired)
        {
            if (!ValueEquals(current[key], value))
            {
                result.Add(key);
            }
        }

        return result;
    }

    public static string Fingerprint(IReadOnlyList<KeyValuePair<string, object>> desired)
        => string.Join("|", desired.Select(p => p.Key + "=" + Convert.ToString(p.Value, CultureInfo.InvariantCulture)));

    /// <summary>"Field: current -> desired" for the log; the cache path is a path, never a secret.</summary>
    public static string Describe(JsonObject current, IReadOnlyList<KeyValuePair<string, object>> desired, IEnumerable<string> keys)
    {
        var wanted = desired.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        return string.Join(", ", keys.Select(k =>
            k + ": " + (current[k]?.ToJsonString() ?? "missing") + " -> " +
            Convert.ToString(wanted[k], CultureInfo.InvariantCulture)));
    }

    public static JsonNode? ToNode(object value) => value switch
    {
        bool b => JsonValue.Create(b),
        long l => JsonValue.Create(l),
        int i => JsonValue.Create(i),
        string s => JsonValue.Create(s),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture))
    };

    internal static bool ValueEquals(JsonNode? current, object desired)
    {
        if (current is not JsonValue value)
        {
            return false;
        }

        try
        {
            switch (desired)
            {
                case bool b:
                    return value.TryGetValue<bool>(out var cb) && cb == b;
                case long l:
                    if (value.TryGetValue<long>(out var cl)) return cl == l;
                    if (value.TryGetValue<double>(out var cd)) return Math.Abs(cd - l) < 0.5;
                    if (value.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
                    {
                        return el.TryGetInt64(out var el64) ? el64 == l : Math.Abs(el.GetDouble() - l) < 0.5;
                    }

                    return false;
                case string s:
                    return value.TryGetValue<string>(out var cs) && string.Equals(cs, s, StringComparison.Ordinal);
                default:
                    return false;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }
}
