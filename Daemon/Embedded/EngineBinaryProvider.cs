using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>What <c>t2j-stream version</c> prints.</summary>
public sealed class EngineVersionInfo
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("api")]
    public int Api { get; set; }

    [JsonPropertyName("commit")]
    public string? Commit { get; set; }

    [JsonPropertyName("os")]
    public string? Os { get; set; }

    [JsonPropertyName("arch")]
    public string? Arch { get; set; }
}

/// <summary>A binary ready to run.</summary>
public sealed record EngineBinary(string Path, EngineVersionInfo Info, bool IsManual);

public sealed class EngineBinaryException : Exception
{
    public EngineBinaryException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Finds the engine binary for this platform: the release asset of this plugin build, downloaded from GitHub once,
/// checked against the SHA-256 compiled into the plugin and kept under <c>engine/bin/{version}/</c>; or, for
/// development, the binary the admin named in <see cref="EngineConfiguration.BinaryPath"/>. Before a binary is used,
/// its <c>version</c> output must name the expected engine API and this platform.
/// </summary>
public class EngineBinaryProvider
{
    public const string HttpClientName = "Torr2JellyEngineDownload";

    /// <summary>The engine API this plugin speaks (see the engine contract).</summary>
    public const int SupportedApi = 1;

    private const long MaxBinaryBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(15);

    private readonly ILogger _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EnginePaths _paths;
    private readonly SemaphoreSlim _installGate = new(1, 1);

    // The 'version' output of binaries by path, size and time, so it is not asked again on every restart of the engine.
    private readonly ConcurrentDictionary<string, (DateTime WriteTime, long Length, EngineVersionInfo Info)> _verified = new();

    public EngineBinaryProvider(ILogger logger, IHttpClientFactory httpClientFactory, EnginePaths paths, EngineAssetManifest manifest)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _paths = paths;
        Manifest = manifest;
    }

    public EngineAssetManifest Manifest { get; }

    /// <summary>Version of the engine bundled with this build, or null for a development build.</summary>
    public string? BundledVersion => Manifest.HasAssets ? Manifest.Version : null;

    /// <summary>Where the release asset of this platform lives once installed (whether or not it is there yet).</summary>
    public string? InstalledAssetPath()
    {
        var platform = EnginePlatform.Current;
        var asset = platform == null ? null : Manifest.ForPlatform(platform);
        if (asset == null)
        {
            return null;
        }

        return Path.Combine(_paths.BinDirectory, SafeSegment(Manifest.Version), asset.Name);
    }

    /// <summary>Returns a verified binary, downloading the release asset if needed.</summary>
    public async Task<EngineBinary> GetAsync(EngineConfiguration engine, Action<string>? progress, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(engine.BinaryPath))
        {
            var manual = engine.BinaryPath.Trim();
            if (!Path.IsPathRooted(manual) || !File.Exists(manual))
            {
                throw new EngineBinaryException($"The engine binary '{manual}' does not exist (the path must be absolute).");
            }

            var info = await ProbeAsync(manual, cancellationToken);
            return new EngineBinary(manual, info, IsManual: true);
        }

        var platform = EnginePlatform.Current;
        if (platform == null)
        {
            throw new EngineBinaryException(
                $"The embedded engine has no build for this platform ({EnginePlatform.CurrentOs ?? Environment.OSVersion.Platform.ToString()}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}).");
        }

        if (!Manifest.HasAssets)
        {
            throw new EngineBinaryException(
                "This build of the plugin carries no engine binaries (a development build). Set the path of a t2j-stream binary in the engine settings.");
        }

        var asset = Manifest.ForPlatform(platform)
            ?? throw new EngineBinaryException($"This release has no engine binary for {platform}.");

