using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Torr2Jelly.Configuration;

/// <summary>
/// Settings of the embedded streaming engine (t2j-stream), a child process the plugin downloads, starts and supervises.
/// Stored inside <see cref="PluginConfiguration.Engine"/>. Secrets never live here: the WireGuard configuration and the
/// API token are files in the engine folder (see <c>EngineFiles</c>).
/// </summary>
public class EngineConfiguration
{
    /// <summary>The plugin talks to an external TorrServer (the default, and what every existing installation does).</summary>
    public const string ModeExternal = "External";

    /// <summary>The plugin talks to its own embedded engine on 127.0.0.1.</summary>
    public const string ModeEmbedded = "Embedded";

    public const int DefaultApiPort = 8091;

    /// <summary>
    /// Which backend the plugin uses for its API calls and the .strm files: <see cref="ModeExternal"/> or
    /// <see cref="ModeEmbedded"/>. Only the explicit mode switch (Engine/Mode) changes it, never the settings form.
    /// </summary>
    public string Mode { get; set; } = ModeExternal;

    /// <summary>
    /// Run the embedded engine. It may run while <see cref="Mode"/> is still external (import, side-by-side run);
    /// the embedded mode always runs it.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Port of the engine's HTTP API and streams. The engine only listens on 127.0.0.1.</summary>
    public int ApiPort { get; set; } = DefaultApiPort;

    /// <summary>Engine database and state. Empty: <c>{DataPath}/torr2jelly/engine/data</c>.</summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Torrent data cache. Empty: <c>{DataPath}/torr2jelly/engine/cache</c>. Never inside Jellyfin's cache folder:
    /// Jellyfin's cache clean-up task deletes files older than 30 days there.
    /// </summary>
    public string CacheDirectory { get; set; } = string.Empty;

    /// <summary>Total torrent data kept on disk across all torrents, GiB.</summary>
    public int CacheBudgetGb { get; set; } = 300;

    /// <summary>Free space kept on the cache disk, GiB (takes precedence over the budget).</summary>
    public int MinFreeGb { get; set; } = 20;

    /// <summary>Upload limit, KiB/s; 0 is unlimited. 5120 KiB/s = 5 MiB/s.</summary>
    public int UploadLimitKbps { get; set; } = 5120;

    /// <summary>Download limit, KiB/s; 0 is unlimited.</summary>
    public int DownloadLimitKbps { get; set; } = 0;

    /// <summary>Seeding after a viewing stops at this ratio (0 disables seeding after viewing)...</summary>
    public double SeedRatio { get; set; } = 1.0;

    /// <summary>...or after this many hours since the last viewer, whichever comes first.</summary>
    public int SeedHours { get; set; } = 72;

    /// <summary>Upload limit shared by torrents that only seed while a stream is playing, KiB/s; 0 is no extra limit.</summary>
    public int SeedLimitWhileStreamingKbps { get; set; } = 1024;

    /// <summary>Peer port; 0 lets the engine pick one (a VPN with NAT-PMP assigns its own).</summary>
    public int PeerPort { get; set; } = 0;

    /// <summary>
    /// Leave the engine running when Jellyfin stops or restarts, and pick it up again on the next start. Off: the
    /// engine stops with Jellyfin.
    /// </summary>
    public bool KeepRunningAcrossRestarts { get; set; } = false;

    /// <summary>
    /// Development: run this binary instead of the release asset. Its checksum is not checked, only its
    /// <c>version</c> output.
    /// </summary>
    public string BinaryPath { get; set; } = string.Empty;

    /// <summary>
    /// DHT for public torrents. Private torrents never use it whatever this says (the engine follows BEP 27); off by
    /// default because the plugin's releases come from private trackers. Applied at the next engine restart.
    /// </summary>
    public bool Dht { get; set; } = false;

    /// <summary>
    /// Hosts of the private trackers, separated by commas (a host matches itself and its subdomains). When set, a
    /// private torrent announces only to trackers on these hosts and skips any other tracker in its .torrent. Empty
    /// (the default): no such filter.
    /// </summary>
    public string PrivateTrackerHosts { get; set; } = string.Empty;

    /// <summary>Route all swarm traffic through the stored WireGuard configuration (fail-closed).</summary>
    public bool VpnEnabled { get; set; } = false;

    /// <summary>Ask the VPN gateway for a forwarded port with NAT-PMP (ProtonVPN and others).</summary>
    public bool NatPmp { get; set; } = true;

