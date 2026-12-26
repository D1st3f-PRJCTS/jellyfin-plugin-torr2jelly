using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>Where the supervised engine is in its life.</summary>
public enum EngineState
{
    /// <summary>The engine is not wanted (external TorrServer, engine switched off).</summary>
    Disabled,

    /// <summary>Downloading and checking the binary.</summary>
    Installing,

    /// <summary>Process started, API not answering yet.</summary>
    Starting,

    /// <summary>Health <c>ok</c>.</summary>
    Running,

    /// <summary>Running, but health says <c>degraded</c> (e.g. the VPN tunnel is down: no swarm traffic).</summary>
    Degraded,

    /// <summary>Stopped after a failure; the next attempt is scheduled.</summary>
    Waiting,

    /// <summary>Being stopped.</summary>
    Stopping,

    /// <summary>Cannot run until something changes (no binary for the platform, a cache folder Jellyfin cleans).</summary>
    Failed
}

/// <summary>A snapshot of the supervisor for the admin page.</summary>
public sealed record EngineRuntimeStatus(
    EngineState State,
    string Message,
    int? Pid,
    bool Adopted,
    string? BinaryPath,
    string? BinaryVersion,
    bool BinaryIsManual,
    string? BundledVersion,
    string? Platform,
    EngineHealth? Health,
    DateTime? HealthCheckedUtc,
    int? LastExitCode,
    int Restarts,
    DateTime? NextAttemptUtc,
    bool RestartPending,
    string BaseUrl);

/// <summary>
/// Gets, starts and keeps the embedded engine (t2j-stream) running as a child process: the binary of this plugin
/// build (checked against its compiled-in SHA-256), launched with the plugin's config.json and token, watched through
/// <c>/t2j/health</c> and restarted with backoff. Its log goes into Jellyfin's log. It stops with Jellyfin, or, with
/// <see cref="EngineConfiguration.KeepRunningAcrossRestarts"/>, keeps running and is picked up on the next start.
/// </summary>
public sealed class EngineManager : IHostedService, IDisposable
{
    private static readonly TimeSpan HealthInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TermStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HealthyResetAfter = TimeSpan.FromMinutes(10);
    private const int MaxHealthFailures = 3;

