using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// The engine's config.json (snake_case, engine API 1) for the plugin's engine settings. The plugin writes it whole
/// before a fresh start and sends the same object as a JSON merge-patch to a running engine (<c>PATCH /t2j/config</c>),
/// which applies only what really changed. Only the fields the plugin manages are set; the rest keep the engine's
/// defaults. No secret is ever part of it: the WireGuard configuration is passed as a file path.
/// </summary>
public static class EngineConfigBuilder
{
    private const long GiB = 1024L * 1024 * 1024;
    private const long KiB = 1024L;

    public static string ListenAddress(EngineConfiguration engine) =>
        "127.0.0.1:" + engine.ApiPort.ToString(CultureInfo.InvariantCulture);

    public static JsonObject Build(EngineConfiguration engine, EnginePaths paths)
    {
        var e = engine.Normalized();

        var tunnel = new JsonObject
        {
            // The plugin's file, re-read by the engine on every patch that names it (reconnects only on a change).
            ["wireguard_conf_file"] = e.VpnEnabled ? paths.WireGuardFile : string.Empty,
            ["nat_pmp"] = e.NatPmp,
            ["nat_pmp_gateway"] = e.NatPmpGateway
        };

        return new JsonObject
        {
            ["api_version"] = EngineBinaryProvider.SupportedApi,
            ["listen"] = ListenAddress(e),
            ["cache"] = new JsonObject
            {
                ["budget_bytes"] = e.CacheBudgetGb * GiB,
                ["min_free_bytes"] = e.MinFreeGb * GiB
            },
            ["network"] = new JsonObject
            {
                // A VPN that is switched on but has no usable configuration stays "tunnel": the engine then keeps
                // the swarm offline (fail-closed) instead of leaking the real address.
                ["mode"] = e.VpnEnabled ? "tunnel" : "direct",
                ["peer_port"] = e.PeerPort,

                // DHT only for public torrents, and only when the admin wants it: the engine never uses it for a
                // private torrent (BEP 27). PEX and LSD are left to the engine, which never runs them for private ones.
                ["dht"] = e.Dht,
                ["upload_limit_bytes"] = e.UploadLimitKbps * KiB,
                ["download_limit_bytes"] = e.DownloadLimitKbps * KiB,
                ["tunnel"] = tunnel
            },
            ["seeding"] = new JsonObject
            {
                ["ratio"] = e.SeedRatio,
                ["hours"] = e.SeedHours,
                ["limit_while_streaming_bytes"] = e.SeedLimitWhileStreamingKbps * KiB
            },
            ["log"] = new JsonObject
            {
                ["level"] = "info",
                ["format"] = "json"
            }
        };
    }
}
