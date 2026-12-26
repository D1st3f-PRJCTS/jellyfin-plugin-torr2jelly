using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Web;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon;

public class TorrServerDaemonManager : IHostedService, IDisposable
{
    private const int MaxVersionLength = 48;

    private readonly ILogger<TorrServerDaemonManager> _logger;
    private readonly HttpClient _httpClient;

    // "/settings set" restarts TorrServer's client and may take longer than the 5 s of the other calls.
    private readonly HttpClient _settingsClient;
    private readonly string? _webPath;

    // Serialises the read-modify-write of the TorrServer settings (watchdog cycle vs. a settings save).
    private readonly SemaphoreSlim _pushGate = new(1, 1);

    private CancellationTokenSource? _watchdogCts;
    private bool _isDisposed;
    private bool? _lastReachable;

    public bool IsRunning => !string.IsNullOrWhiteSpace(DaemonVersion) && DaemonVersion != "Unknown";
    public string StatusMessage { get; private set; } = "Connecting...";
    public string DaemonVersion { get; private set; } = "Unknown";

    public TorrServerDaemonManager(
        ILogger<TorrServerDaemonManager> logger,
        IHttpClientFactory httpClientFactory,
        IApplicationPaths applicationPaths)
    {
        _logger = logger;
        _httpClient = httpClientFactory.CreateClient("TorrDaemonClient");
        _httpClient.Timeout = TimeSpan.FromSeconds(5);
        _settingsClient = httpClientFactory.CreateClient("TorrDaemonClient");
        _settingsClient.Timeout = TimeSpan.FromSeconds(30);

        _webPath = TryGetWebPath(applicationPaths);
    }

    // The host's own web client folder (the host knows it better than any list of well-known locations).
    private static string? TryGetWebPath(IApplicationPaths applicationPaths)
    {
        try
        {
            return applicationPaths.WebPath;
        }
        catch (Exception)
        {
            // an unexpected host version: fall back to the well-known locations
            return null;
        }
    }

