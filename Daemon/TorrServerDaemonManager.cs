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
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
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

    /// <summary>API base of the backend in use: the external TorrServer, or the embedded engine (see EngineEndpoints).</summary>
    public string GetEffectiveUrl()
    {
        return EngineEndpoints.ApiBase(Plugin.Instance?.Configuration ?? new PluginConfiguration());
    }

    /// <summary>Base URL written into .strm files for the backend in use.</summary>
    public string GetStreamBaseUrl()
    {
        return EngineEndpoints.StreamBase(Plugin.Instance?.Configuration ?? new PluginConfiguration());
    }

    private static bool UsesEmbeddedEngine() =>
        (Plugin.Instance?.Configuration?.Engine ?? new EngineConfiguration()).Normalized().IsEmbedded;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Messages the plugin could not log while it was being constructed.
        Plugin.Instance?.AttachLogger(_logger);

        WebPatcher.RemoveLegacyScriptTags(_logger, _webPath);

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
            _logger.LogInformation("Torr2Jelly connecting to {Backend} at {Url}", BackendNames.En(), RedactUrl(GetEffectiveUrl()));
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
            _logger.LogError(ex, "The connection monitor of {Backend} stopped unexpectedly", BackendNames.En());
        }
    }

    /// <summary>
    /// Pushes the cache / seeding settings of the plugin to TorrServer. Does nothing unless the user opted in with
    /// <see cref="PluginConfiguration.ManageTorrServerSettings"/>: a TorrServer the plugin does not own keeps its settings.
    /// </summary>
    public async Task EnsureCacheSettingsSyncedAsync(CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        // The embedded engine takes its settings from the engine settings (EngineManager); one source of truth.
        if (!config.ManageTorrServerSettings || UsesEmbeddedEngine())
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
    // playback. So it is only sent when a managed value really differs, and never twice within StuckRetryAfter for
    // the same values (a set that was not sent or not applied, a value changed by hand again): only a change of the
    // plugin's own values goes through at once. A value TorrServer does not keep is remembered per field and no
    // longer counts as a difference (see _notKept).
    private Dictionary<string, object>? _lastSent;
    private DateTime _lastSentUntilUtc;

    // The last set that may have been applied, until a cycle finds no difference: the values sent, TorrServer's
    // values of the differing fields before it, and whether the next cycle still has to tell whether it was applied
    // at all (no read-back after a 2xx, a 5xx, a timeout after sending).
    private sealed record PendingSet(Dictionary<string, object> Sent, Dictionary<string, string?> Before, bool NeedsCheck);

    private PendingSet? _pending;

    // Uncertain answers (5xx, a timeout after sending, a 2xx without read-back) after which TorrServer still showed
    // all its previous values, in a row for the same values. TorrServer may in fact apply such a set (dropping its
    // torrents) and only not keep a field, or a proxy may cut every answer: on the second time the fields count as
    // "not kept", so this costs at most two interruptions until Jellyfin restarts.
    private Dictionary<string, object>? _uncertainFor;
    private int _uncertainInARow;

    // Field -> the desired value TorrServer did not keep. It stays out of the comparison until the plugin wants
    // another value there, or TorrServer itself shows that value (then a later change by hand is corrected again).
    private readonly Dictionary<string, object> _notKept = new(StringComparer.Ordinal);

    // TorrServer moves TorrentsSavePath on its own after a set (its background ".tsc" search), possibly after the
    // read-back: for this field a later difference to the sent value also means "not kept". For every other field
    // only the read-back right after the set tells; a later difference is a change by hand.
    private const string AsyncField = "TorrentsSavePath";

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
                "TorrServer did not keep {Fields} after the settings were applied; the plugin will not apply these values again until its setting for them changes, TorrServer shows them itself, or Jellyfin restarts",
                string.Join(", ", added));
        }
    }

    private static string? Raw(JsonObject settings, string field) => settings[field]?.ToJsonString();

    // TorrServer still reports exactly its values from before the set for every field that differed.
    private static bool Unchanged(JsonObject settings, Dictionary<string, string?> before)
        => before.Count > 0 && before.All(p => string.Equals(Raw(settings, p.Key), p.Value, StringComparison.Ordinal));

    private static bool SameValues(Dictionary<string, object> a, Dictionary<string, object> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && Equals(v, p.Value));

    private void LogNotApplied(string why)
    {
        _logger.LogWarning("TorrServer did not apply the settings ({Why})", why);
        LogNoRetryBefore(_lastSentUntilUtc);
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
        foreach (var (field, value) in _notKept.ToList())
        {
            var want = desired.FirstOrDefault(p => p.Key == field);
            if ((want.Key != null && !Equals(want.Value, value)) ||
                TorrServerSettingsPlan.ValueEquals(rootObj[field], value))
            {
                // The plugin wants another value there, or TorrServer shows the value itself. A field that is only
                // missing from the desired state for a moment (an unreadable port file) stays.
                _notKept.Remove(field);
            }
        }

        var raw = TorrServerSettingsPlan.Mismatched(rootObj, desired);
        if (_pending != null)
        {
            bool SentSame(string k) => _pending.Sent.TryGetValue(k, out var sent) && desired.Any(p => p.Key == k && Equals(p.Value, sent));
            if (_pending.NeedsCheck && Unchanged(rootObj, _pending.Before))
            {
                _uncertainInARow = _uncertainFor != null && SameValues(_uncertainFor, _pending.Sent) ? _uncertainInARow + 1 : 1;
                _uncertainFor = _pending.Sent;
                if (_uncertainInARow >= 2)
                {
                    // The second uncertain attempt for the same values changed nothing either: stop sending them.
                    _logger.LogWarning(
                        "TorrServer gave no clear answer to the same settings twice and still reports its previous values for {Fields}",
                        string.Join(", ", _pending.Before.Keys));
                    MarkNotKept(_pending.Before.Keys.ToList(), desired);
                    _uncertainFor = null;
                    _uncertainInARow = 0;
                }
                else
                {
                    // Nothing of the set seems to have arrived: retried like a set that was not sent.
                    LogNotApplied("it still reports its previous values");
                }

                _pending = null;
            }
            else
            {
                if (raw.Contains(AsyncField) && SentSame(AsyncField))
                {
                    MarkNotKept(new[] { AsyncField }, desired);
                }

                _pending = _pending with { NeedsCheck = false };
            }
        }

        var mismatched = raw.Where(k => !_notKept.ContainsKey(k)).ToList();
        if (mismatched.Count == 0)
        {
            // _lastSent stays: the same values are not sent again within the hour even after this (a value changed
            // by hand again and again is corrected at most once an hour).
            _pending = null;
            _uncertainFor = null;
            _uncertainInARow = 0;
            return;
        }

        // The same values were sent less than StuckRetryAfter ago: wait. A value the plugin now wants differently
        // is not held back.
        if (_lastSent != null && now < _lastSentUntilUtc &&
            mismatched.All(k => _lastSent.TryGetValue(k, out var sent) && desired.Any(p => p.Key == k && Equals(p.Value, sent))))
        {
            return;
        }

        // What is set: every managed value except those TorrServer does not keep (it keeps its own there).
        var effective = desired.Where(p => !_notKept.ContainsKey(p.Key)).ToList();
        var before = mismatched.ToDictionary(k => k, k => Raw(rootObj, k), StringComparer.Ordinal);
        _lastSent = effective.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        _lastSentUntilUtc = now + StuckRetryAfter;
        _pending = null;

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

        var sent = false;
        try
        {
            using var setResponse = await _settingsClient.PostAsJsonAsync(
                $"{effectiveUrl}/settings",
                payload,
                cancellationToken);
            sent = true;

            var code = (int)setResponse.StatusCode;
            if (code >= 400 && code < 500)
            {
                // TorrServer refused the request: nothing was applied.
                LogNotApplied("it answered " + code);
                return;
            }

            if (code >= 500)
            {
                // It may have applied the set (and dropped its torrents) before failing: the next cycle tells.
                _pending = new PendingSet(_lastSent, before, NeedsCheck: true);
                _logger.LogWarning("TorrServer answered {Code} to the settings; the next check shows whether it applied them", code);
                return;
            }

            var after = await ReadServerSettingsAsync(effectiveUrl, cancellationToken);
            if (after == null)
            {
                // No answer right after the set (TorrServer may be restarting its client): the next cycle tells.
                _pending = new PendingSet(_lastSent, before, NeedsCheck: true);
                return;
            }

            _pending = new PendingSet(_lastSent, before, NeedsCheck: false);
            _uncertainFor = null;
            _uncertainInARow = 0;
            var still = TorrServerSettingsPlan.Mismatched(after, effective);
            if (still.Count > 0)
            {
                MarkNotKept(still, effective);
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (!sent && IsNotSent(ex))
            {
                _logger.LogWarning(ex, "The TorrServer settings could not be sent");
                LogNoRetryBefore(_lastSentUntilUtc);
                return;
            }

            // A timeout or a broken answer after the request went out: TorrServer may have applied the set.
            _pending ??= new PendingSet(_lastSent, before, NeedsCheck: true);
            _logger.LogWarning(ex, "Applying the TorrServer settings failed after the request was sent; the next check shows whether TorrServer applied them");
            return;
        }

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
            StatusMessage = $"Cannot reach {BackendNames.En()} at {RedactUrl(url)}: {DescribeFailure(ex)}";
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
            _logger.LogInformation("{Backend} at {Url} is reachable ({Version})", BackendNames.EnTitle(), RedactUrl(url), DaemonVersion);
        }
        else
        {
            _logger.LogWarning("{Backend} at {Url} is not reachable: {Reason}", BackendNames.EnTitle(), RedactUrl(url), DescribeFailure(ex));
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
