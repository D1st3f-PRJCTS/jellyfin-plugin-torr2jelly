using System;
using System.IO;
using System.Text;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// Checks a pasted WireGuard configuration before it is stored, without ever echoing a key: errors name a line and a
/// field, never a value. The engine parses it for real; this only catches what is clearly not a usable configuration.
/// </summary>
public static class WireGuardConfig
{
    public const int MaxLength = 16 * 1024;

    public sealed record Result(bool Ok, string? Error, string? Normalized, string? Endpoint);

    public static Result Validate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Fail("The WireGuard configuration is empty.");
        }

        if (text.Length > MaxLength)
        {
            return Fail("The WireGuard configuration is too long.");
        }

        if (text.IndexOf('\0') >= 0)
        {
            return Fail("The WireGuard configuration contains a NUL character.");
        }

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim() + "\n";
        string? section = null;
        var interfaces = 0;
        var peers = 0;
        bool privateKey = false, address = false, publicKey = false, allowedIps = false;
        string? endpoint = null;
        var lineNo = 0;

        foreach (var raw in normalized.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            var hash = line.IndexOf('#');
            if (hash >= 0)
            {
                line = line[..hash].Trim();
            }

            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToLowerInvariant();
                if (section == "interface") interfaces++;
                else if (section == "peer") peers++;
                else return Fail($"Line {lineNo}: unknown section.");
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0 || section == null)
            {
                return Fail($"Line {lineNo}: expected 'Key = Value' inside [Interface] or [Peer].");
            }

            var key = line[..eq].Trim().ToLowerInvariant();
            var value = line[(eq + 1)..].Trim();
            switch (section, key)
            {
                case ("interface", "privatekey"):
                    if (!IsKey(value)) return Fail($"Line {lineNo}: PrivateKey is not a WireGuard key.");
                    privateKey = true;
                    break;
                case ("interface", "address"):
                    address = value.Length > 0;
                    break;
                case ("peer", "publickey"):
                    if (!IsKey(value)) return Fail($"Line {lineNo}: PublicKey is not a WireGuard key.");
                    publicKey = true;
                    break;
                case ("peer", "presharedkey"):
                    if (!IsKey(value)) return Fail($"Line {lineNo}: PresharedKey is not a WireGuard key.");
                    break;
                case ("peer", "endpoint"):
                    if (!LooksLikeEndpoint(value)) return Fail($"Line {lineNo}: Endpoint must be host:port.");
                    endpoint ??= value;
                    break;
                case ("peer", "allowedips"):
                    allowedIps = value.Length > 0;
                    break;
            }
        }

        if (interfaces != 1) return Fail("The configuration needs exactly one [Interface] section.");
        if (peers < 1) return Fail("The configuration needs a [Peer] section.");
        if (!privateKey) return Fail("[Interface] has no PrivateKey.");
        if (!address) return Fail("[Interface] has no Address.");
        if (!publicKey) return Fail("[Peer] has no PublicKey.");
        if (endpoint == null) return Fail("[Peer] has no Endpoint.");
        if (!allowedIps) return Fail("[Peer] has no AllowedIPs.");

        return new Result(true, null, normalized, endpoint);
    }

    /// <summary>The first peer endpoint of a stored configuration, or null.</summary>
    public static string? ReadEndpoint(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return Validate(File.ReadAllText(path)).Endpoint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A Curve25519 key: 32 bytes, base64 (44 characters with one '=').
    private static bool IsKey(string value)
    {
        if (value.Length != 44 || !value.EndsWith('='))
        {
            return false;
        }

        var buffer = new byte[33];
        return Convert.TryFromBase64String(value, buffer, out var written) && written == 32;
    }

    private static bool LooksLikeEndpoint(string value)
    {
        var colon = value.LastIndexOf(':');
        if (colon <= 0 || colon == value.Length - 1)
        {
            return false;
        }

        return int.TryParse(value.AsSpan(colon + 1), out var port) && port is > 0 and <= 65535;
    }

    private static Result Fail(string error) => new(false, error, null, null);
}
