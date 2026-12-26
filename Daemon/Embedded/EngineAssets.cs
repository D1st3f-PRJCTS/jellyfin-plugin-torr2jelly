using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>One engine binary of a release: the asset name and its SHA-256.</summary>
public sealed class EngineAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

/// <summary>
/// The engine binaries that belong to this build of the plugin. The release workflow builds the engine, attaches the
/// binaries to the GitHub release and writes this file (embedded resource <c>engine-assets.json</c>) before the plugin
/// is compiled, so a binary is only ever accepted with the checksum this exact plugin build was made with.
/// A build without it (development) has no assets: the engine then needs <c>BinaryPath</c>.
/// </summary>
public sealed class EngineAssetManifest
{
    public const string ResourceName = "Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded.engine-assets.json";

    /// <summary>Engine version, as <c>t2j-stream version</c> prints it.</summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    /// <summary>Engine API version the plugin speaks.</summary>
    [JsonPropertyName("api")]
    public int Api { get; set; } = 1;

    /// <summary>GitHub repository, <c>owner/name</c>.</summary>
    [JsonPropertyName("repository")]
    public string Repository { get; set; } = string.Empty;

    /// <summary>Release tag the assets are attached to, e.g. <c>v1.3.0.0</c>.</summary>
    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    /// <summary>Platform (<c>linux-amd64</c>, <c>windows-amd64</c>, ...) to asset.</summary>
    [JsonPropertyName("assets")]
    public Dictionary<string, EngineAsset> Assets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasAssets => !string.IsNullOrWhiteSpace(Version) && !string.IsNullOrWhiteSpace(Repository) &&
                             !string.IsNullOrWhiteSpace(Tag) && Assets.Count > 0;

    public EngineAsset? ForPlatform(string platform) =>
        Assets.TryGetValue(platform, out var asset) && IsValidAsset(asset) ? asset : null;

    public string DownloadUrl(EngineAsset asset) =>
        $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(Tag)}/{Uri.EscapeDataString(asset.Name)}";

    private static bool IsValidAsset(EngineAsset asset) =>
        !string.IsNullOrWhiteSpace(asset.Name) &&
        asset.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        asset.Name is not "." and not ".." &&
        asset.Sha256.Length == 64 &&
        IsHex(asset.Sha256);

    private static bool IsHex(string value)
    {
        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    public static EngineAssetManifest Parse(string json)
    {
        var manifest = JsonSerializer.Deserialize<EngineAssetManifest>(json) ?? new EngineAssetManifest();
        manifest.Assets = new Dictionary<string, EngineAsset>(manifest.Assets ?? new(), StringComparer.OrdinalIgnoreCase);
        return manifest;
    }

    /// <summary>The manifest embedded in this assembly, or an empty one.</summary>
    public static EngineAssetManifest LoadEmbedded()
    {
        try
        {
            using var stream = typeof(EngineAssetManifest).Assembly.GetManifestResourceStream(ResourceName);
            if (stream == null)
            {
                return new EngineAssetManifest();
            }

            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new EngineAssetManifest();
        }
    }
}

/// <summary>The engine's name for the platform Jellyfin runs on.</summary>
public static class EnginePlatform
{
    /// <summary><c>linux-amd64</c>, <c>linux-arm64</c>, <c>windows-amd64</c>, <c>darwin-amd64</c>, <c>darwin-arm64</c>; null if unsupported.</summary>
    public static string? Current => Describe(CurrentOs, RuntimeInformation.ProcessArchitecture);

    public static string? CurrentOs =>
        OperatingSystem.IsLinux() ? "linux" :
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsMacOS() ? "darwin" :
        null;

    public static string? Describe(string? os, Architecture architecture)
    {
        var arch = architecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            _ => null
        };

        if (os == null || arch == null)
        {
            return null;
        }

        // The release builds no Windows arm64 binary.
        if (os == "windows" && arch != "amd64")
        {
            return null;
        }

        return os + "-" + arch;
    }

    /// <summary>The release asset name of a platform: <c>t2j-stream_linux_amd64</c>, <c>t2j-stream_windows_amd64.exe</c>.</summary>
    public static string AssetName(string platform)
    {
        var parts = platform.Split('-', 2);
        var name = "t2j-stream_" + parts[0] + "_" + (parts.Length > 1 ? parts[1] : string.Empty);
        return parts[0] == "windows" ? name + ".exe" : name;
    }
}