    // 2 s, 5 s, 15 s, 30 s, 1 min, 2 min, then every 5 min.
    private static readonly TimeSpan[] Backoff =
    {
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)
    };

    private readonly ILogger<EngineManager> _logger;
    private readonly ILogger _engineLogger;
    private readonly EnginePaths _paths;
    private readonly EngineBinaryProvider _binaries;
    private readonly EngineApiClient _api;
    private readonly IApplicationPaths _appPaths;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly object _statusLock = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;

    // Owned by the supervision loop.
    private EngineInstance? _current;
    private int _healthFailures;
    private int _backoffIndex;
    private DateTime _nextAttemptUtc;
    private DateTime? _healthySinceUtc;

    // Requests from the API, consumed by the loop.
    private volatile bool _restartRequested;
    private volatile bool _forceRestart;

    // Status, under _statusLock.
    private EngineState _state = EngineState.Disabled;
    private string _message = "The embedded engine is off.";
    private EngineHealth? _health;
    private DateTime? _healthCheckedUtc;
    private int? _lastExitCode;
    private int _restarts;
    private EngineBinary? _binary;
    private bool _restartPending;

    public EngineManager(
        ILogger<EngineManager> logger,
        ILoggerFactory loggerFactory,
        EnginePaths paths,
        EngineBinaryProvider binaries,
        EngineApiClient api,
        IApplicationPaths appPaths)
    {
        _logger = logger;
        _engineLogger = loggerFactory.CreateLogger("Jellyfin.Plugin.Torr2Jelly.Engine.T2jStream");
        _paths = paths;
        _binaries = binaries;
        _api = api;
        _appPaths = appPaths;
    }

    private static EngineConfiguration CurrentSettings() =>
        (Plugin.Instance?.Configuration?.Engine ?? new EngineConfiguration()).Normalized();

    public EngineRuntimeStatus GetStatus()
    {
        var engine = CurrentSettings();
        lock (_statusLock)
        {
            var current = _current;
            return new EngineRuntimeStatus(
                _state,
                _message,
                current?.Pid,
                current?.Adopted ?? false,
                _binary?.Path ?? _binaries.InstalledAssetPath(),
                _binary?.Info.Version,
                _binary?.IsManual ?? !string.IsNullOrWhiteSpace(engine.BinaryPath),
                _binaries.BundledVersion,
                EnginePlatform.Current,
                _health,
                _healthCheckedUtc,
                _lastExitCode,
                _restarts,
                _state == EngineState.Waiting ? _nextAttemptUtc : null,
                _restartPending,
                current?.BaseUrl ?? EngineApiClient.BaseUrl(engine));
        }
    }

    /// <summary>The engine answers its API right now (running or degraded).</summary>
    public bool IsAvailable
    {
        get
        {
            lock (_statusLock)
            {
                return _current != null && _state is EngineState.Running or EngineState.Degraded;
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        // Never delays Jellyfin's start: downloading and starting the engine happen in the background.
        _loop = Task.Run(() => SuperviseAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // the loop finishes on its own
            }
        }

        var current = _current;
        if (current == null)
        {
            return;
        }

        if (CurrentSettings().KeepRunningAcrossRestarts)
        {
            // Left running; the next start picks it up through engine.json and /t2j/health.
            _logger.LogInformation("Jellyfin is stopping; the embedded engine (pid {Pid}) keeps running and will be picked up on the next start", current.Pid);
            current.Detach();
            _current = null;
            return;
        }

        try
        {
            await StopInstanceAsync(current, "Jellyfin is stopping", cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The host's shutdown timeout: the engine gets the rest from its stdin closing with Jellyfin.
            current.Detach();
        }

        _current = null;
    }

    /// <summary>
    /// Re-reads the settings now (after a save, a mode switch, start or stop). A failed engine is tried again at once:
    /// the change may be what it was waiting for.
    /// </summary>
    public void Wake()
    {
        _nextAttemptUtc = DateTime.MinValue;
        _backoffIndex = 0;
        _wake.Release();
    }

    /// <summary>
    /// Restarts the engine. Unless <paramref name="force"/>, a restart that would cut playing streams waits until
    /// none is open.
    /// </summary>
    public void RequestRestart(bool force)
    {
        _forceRestart = force;
        _restartRequested = true;
        Wake();
    }

    /// <summary>
    /// Sends the settings to the running engine (a merge-patch it applies live, without cutting streams). Settings it
    /// can only take with a restart (address, folders) restart it when no stream is open, or mark a pending restart.
    /// Returns a short description for the admin page; null when the engine does not run.
    /// </summary>
    public async Task<string?> ApplySettingsAsync(CancellationToken cancellationToken)
    {
        var engine = CurrentSettings();
        var current = _current;
        if (!engine.ShouldRun || current == null || !IsAvailable)
        {
            Wake();
            return null;
        }

        var needsRestart = !current.StartedWith(engine, _paths);
        try
        {
            var result = await _api.PatchConfigAsync(current.BaseUrl, EngineConfigBuilder.Build(engine, _paths), cancellationToken);
            needsRestart |= result.RestartRequired.Count > 0;
            if (!needsRestart)
            {
                return result.Applied.Count == 0 ? "No change." : "Applied: " + string.Join(", ", result.Applied);
            }
        }
        catch (EngineApiException ex)
        {
            _logger.LogWarning("The engine did not take the new settings: {Error}", ex.Message);
            return ex.Message;
        }

        RequestRestart(force: false);
        return "The engine restarts to apply the new address or folders (once no stream is playing).";
    }

    private async Task SuperviseAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var wait = HealthInterval;
            try
            {
                wait = await StepAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (EngineBinaryException ex)
            {
                // No point in hammering: a missing binary or checksum needs a new release or a setting.
                Fail(ex.Message, retry: true, longWait: true);
            }
            catch (EngineStartException ex)
            {
                Fail(ex.Message, retry: ex.Retry, longWait: false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The embedded engine supervisor failed");
                Fail("Unexpected error: " + ex.Message, retry: true, longWait: false);
            }

            try
            {
                await _wake.WaitAsync(wait, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One supervision step; returns how long to wait for the next one.</summary>
    private async Task<TimeSpan> StepAsync(CancellationToken cancellationToken)
    {
        var engine = CurrentSettings();

        if (!engine.ShouldRun)
        {
            if (_current != null)
            {
                await StopInstanceAsync(_current, "the embedded engine was switched off", cancellationToken);
                _current = null;
            }

            SetStatus(EngineState.Disabled, "The embedded engine is off.");
            _restartRequested = false;
            return TimeSpan.FromMinutes(1);
        }

        if (_current == null)
        {
            if (DateTime.UtcNow < _nextAttemptUtc && !_restartRequested)
            {
                return Max(_nextAttemptUtc - DateTime.UtcNow, TimeSpan.FromSeconds(1));
            }

            _restartRequested = false;
            await EnsureRunningAsync(engine, cancellationToken);
            return HealthInterval;
        }

        var current = _current;
        if (current.HasExited(out var exitCode))
        {
            _current = null;
            await current.WaitForOutputAsync(TimeSpan.FromSeconds(2));
            current.Dispose();
            lock (_statusLock)
            {
                _lastExitCode = exitCode;
                _restarts++;
            }

            var crash = current.CrashLine;
            var reason = DescribeExit(exitCode, current.LastErrorLine, engine, crash);

            // A crash is restarted on the short backoff (2 s, 5 s, ...); a bad configuration (code 2 without a crash)
            // or a port in use (4) waits long, retrying it soon changes nothing.
            Fail("The engine exited: " + reason, retry: true, longWait: crash == null && exitCode is 2 or 4);
            if (crash != null)
            {
                _logger.LogError("The embedded engine crashed ({Reason}); restarting it in {Seconds:0} s", reason, (_nextAttemptUtc - DateTime.UtcNow).TotalSeconds);
            }
            else
            {
                _logger.LogWarning("The embedded engine exited unexpectedly ({Reason})", reason);
            }

            return Max(_nextAttemptUtc - DateTime.UtcNow, TimeSpan.FromSeconds(1));
        }

        var health = await _api.GetHealthAsync(current.BaseUrl, cancellationToken);
        if (health == null)
        {
            _healthFailures++;
            if (_healthFailures >= MaxHealthFailures)
            {
                _logger.LogWarning("The embedded engine (pid {Pid}) stopped answering; restarting it", current.Pid);
                await StopInstanceAsync(current, "not answering", cancellationToken);
                _current = null;
                lock (_statusLock)
                {
                    _restarts++;
                }

                Fail("The engine stopped answering its API.", retry: true, longWait: false);
            }

            return HealthInterval;
        }

        _healthFailures = 0;
        UpdateHealth(health);

        if (_healthySinceUtc is { } since && DateTime.UtcNow - since > HealthyResetAfter)
        {
            _backoffIndex = 0;
        }

        // Address or folders changed, or a restart was asked for.
        var wantsRestart = _restartRequested || !current.StartedWith(engine, _paths);
        lock (_statusLock)
        {
            _restartPending = wantsRestart;
        }

        if (wantsRestart && (_forceRestart || health.Streams == 0))
        {
            _restartRequested = false;
            _forceRestart = false;
            _logger.LogInformation("Restarting the embedded engine (pid {Pid}) to apply its settings", current.Pid);
            await StopInstanceAsync(current, "restart", cancellationToken);
            _current = null;
            lock (_statusLock)
            {
                _restartPending = false;
            }

            await EnsureRunningAsync(engine, cancellationToken);
        }

        return HealthInterval;
    }

    private void UpdateHealth(EngineHealth health)
    {
        var state = health.Status switch
        {
            "degraded" => EngineState.Degraded,
            "starting" => EngineState.Starting,
            _ => EngineState.Running
        };

        // Stable since: the process answers (running, or degraded e.g. by a VPN tunnel that is down or a full disk).
        // After HealthyResetAfter of that the backoff starts again at 2 s, so a rare crash is restarted at once.
        if (state is EngineState.Running or EngineState.Degraded)
        {
            _healthySinceUtc ??= DateTime.UtcNow;
        }
        else
        {
            _healthySinceUtc = null;
        }

        var message = state switch
        {
            EngineState.Degraded => "Degraded: " + (string.IsNullOrWhiteSpace(health.StatusReason) ? "see the engine status" : health.StatusReason),
            EngineState.Starting => "Starting" + (string.IsNullOrWhiteSpace(health.StatusReason) ? string.Empty : ": " + health.StatusReason),
            _ => "Running"
        };

        lock (_statusLock)
        {
            var previous = _state;
            _state = state;
            _message = message;
            _health = health;
            _healthCheckedUtc = DateTime.UtcNow;
            if (previous != state && state == EngineState.Degraded)
            {
                _logger.LogWarning("The embedded engine is degraded: {Reason}", health.StatusReason ?? "unknown");
            }
            else if (previous == EngineState.Degraded && state == EngineState.Running)
            {
                _logger.LogInformation("The embedded engine is healthy again");
            }
        }
    }

    // ---- start, adopt ------------------------------------------------------------------------------------------

    private async Task EnsureRunningAsync(EngineConfiguration engine, CancellationToken cancellationToken)
    {
        var dataDir = _paths.DataDirectory(engine);
        var cacheDir = _paths.CacheDirectory(engine);
        ValidateFolders(dataDir, cacheDir);

        try
        {
            _paths.EnsureRoot();
            EnginePaths.CreatePrivateDirectory(dataDir);
            Directory.CreateDirectory(cacheDir);

            // The engine opens --log-file before anything else and exits with 2 when its folder is missing.
            EnginePaths.CreatePrivateDirectory(Path.GetDirectoryName(_paths.LogFile)!);
            _paths.GetOrCreateToken();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder that is not private, an unreadable token: the admin has to act; retrying changes nothing.
            throw new EngineStartException(ex.Message, retry: false);
        }

        SetStatus(EngineState.Installing, "Checking the engine binary");
        var binary = await _binaries.GetAsync(engine, message => SetStatus(EngineState.Installing, message), cancellationToken);
        lock (_statusLock)
        {
            _binary = binary;
        }

        if (await TryAdoptAsync(engine, binary, cancellationToken))
        {
            return;
        }

        await StartNewAsync(engine, binary, cancellationToken);
    }

    // A cache inside Jellyfin's cache folder would be emptied by Jellyfin's own clean-up task (files older than 30 days).
    private void ValidateFolders(string dataDir, string cacheDir)
    {
        foreach (var (name, dir) in new[] { ("data", dataDir), ("cache", cacheDir) })
        {
            if (!Path.IsPathRooted(dir))
            {
                throw new EngineStartException($"The engine {name} folder must be an absolute path ('{dir}').", retry: false);
            }
        }

        string? jellyfinCache = null;
        try
        {
            jellyfinCache = _appPaths.CachePath;
        }
        catch (Exception)
        {
            // an unexpected host version: nothing to compare against
        }

        if (!string.IsNullOrWhiteSpace(jellyfinCache) && IsInside(cacheDir, jellyfinCache))
        {
            throw new EngineStartException(
                $"The engine cache folder '{cacheDir}' lies inside Jellyfin's cache folder, which Jellyfin empties of files older than 30 days. Choose another folder.",
                retry: false);
        }
    }

    internal static bool IsInside(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full.Equals(parent, comparison) ||
               full.StartsWith(parent + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// Picks up an engine that is already running on this data folder (left running across a Jellyfin restart, or
    /// orphaned). Its identity is checked through <c>/t2j/health</c> against engine.json before anything is done with it.
    /// </summary>
    private async Task<bool> TryAdoptAsync(EngineConfiguration engine, EngineBinary binary, CancellationToken cancellationToken)
    {
        var state = EngineStateFile.Read(_paths.StateFile(engine));
        if (state == null || state.Pid <= 0 || !IsLoopbackListen(state.Listen))
        {
            return false;
        }

        var process = TryGetProcess(state.Pid);
        if (process == null)
        {
            return false;
        }

        var baseUrl = "http://" + state.Listen;
        var health = await _api.GetHealthAsync(baseUrl, cancellationToken);
        var isOurs = health != null && health.Pid == state.Pid &&
                     !string.IsNullOrEmpty(health.InstanceId) &&
                     string.Equals(health.InstanceId, state.InstanceId, StringComparison.Ordinal);

        if (!isOurs)
        {
            // Not answering. Only a process that really is an engine is stopped: a stale engine.json may name a pid
            // the system has since given to something else.
            if (LooksLikeEngine(process))
            {
                _logger.LogWarning("An engine (pid {Pid}) holds the data folder but does not answer; stopping it", state.Pid);
                var orphan = EngineInstance.Adopt(process, baseUrl, state.InstanceId, null, engine, _paths, EngineLogForwarder.StartAtEnd(_engineLogger, _paths.LogFile));
                await StopInstanceAsync(orphan, "not answering", cancellationToken);
            }
            else
            {
                process.Dispose();
            }

            return false;
        }

        var instance = EngineInstance.Adopt(process, baseUrl, state.InstanceId, health, engine, _paths, EngineLogForwarder.StartAtEnd(_engineLogger, _paths.LogFile));
        if (!string.Equals(health!.Version, binary.Info.Version, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "The running engine is version {Running}, this plugin brings {Expected}; replacing it", health.Version, binary.Info.Version);
            await StopInstanceAsync(instance, "replaced by another version", cancellationToken);
            return false;
        }

        _current = instance;
        _healthFailures = 0;
        UpdateHealth(health);
        _logger.LogInformation("Picked up the running embedded engine {Version} (pid {Pid}) at {Url}", health.Version, state.Pid, baseUrl);

        // The settings may have changed while Jellyfin was down.
        try
        {
            var result = await _api.PatchConfigAsync(baseUrl, EngineConfigBuilder.Build(engine, _paths), cancellationToken);
            if (result.RestartRequired.Count > 0)
            {
                _restartRequested = true;
            }
        }
        catch (EngineApiException ex)
        {
            _logger.LogWarning("Could not send the settings to the picked-up engine: {Error}", ex.Message);
        }

        return true;
    }

    private async Task StartNewAsync(EngineConfiguration engine, EngineBinary binary, CancellationToken cancellationToken)
    {
        var dataDir = _paths.DataDirectory(engine);
        var configFile = _paths.ConfigFile(engine);
        EnginePaths.WritePrivateFile(configFile, EngineConfigBuilder.WithoutNulls(EngineConfigBuilder.Build(engine, _paths)).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

        var detached = engine.KeepRunningAcrossRestarts;
        var psi = BuildStartInfo(binary.Path, engine, detached);

        SetStatus(EngineState.Starting, "Starting the engine " + binary.Info.Version);
        var forwarder = EngineLogForwarder.StartAtEnd(_engineLogger, _paths.LogFile);

        Process process;
        try
        {
            // Checked again from a handle held until the process runs: the file cannot be swapped in between.
            using (await _binaries.HoldVerifiedAsync(binary, cancellationToken))
            {
                process = Process.Start(psi) ?? throw new EngineStartException("The engine process could not be started.", retry: true);
            }
        }
        catch (Win32Exception ex)
        {
            forwarder.Dispose();
            throw new EngineStartException(EngineBinaryProvider.DescribeStartFailure(binary.Path, ex), retry: false);
        }
        catch
        {
            forwarder.Dispose();
            throw;
        }

        var instance = EngineInstance.Start(process, EngineApiClient.BaseUrl(engine), engine, _paths, forwarder, detached, _engineLogger);
        _logger.LogInformation(
            "Started the embedded engine {Version} (pid {Pid}) on {Url}, data {Data}{Detached}",
            binary.Info.Version, instance.Pid, instance.BaseUrl, dataDir, detached ? ", kept running across Jellyfin restarts" : string.Empty);

        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await Task.Delay(500, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Jellyfin stops while the engine starts: an engine meant to stop with Jellyfin ends with its stdin;
                // one meant to keep running is picked up on the next start.
                if (detached)
                {
                    instance.Detach();
                }
                else
                {
                    instance.CloseStdin();
                    instance.Dispose();
                }

                throw;
            }

            if (instance.HasExited(out var code))
            {
                await instance.WaitForOutputAsync(TimeSpan.FromSeconds(2));
                instance.Dispose();
                lock (_statusLock)
                {
                    _lastExitCode = code;
                }

                if (code == 3 && await TryAdoptAsync(engine, binary, cancellationToken))
                {
                    return;
                }

                var crash = instance.CrashLine;
                throw new EngineStartException("The engine did not start: " + DescribeExit(code, instance.LastErrorLine, engine, crash), retry: crash != null || code is not 2);
            }

            var health = await _api.GetHealthAsync(instance.BaseUrl, cancellationToken);
            if (health != null)
            {
                _current = instance;
                _healthFailures = 0;
                UpdateHealth(health);
                return;
            }
        }

        _logger.LogWarning("The embedded engine did not answer within {Seconds} s; stopping it", StartupTimeout.TotalSeconds);
        await StopInstanceAsync(instance, "did not start", cancellationToken);
        throw new EngineStartException($"The engine did not answer within {StartupTimeout.TotalSeconds:0} s.", retry: true);
    }

    internal ProcessStartInfo BuildStartInfo(string binaryPath, EngineConfiguration engine, bool detached)
    {
        var args = new List<string>
        {
            "serve",
            "--data-dir", _paths.DataDirectory(engine),
            "--cache-dir", _paths.CacheDirectory(engine),
            "--listen", EngineConfigBuilder.ListenAddress(engine),
            "--config", _paths.ConfigFile(engine),
            "--api-token-file", _paths.TokenFile,
            "--log-file", _paths.LogFile,
            "--log-level", "info"
        };

        if (!detached)
        {
            // The engine ends when its stdin closes, i.e. when Jellyfin is gone, even after a hard kill.
            args.Add("--exit-with-stdin");
        }

        string fileName = binaryPath;
        var setsid = detached ? FindSetsid() : null;
        if (setsid != null)
        {
            // Its own session: a Ctrl+C or SIGHUP sent to Jellyfin's terminal does not reach it.
            args.Insert(0, binaryPath);
            fileName = setsid;
        }

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = !detached,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _paths.DataDirectory(engine)
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        EngineProcessEnvironment.Clean(psi);
        return psi;
    }

    private static string? FindSetsid()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        foreach (var candidate in new[] { "/usr/bin/setsid", "/bin/setsid" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    // ---- stop --------------------------------------------------------------------------------------------------

    private async Task StopInstanceAsync(EngineInstance instance, string reason, CancellationToken cancellationToken)
    {
        SetStatus(EngineState.Stopping, "Stopping the engine (" + reason + ")");
        try
        {
            if (!instance.HasExited(out _))
            {
                // 1. Ask: the engine sends "stopped" to the trackers and closes its database (up to ~15 s).
                await _api.ShutdownAsync(instance.BaseUrl, cancellationToken);
                instance.CloseStdin();
                if (!await instance.WaitForExitAsync(GracefulStopTimeout, cancellationToken))
                {
                    // 2. SIGTERM (Unix), the same graceful path.
                    if (instance.SendTerminate() && await instance.WaitForExitAsync(TermStopTimeout, cancellationToken))
                    {
                        return;
                    }

                    // 3. Kill.
                    _logger.LogWarning("The embedded engine (pid {Pid}) did not stop in time; killing it", instance.Pid);
                    instance.Kill();
                    await instance.WaitForExitAsync(TermStopTimeout, cancellationToken);
                }
            }
        }
        finally
        {
            instance.Dispose();
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    private void Fail(string message, bool retry, bool longWait)
    {
        _healthySinceUtc = null;
        if (!retry)
        {
            _nextAttemptUtc = DateTime.UtcNow + TimeSpan.FromMinutes(5);
            SetStatus(EngineState.Failed, message);
            return;
        }

        var delay = longWait ? Backoff[^1] : Backoff[Math.Min(_backoffIndex, Backoff.Length - 1)];
        _backoffIndex++;
        _nextAttemptUtc = DateTime.UtcNow + delay;
        SetStatus(EngineState.Waiting, message);
    }

    private void SetStatus(EngineState state, string message)
    {
        lock (_statusLock)
        {
            _state = state;
            _message = message;
            if (state is EngineState.Disabled or EngineState.Failed or EngineState.Waiting or EngineState.Installing)
            {
                _health = null;
            }
        }
    }

    internal static string DescribeExit(int code, string? lastError, EngineConfiguration engine, string? crashLine = null)
    {
        if (!string.IsNullOrWhiteSpace(crashLine))
        {
            return "the engine crashed (" + crashLine.Trim() + ")";
        }

        var reason = code switch
        {
            0 => "exit code 0",
            2 => "invalid configuration or arguments",
            3 => "its data folder is in use by another engine",
            4 => $"port {engine.ApiPort} is already in use on 127.0.0.1; choose another engine port",
            _ => "exit code " + code
        };

        return string.IsNullOrWhiteSpace(lastError) ? reason : reason + ": " + lastError;
    }

    private static bool IsLoopbackListen(string listen) =>
        listen.StartsWith("127.0.0.1:", StringComparison.Ordinal) && int.TryParse(listen.AsSpan("127.0.0.1:".Length), out var port) && port is > 0 and <= 65535;

    private static Process? TryGetProcess(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                process.Dispose();
                return null;
            }

            return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private static bool LooksLikeEngine(Process process)
    {
        try
        {
            return process.ProcessName.Contains("t2j-stream", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private int _disposed;

    public void Dispose()
    {
        // The host can dispose a service more than once; a second Cancel on a disposed source throws.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _wake.Dispose();
    }
}

/// <summary>A failed start, with whether trying again can help.</summary>
public sealed class EngineStartException : Exception
{
    public EngineStartException(string message, bool retry)
        : base(message)
    {
        Retry = retry;
    }

    public bool Retry { get; }
}