        await _installGate.WaitAsync(cancellationToken);
        try
        {
            var target = InstalledAssetPath()!;
            if (File.Exists(target))
            {
                // Checked and probed through one handle that keeps the file from being replaced meanwhile.
                using (var hold = await TryHoldVerifiedAsync(target, asset, cancellationToken))
                {
                    if (hold != null)
                    {
                        return new EngineBinary(target, await ProbeCachedAsync(target, cancellationToken), IsManual: false);
                    }
                }

                _logger.LogWarning("The installed engine binary {Path} does not match the checksum of this release; downloading it again", target);
                TryDelete(target);
            }

            progress?.Invoke("Downloading the engine " + Manifest.Version);
            await DownloadAsync(asset, target, cancellationToken);
            EngineVersionInfo info;
            using (var hold = await TryHoldVerifiedAsync(target, asset, cancellationToken)
                ?? throw new EngineBinaryException("The installed engine binary changed right after its download; it was not run."))
            {
                info = await ProbeCachedAsync(target, cancellationToken);
            }

            RemoveOtherVersions(Path.GetDirectoryName(target)!);
            _logger.LogInformation("Installed the engine {Version} for {Platform} at {Path}", info.Version, platform, target);
            return new EngineBinary(target, info, IsManual: false);
        }
        finally
        {
            _installGate.Release();
        }
    }

    /// <summary>
    /// Opens the binary so that it cannot be replaced while the caller uses it (Windows enforces the share mode: no
    /// writer, no delete), and, for a release asset, checks its SHA-256 from that very handle. The caller keeps the
    /// handle until <c>Process.Start</c> has returned. A manual binary is only held, not checked.
    /// </summary>
    public async Task<IDisposable> HoldVerifiedAsync(EngineBinary binary, CancellationToken cancellationToken)
    {
        if (binary.IsManual)
        {
            return new FileStream(binary.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        var platform = EnginePlatform.Current;
        var asset = platform == null ? null : Manifest.ForPlatform(platform);
        if (asset == null)
        {
            throw new EngineBinaryException("This build of the plugin names no engine binary for this platform.");
        }

        return await TryHoldVerifiedAsync(binary.Path, asset, cancellationToken)
            ?? throw new EngineBinaryException($"The engine binary '{binary.Path}' no longer matches the checksum of this release; it was not run.");
    }

    // The open, checked handle, or null when the content does not match.
    private static async Task<FileStream?> TryHoldVerifiedAsync(string path, EngineAsset asset, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return stream;
            }
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }

        await stream.DisposeAsync();
        return null;
    }

    private async Task DownloadAsync(EngineAsset asset, string target, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(target)!;
        _paths.EnsureRoot();
        Directory.CreateDirectory(dir);

        var url = Manifest.DownloadUrl(asset);
        var tmp = target + ".download";
        TryDelete(tmp);

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new EngineBinaryException($"Downloading the engine from GitHub failed: HTTP {(int)response.StatusCode} ({url}).");
            }

            if (response.Content.Headers.ContentLength is { } announced && announced > MaxBinaryBytes)
            {
                throw new EngineBinaryException("The engine download is larger than expected.");
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxBinaryBytes)
                    {
                        throw new EngineBinaryException("The engine download is larger than expected.");
                    }

                    sha.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
            }

            var hash = Convert.ToHexString(sha.GetHashAndReset());
            if (!string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new EngineBinaryException(
                    $"The downloaded engine does not match the checksum of this plugin build (expected {asset.Sha256.ToLowerInvariant()}, got {hash.ToLowerInvariant()}); it was discarded.");
            }

            MakeExecutable(tmp);
            File.Move(tmp, target, overwrite: true);
        }
        catch (HttpRequestException ex)
        {
            throw new EngineBinaryException($"Downloading the engine from GitHub failed: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EngineBinaryException("Downloading the engine from GitHub timed out.", ex);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private async Task<EngineVersionInfo> ProbeCachedAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        if (_verified.TryGetValue(path, out var known) && known.WriteTime == file.LastWriteTimeUtc &&
            known.Length == file.Length && !string.IsNullOrEmpty(known.Info.Version))
        {
            return known.Info;
        }

        var info = await ProbeAsync(path, cancellationToken);
        _verified[path] = (file.LastWriteTimeUtc, file.Length, info);
        return info;
    }

    /// <summary>Runs <c>{binary} version</c> and checks what it says.</summary>
    public async Task<EngineVersionInfo> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("version");
        EngineProcessEnvironment.Clean(psi);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new EngineBinaryException($"The engine binary '{path}' could not be started.");
        }
        catch (Win32Exception ex)
        {
            throw new EngineBinaryException(DescribeStartFailure(path, ex), ex);
        }

        using (process)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(VersionTimeout);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw new EngineBinaryException($"'{path} version' did not finish within {VersionTimeout.TotalSeconds:0} s.");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                throw new EngineBinaryException($"'{Path.GetFileName(path)} version' failed with exit code {process.ExitCode}: {FirstLine(stderr)}");
            }

            return ParseVersion(stdout);
        }
    }

    /// <summary>Parses and checks the <c>version</c> output: the engine API must be the one this plugin speaks.</summary>
    internal static EngineVersionInfo ParseVersion(string stdout)
    {
        EngineVersionInfo? info;
        try
        {
            info = JsonSerializer.Deserialize<EngineVersionInfo>(stdout.Trim());
        }
        catch (JsonException ex)
        {
            throw new EngineBinaryException("The engine's 'version' output is not the expected JSON; is this a t2j-stream binary?", ex);
        }

        if (info == null || string.IsNullOrWhiteSpace(info.Version))
        {
            throw new EngineBinaryException("The engine's 'version' output names no version; is this a t2j-stream binary?");
        }

        if (info.Api != SupportedApi)
        {
            throw new EngineBinaryException($"The engine speaks API {info.Api}; this plugin needs API {SupportedApi}.");
        }

        var os = EnginePlatform.CurrentOs;
        if (os != null && info.Os != null && !string.Equals(info.Os, os, StringComparison.OrdinalIgnoreCase))
        {
            throw new EngineBinaryException($"The engine binary is built for {info.Os}, but Jellyfin runs on {os}.");
        }

        return info;
    }

    internal static string DescribeStartFailure(string path, Win32Exception ex)
    {
        // EACCES: no execute permission, or a file system mounted noexec (a Docker volume can be).
        return ex.NativeErrorCode == 13
            ? $"The engine binary '{path}' may not be executed (no execute permission, or its file system is mounted noexec). Put it on an executable file system and set its path in the engine settings."
            : $"The engine binary '{path}' could not be started: {ex.Message}";
    }

    private static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    // Older engine versions this plugin no longer uses; only folders directly under engine/bin.
    private void RemoveOtherVersions(string currentDir)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_paths.BinDirectory))
            {
                if (!string.Equals(Path.GetFullPath(dir), Path.GetFullPath(currentDir), StringComparison.Ordinal))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not remove older engine binaries");
        }
    }

    private static string SafeSegment(string value)
    {
        var sb = new StringBuilder();
        foreach (var c in value)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+' ? c : '_');
        }

        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    private static string FirstLine(string text)
    {
        var line = (text ?? string.Empty).Trim().Split('\n')[0].Trim();
        return line.Length > 300 ? line[..300] : line;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // left behind; overwritten next time
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // already gone
        }
    }
}

/// <summary>Environment of an engine process.</summary>
internal static class EngineProcessEnvironment
{
    /// <summary>
    /// Removes inherited <c>T2J_*</c> variables: the engine reads its settings from them before config.json, and the
    /// plugin's config.json and arguments must be the whole truth.
    /// </summary>
    public static void Clean(ProcessStartInfo psi)
    {
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (key.StartsWith("T2J_", StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment.Remove(key);
            }
        }
    }
}