    public string GetEffectiveUrl()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return string.IsNullOrWhiteSpace(config.ExternalTorrServerUrl)
            ? "http://torrserver:8090"
            : config.ExternalTorrServerUrl.TrimEnd('/');
    }

    public string GetStreamBaseUrl()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!string.IsNullOrWhiteSpace(config.TorrServerStreamUrl))
        {
            return config.TorrServerStreamUrl.TrimEnd('/');
        }

        return GetEffectiveUrl();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Messages the plugin could not log while it was being constructed.
        Plugin.Instance?.AttachLogger(_logger);

        WebPatcher.TryPatchWebClient(_logger, _webPath);

        // The health check and the settings push talk to a remote service; they must never delay the host's startup.
        _watchdogCts = new CancellationTokenSource();
        var token = _watchdogCts.Token;
        _ = Task.Run(() => RunAsync(token), CancellationToken.None);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _watchdogCts?.Cancel();
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Torr2Jelly connecting to TorrServer at {Url}", RedactUrl(GetEffectiveUrl()));
            await CheckExternalServerAsync(cancellationToken);
            await EnsureCacheSettingsSyncedAsync(cancellationToken);
            await WatchdogLoopAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The TorrServer connection monitor stopped unexpectedly");
        }
    }

    /// <summary>
    /// Pushes the cache / seeding settings of the plugin to TorrServer. Does nothing unless the user opted in with
    /// <see cref="PluginConfiguration.ManageTorrServerSettings"/>: a TorrServer the plugin does not own keeps its settings.
    /// </summary>
    public async Task EnsureCacheSettingsSyncedAsync(CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.ManageTorrServerSettings)
        {
            return;
        }

        await _pushGate.WaitAsync(cancellationToken);
        try
        {
            await PushSettingsAsync(config, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check or sync TorrServer settings");
        }
        finally
        {
            _pushGate.Release();
        }
    }

    private async Task<JsonObject?> ReadServerSettingsAsync(string effectiveUrl, CancellationToken cancellationToken)
    {
        using var getResponse = await _httpClient.PostAsJsonAsync(
            $"{effectiveUrl}/settings",
            new { action = "get" },
            cancellationToken);

        if (!getResponse.IsSuccessStatusCode)
        {
            return null;
        }

        var jsonContent = await getResponse.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            return null;
        }

        return JsonNode.Parse(jsonContent) as JsonObject;
    }

    // TorrServer's "/settings set" drops every torrent and restarts its client, which cuts off every running
    // playback. So it is only sent when a managed value really differs. A set that did not reach TorrServer is tried
    // again at most once per StuckRetryAfter. A value that TorrServer does not keep after a set reached it (one it
    // normalises or moves, like a ".tsc" folder inside the cache path) is remembered per field and no longer counts
    // as a difference until the plugin wants another value for that field (or Jellyfin restarts): every attempt
    // would cut off all playback again for nothing, whatever else in the desired state changes meanwhile.
    private string? _stuckFingerprint;
    private DateTime _stuckUntilUtc;

    // The values of the last set that reached TorrServer, until a cycle finds no difference. A field of it that
    // TorrServer reports otherwise later (no read-back answer, or a change it made on its own) is not kept.
    private Dictionary<string, object>? _lastDelivered;

    // Field -> the desired value TorrServer did not keep.
    private readonly Dictionary<string, object> _notKept = new(StringComparer.Ordinal);

    // Fields the connected TorrServer has no setting for; each is logged once.
    private readonly HashSet<string> _unsupportedLogged = new(StringComparer.Ordinal);

    /// <summary>How long a desired state whose set did not reach TorrServer waits before the next attempt.</summary>
    internal static readonly TimeSpan StuckRetryAfter = TimeSpan.FromHours(1);

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>A port file written this recently means the VPN's own script is setting TorrServer's port right now.</summary>
    internal static readonly TimeSpan PortFileSettleTime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// True when one of the configured port files was written within <paramref name="window"/> before
    /// <paramref name="nowUtc"/>. A modification time in the future (a clock skew between hosts or containers) is not
    /// a recent change.
    /// </summary>
    internal static bool PortFileChangedWithin(string? paths, TimeSpan window, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(paths))
        {
            return false;
        }

        foreach (var candidate in paths.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (!Path.IsPathRooted(candidate))
                {
                    continue;
                }

                var info = new FileInfo(candidate);
                var age = nowUtc - info.LastWriteTimeUtc;
                if (info.Exists && age >= TimeSpan.Zero && age < window)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // an unreadable candidate is simply not a recent change
            }
        }

        return false;
    }

    /// <summary>
    /// Whether to leave this cycle to the VPN container's port-forwarding script: its port file was just written and
    /// TorrServer does not have that port yet, so the script's own "/settings set" is probably on its way.
    /// </summary>
    internal static bool ShouldWaitForPortScript(bool portFileFresh, int? targetPort, JsonObject current)
        => portFileFresh && targetPort.HasValue &&
           !TorrServerSettingsPlan.ValueEquals(current["PeersListenPort"], (long)targetPort.Value);

    private void MarkNotKept(IReadOnlyCollection<string> fields, IReadOnlyList<KeyValuePair<string, object>> desired)
    {
        var added = new List<string>();
        foreach (var field in fields)
        {
            var value = desired.FirstOrDefault(p => p.Key == field);
            if (value.Key != null && !_notKept.ContainsKey(field))
            {
                _notKept[field] = value.Value;
                added.Add(field);
            }
        }

        if (added.Count > 0)
        {
            _logger.LogWarning(
                "TorrServer did not keep {Fields} after the settings were applied; the plugin will not apply these values again until its setting for them changes or Jellyfin restarts",
                string.Join(", ", added));
        }
    }

    /// <summary>
    /// True only for a failure before the request left this machine (TorrServer's address did not resolve, the
    /// connection was refused or could not be set up). After that, TorrServer may already have applied the set and
    /// dropped its torrents, whatever came back: a timeout, an HTTP error or a broken answer.
    /// </summary>
    internal static bool IsNotSent(Exception ex)
        => ex is HttpRequestException http && http.HttpRequestError is
            HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or
            HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    private void MarkDelivered(List<KeyValuePair<string, object>> effective)
    {
        // What TorrServer does not keep is found by the read-back, or by the next cycle when there is none.
        _stuckFingerprint = null;
        _lastDelivered = effective.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    private void LogNoRetryBefore(DateTime untilUtc)
    {
        _logger.LogWarning(
            "TorrServer settings will not be applied again before {Until:u} unless the plugin's TorrServer settings change",
            untilUtc);
    }

    private async Task PushSettingsAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var effectiveUrl = GetEffectiveUrl();

        var rootObj = await ReadServerSettingsAsync(effectiveUrl, cancellationToken);
        if (rootObj == null)
        {
            return;
        }

        // Optional VPN port-forwarding file (only when the user configured one).
        var targetPort = await ReadForwardedPortAsync(config.ForwardedPortFilePath, cancellationToken);

        // A VPN container's port-forwarding script may send its own "/settings set" when the port changes. Stay out of
        // its way while it has not done so yet instead of racing it with a second set; the next cycle checks again.
        var now = Clock();
        if (ShouldWaitForPortScript(PortFileChangedWithin(config.ForwardedPortFilePath, PortFileSettleTime, now), targetPort, rootObj))
        {
            _logger.LogDebug("The forwarded port file changed less than {Seconds} s ago and TorrServer does not have the port yet; checking TorrServer settings next cycle", PortFileSettleTime.TotalSeconds);
            return;
        }

        var desired = TorrServerSettingsPlan.SupportedBy(rootObj, TorrServerSettingsPlan.Desired(config, targetPort, rootObj), out var unsupported);
        foreach (var field in unsupported)
        {
            if (_unsupportedLogged.Add(field))
            {
                _logger.LogInformation("This TorrServer has no {Field} setting (an older version?); the plugin does not manage it", field);
            }
        }
        // A value TorrServer did not keep stays out of the comparison until the plugin wants another value there, or
        // TorrServer itself shows that value (then a later change by hand is corrected again). A field that is only
        // missing from the desired state for a moment (an unreadable port file) stays.
        foreach (var (field, value) in _notKept.ToList())
        {
            var want = desired.FirstOrDefault(p => p.Key == field);
            if ((want.Key != null && !Equals(want.Value, value)) ||
                TorrServerSettingsPlan.ValueEquals(rootObj[field], value))
            {
                _notKept.Remove(field);
            }
        }

        var raw = TorrServerSettingsPlan.Mismatched(rootObj, desired);
        if (_lastDelivered != null)
        {
            // TorrServer reports a field of the last delivered set otherwise now: it did not keep that value.
            MarkNotKept(raw.Where(k => _lastDelivered.TryGetValue(k, out var sent) &&
                                       desired.Any(p => p.Key == k && Equals(p.Value, sent))).ToList(), desired);
        }

        var mismatched = raw.Where(k => !_notKept.ContainsKey(k)).ToList();
        if (mismatched.Count == 0)
        {
            _stuckFingerprint = null;
            _lastDelivered = null;
            return;
        }

        // What is set: every managed value except those TorrServer does not keep (it keeps its own there).
        var effective = desired.Where(p => !_notKept.ContainsKey(p.Key)).ToList();
        var fingerprint = TorrServerSettingsPlan.Fingerprint(effective);
        if (string.Equals(fingerprint, _stuckFingerprint, StringComparison.Ordinal) && now < _stuckUntilUtc)
        {
            return;
        }

        // Recorded before sending: a set that does not reach TorrServer is not retried every cycle either. It is
        // cleared when the set reaches TorrServer or a cycle finds no difference.
        _stuckFingerprint = fingerprint;
        _stuckUntilUtc = now + StuckRetryAfter;

        _logger.LogInformation(
            "TorrServer settings differ from the managed values ({Fields}); applying them (TorrServer restarts its torrents)",
            TorrServerSettingsPlan.Describe(rootObj, desired, mismatched));

        foreach (var (key, value) in effective)
        {
            rootObj[key] = TorrServerSettingsPlan.ToNode(value);
        }

        var payload = new
        {
            action = "set",
            sets = rootObj
        };

        List<string>? still;
        var sent = false;
        try
        {
            using var setResponse = await _settingsClient.PostAsJsonAsync(
                $"{effectiveUrl}/settings",
                payload,
                cancellationToken);
            sent = true;
            MarkDelivered(effective);

            if (!setResponse.IsSuccessStatusCode)
            {
                // TorrServer received the set and may have applied it (dropping its torrents) before it failed.
                _logger.LogWarning(
                    "TorrServer answered {Code} to the settings; it may have applied them, so they are not sent again until a later check shows what it keeps",
                    setResponse.StatusCode);
                return;
            }

            var after = await ReadServerSettingsAsync(effectiveUrl, cancellationToken);
            still = after == null ? null : TorrServerSettingsPlan.Mismatched(after, effective);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (!sent && IsNotSent(ex))
            {
                _logger.LogWarning(ex, "The TorrServer settings could not be sent");
                LogNoRetryBefore(_stuckUntilUtc);
                return;
            }

            // A timeout or a broken answer after the request went out: TorrServer may have applied the set.
            MarkDelivered(effective);
            _logger.LogWarning(ex, "Applying the TorrServer settings failed after the request was sent; it may have been applied, so it is not sent again until a later check shows what TorrServer keeps");
            return;
        }

        if (still is { Count: > 0 })
        {
            MarkNotKept(still, effective);
            return;
        }

        // The state is not cleared here even when the read-back matches: TorrServer may still change a value
        // asynchronously (its background ".tsc" search moves TorrentsSavePath). Only the next cycle that finds no
        // mismatch clears it.
        _logger.LogInformation(
            "TorrServer settings applied: {Mb} MB per torrent (Disk: {UseDisk}, Path: '{Path}', Port: {Port}, Preload: {Preload}%, Reader: {Reader}%, DisconnectTimeout: {Timeout}s, DisableDHT: {Dht}, DisablePEX: {Pex}, UploadRateLimit: {Upload} KiB/s, RemoveCacheOnDrop: false)",
            config.CacheSizeMb, config.UseDiskCache, rootObj["TorrentsSavePath"]?.ToString(), rootObj["PeersListenPort"]?.ToString(),
            config.PreloadCachePercent, config.ReaderReadAHeadPercent, config.TorrentDisconnectTimeout,
            config.DisableDht, config.DisablePex, config.UploadRateLimitKbps);
    }

    // The setting may name several candidate files, separated by ';': the first one that exists and holds a valid
    // port wins.
    private static async Task<int?> ReadForwardedPortAsync(string? paths, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(paths))
        {
            return null;
        }

        foreach (var candidate in paths.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var port = await ReadPortFileAsync(candidate, cancellationToken);
            if (port.HasValue)
            {
                return port;
            }
        }

        return null;
    }

    private static async Task<int?> ReadPortFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (!Path.IsPathRooted(path))
            {
                return null;
            }

            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64)
            {
                return null;
            }

            var text = (await File.ReadAllTextAsync(info.FullName, cancellationToken)).Trim();
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
                ? port
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // file locked or unreadable right now: keep the current port
            return null;
        }
    }

    public async Task ConfigureDaemonSettingsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureCacheSettingsSyncedAsync(cancellationToken);
    }

    public async Task<bool> CheckExternalServerAsync(CancellationToken cancellationToken = default)
    {
        var url = GetEffectiveUrl();
        try
        {
            using var response = await _httpClient.GetAsync($"{url}/echo", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var version = await ReadVersionAsync(response, cancellationToken);
            DaemonVersion = version;
            StatusMessage = $"Connected ({version})";
            ReportReachability(true, url, null);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DaemonVersion = "Unknown";
            StatusMessage = $"Cannot reach TorrServer at {RedactUrl(url)}: {DescribeFailure(ex)}";
            ReportReachability(false, url, ex);
            return false;
        }
    }

    // The watchdog polls every 15 s; only a change of state is worth a log line.
    private void ReportReachability(bool reachable, string url, Exception? ex)
    {
        if (_lastReachable == reachable)
        {
            return;
        }

        _lastReachable = reachable;
        if (reachable)
        {
            _logger.LogInformation("TorrServer at {Url} is reachable ({Version})", RedactUrl(url), DaemonVersion);
        }
        else
        {
            _logger.LogWarning("TorrServer at {Url} is not reachable: {Reason}", RedactUrl(url), DescribeFailure(ex));
        }
    }

    // Reads at most a few hundred bytes of the /echo body: a mistyped URL may point at an arbitrary web page.
    private static async Task<string> ReadVersionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[256];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return SanitizeVersion(Encoding.UTF8.GetString(buffer, 0, total));
    }

    /// <summary>
    /// Reduces the body of TorrServer's <c>/echo</c> to a short, printable version string (e.g. <c>MatriX.136</c>).
    /// Bodies that look like HTML or JSON, or that contain nothing usable, yield <c>unspecified</c>.
    /// </summary>
    internal static string SanitizeVersion(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "unspecified";
        }

        var text = body.TrimStart();
        if (text.Length == 0 || text[0] == '<' || text[0] == '{' || text[0] == '[')
        {
            return "unspecified";
        }

        var line = text.Split('\r', '\n')[0];
        var sb = new StringBuilder(Math.Min(line.Length, MaxVersionLength));
        foreach (var ch in line)
        {
            if (sb.Length >= MaxVersionLength)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or '+' or ' ' or '(' or ')' or '/' or ':')
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim();
        return cleaned.Length == 0 ? "unspecified" : cleaned;
    }

    private static string DescribeFailure(Exception? ex)
    {
        return ex switch
        {
            null => "unknown error",
            HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
            HttpRequestException => "connection failed",
            TaskCanceledException => "timed out",
            _ => ex.GetType().Name
        };
    }

    /// <summary>The URL without credentials, query or fragment, for logs and status messages.</summary>
    internal static string RedactUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return "(invalid URL)";
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{uri.Host}:{uri.Port}{path}";
    }

    private async Task WatchdogLoopAsync(CancellationToken cancellationToken)
    {
        var syncCycleCounter = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
                var isOnline = await CheckExternalServerAsync(cancellationToken);

                // Run cache settings sync every 60 seconds (every 4th cycle of 15s); a no-op unless the user opted in.
                syncCycleCounter++;
                if (isOnline && syncCycleCounter >= 4)
                {
                    syncCycleCounter = 0;
                    await EnsureCacheSettingsSyncedAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error in TorrServer health check loop");
            }
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await CheckExternalServerAsync(cancellationToken);
        await EnsureCacheSettingsSyncedAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _watchdogCts?.Cancel();
        _watchdogCts?.Dispose();
    }
}