    /// <summary>NAT-PMP gateway; empty: the first DNS server of the WireGuard configuration.</summary>
    public string NatPmpGateway { get; set; } = string.Empty;

    /// <summary>The settings with every value within its bounds (a hand-edited file must not break the engine).</summary>
    public EngineConfiguration Normalized()
    {
        var copy = (EngineConfiguration)MemberwiseClone();
        copy.Mode = string.Equals(Mode?.Trim(), ModeEmbedded, StringComparison.OrdinalIgnoreCase) ? ModeEmbedded : ModeExternal;
        copy.ApiPort = ApiPort is >= 1024 and <= 65535 ? ApiPort : DefaultApiPort;
        copy.DataDirectory = (DataDirectory ?? string.Empty).Trim();
        copy.CacheDirectory = (CacheDirectory ?? string.Empty).Trim();
        copy.CacheBudgetGb = Math.Clamp(CacheBudgetGb, 1, 1024 * 1024);
        copy.MinFreeGb = Math.Clamp(MinFreeGb, 0, 1024 * 1024);
        copy.UploadLimitKbps = Math.Max(0, UploadLimitKbps);
        copy.DownloadLimitKbps = Math.Max(0, DownloadLimitKbps);
        copy.SeedRatio = double.IsFinite(SeedRatio) ? Math.Clamp(SeedRatio, 0, 100) : 1.0;
        copy.SeedHours = Math.Clamp(SeedHours, 0, 24 * 365);
        copy.SeedLimitWhileStreamingKbps = Math.Max(0, SeedLimitWhileStreamingKbps);
        copy.PeerPort = PeerPort is >= 0 and <= 65535 ? PeerPort : 0;
        copy.BinaryPath = (BinaryPath ?? string.Empty).Trim();
        copy.NatPmpGateway = (NatPmpGateway ?? string.Empty).Trim();
        copy.PrivateTrackerHosts = string.Join(", ", ParseHosts(PrivateTrackerHosts, out _));
        return copy;
    }

    /// <summary>
    /// The host names in <paramref name="value"/> (separated by commas, spaces, semicolons or new lines), lower-case,
    /// each once. A pasted URL counts by its host. Tokens that are no host name are left out and listed in
    /// <paramref name="invalid"/>.
    /// </summary>
    public static List<string> ParseHosts(string? value, out List<string> invalid)
    {
        invalid = new List<string>();
        var hosts = new List<string>();
        foreach (var raw in (value ?? string.Empty).Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            var host = token;
            if (token.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(token, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
            }

            host = host.Trim().TrimEnd('.').ToLowerInvariant();

            // An IPv6 literal without its URL brackets: the engine compares with the URL's host name, which has none.
            if (host.StartsWith('[') && host.EndsWith(']'))
            {
                host = host[1..^1];
            }

            if (IsHostName(host))
            {
                if (!hosts.Contains(host))
                {
                    hosts.Add(host);
                }
            }
            else
            {
                invalid.Add(token);
            }
        }

        return hosts;
    }

    private static bool IsDottedQuad(string host)
    {
        var parts = host.Split('.');
        return parts.Length == 4 && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit) && int.Parse(p, System.Globalization.CultureInfo.InvariantCulture) <= 255);
    }

    // An IP address (the engine matches it exactly), or a DNS name with at least two labels: letters, digits and inner
    // hyphens, each label 1-63 characters. A single label is refused: a typo such as a name without its domain would
    // match no tracker and leave private torrents without announces.
    private static bool IsHostName(string host)
    {
        // IPv6 only with a colon, IPv4 only as four decimal octets: IPAddress.TryParse alone also takes "12345",
        // "10.1" or "0x7f.1", typos that would match no tracker.
        if (host.Contains(':'))
        {
            return System.Net.IPAddress.TryParse(host, out var v6) && v6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        }

        if (IsDottedQuad(host))
        {
            return true;
        }

        if (host.Split('.').All(label => label.Length > 0 && label.All(char.IsAsciiDigit)))
        {
            // all-numeric but not a valid dotted quad (e.g. 1.2.3 or 300.1.1.1)
            return false;
        }

        if (host.Length is 0 or > 253 || !host.Contains('.'))
        {
            return false;
        }

        // No top-level domain is numeric ("0x7f.1" is no name).
        if (host[(host.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit))
        {
            return false;
        }

        foreach (var label in host.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }

            foreach (var c in label)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public bool IsEmbedded => string.Equals(Mode, ModeEmbedded, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the engine process should run: enabled, or needed by the embedded mode.</summary>
    public bool ShouldRun => Enabled || IsEmbedded;
}
