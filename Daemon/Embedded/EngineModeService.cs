using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>What switching the backend would do (or did).</summary>
public sealed class EngineModeReport
{
    public string From { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;

    public string OldStreamBase { get; set; } = string.Empty;

    public string NewStreamBase { get; set; } = string.Empty;

    /// <summary>Whether the target backend answered its torrent list.</summary>
    public bool TargetReachable { get; set; }

    /// <summary>Torrents the library's .strm files point at.</summary>
    public int LibraryTorrents { get; set; }

    /// <summary>Of those, how many the target backend does not have: they would not play after the switch.</summary>
    public int MissingInTarget { get; set; }

    /// <summary>A few of the missing hashes, for the admin to look at.</summary>
    public List<string> MissingSample { get; set; } = new();

    /// <summary>.strm files whose address is (or would be) rewritten.</summary>
    public int StrmFiles { get; set; }

    public int StrmFailed { get; set; }

    public bool Switched { get; set; }

    /// <summary>Why the switch was refused; null when it was done (or is only a preview).</summary>
    public string? Blocked { get; set; }
}

/// <summary>The switch running in the background (POST Engine/Mode answers at once; the page polls the status).</summary>
public sealed class EngineModeSwitchStatus
{
    /// <summary><c>idle</c>, <c>running</c>, <c>done</c>, <c>blocked</c> or <c>failed</c>.</summary>
    public string State { get; set; } = "idle";

    public string? Target { get; set; }

    public DateTime? StartedUtc { get; set; }

    public DateTime? FinishedUtc { get; set; }

    public EngineModeReport? Report { get; set; }

    public string? Error { get; set; }

    public EngineModeSwitchStatus Clone() => (EngineModeSwitchStatus)MemberwiseClone();
}

/// <summary>Outcome of a pass over the .strm files that brings them to the current base.</summary>
public sealed class StreamBaseStatus
{
    public string Current { get; set; } = string.Empty;

    public List<string> Previous { get; set; } = new();

    public bool Pending { get; set; }

    public DateTime? LastRunUtc { get; set; }

    public int LastRewritten { get; set; }

    public int LastFailed { get; set; }
}

/// <summary>
/// Switching between the external TorrServer and the embedded engine, which only happens on an explicit action of
/// the admin. A switch checks that the target backend answers and has the library's torrents, changes the mode, and
/// rewrites the base URL of the plugin's .strm files (the files of the category folders, exactly the set the check
/// counted; nothing is deleted). The rewrite is repeated after a few minutes and on the next start until a pass finds
/// nothing left, so an interrupted pass, or a line a sync computed with the old base just before the switch, is caught.
/// </summary>
public sealed class EngineModeService : IHostedService, IDisposable
{
    private static readonly TimeSpan StartupPassDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FollowUpPassDelay = TimeSpan.FromMinutes(10);
    private const int MissingSampleSize = 20;

    /// <summary>Why the embedded mode needs the playback routing of the plugin.</summary>
    public const string RoutingRequired =
        "The embedded engine needs 'Play TorrServer streams through Jellyfin' (Settings, playback): the .strm files then point at 127.0.0.1, which only the Jellyfin server can reach, so clients must play them through the server instead of trying the address themselves.";
    private const int MaxStrmBytes = 64 * 1024;

    private readonly ILogger<EngineModeService> _logger;
    private readonly EnginePaths _paths;
    private readonly EngineApiClient _api;
    private readonly EngineManager _engine;
    private readonly StrmEngine _strmEngine;
    private readonly ILibraryManager _libraryManager;
    private readonly TorrServerDaemonManager _daemonManager;
    private readonly StreamBaseRewriter _rewriter;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _switchLock = new();
    private EngineModeSwitchStatus _switch = new();
    private CancellationTokenSource? _cts;

    public EngineModeService(
        ILogger<EngineModeService> logger,
        EnginePaths paths,
        EngineApiClient api,
        EngineManager engine,
        StrmEngine strmEngine,
        ILibraryManager libraryManager,
        TorrServerDaemonManager daemonManager)
    {
        _logger = logger;
        _paths = paths;
        _api = api;
        _engine = engine;
        _strmEngine = strmEngine;
        _libraryManager = libraryManager;
        _daemonManager = daemonManager;
        _rewriter = new StreamBaseRewriter(logger);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        ScheduleFollowUpPass(StartupPassDelay);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        return Task.CompletedTask;
    }

    public StreamBaseStatus GetStreamBaseStatus()
    {
        var history = StreamBaseHistory.Load(_paths.StreamBaseFile);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        return new StreamBaseStatus
        {
            Current = EngineEndpoints.StreamBase(config),
            Previous = history.Previous.ToList(),
            Pending = history.Pending,
            LastRunUtc = history.LastRunUtc,
            LastRewritten = history.LastRewritten,
            LastFailed = history.LastFailed
        };
    }

    public EngineModeSwitchStatus GetSwitchStatus()
    {
        lock (_switchLock)
        {
            return _switch.Clone();
        }
    }

    /// <summary>What switching to <paramref name="target"/> would do; changes nothing.</summary>
    public async Task<EngineModeReport> PreviewAsync(string target, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var (files, failedRoots) = await ListStrmFilesAsync(cancellationToken);
        var report = await CheckTargetAsync(config, target, files, cancellationToken);

        var oldBases = new List<string> { report.OldStreamBase };
        oldBases.AddRange(StreamBaseHistory.Load(_paths.StreamBaseFile).Previous);
        var dry = await Task.Run(() => _rewriter.Rewrite(files, oldBases, report.NewStreamBase, dryRun: true, cancellationToken), cancellationToken);
        report.StrmFiles = dry.Rewritten;
        report.StrmFailed = dry.Failed + failedRoots;
        return report;
    }

    /// <summary>
    /// Starts the switch in the background; false when one is already running. Its outcome is in
    /// <see cref="GetSwitchStatus"/>.
    /// </summary>
    public bool StartSwitch(string target, bool allowMissing)
    {
        lock (_switchLock)
        {
            if (_switch.State == "running")
            {
                return false;
            }

            _switch = new EngineModeSwitchStatus { State = "running", Target = target, StartedUtc = DateTime.UtcNow };
        }

        _ = Task.Run(async () =>
        {
            EngineModeSwitchStatus result;
            try
            {
                var report = await SwitchAsync(target, allowMissing, CancellationToken.None);
                result = new EngineModeSwitchStatus
                {
                    State = report.Switched ? "done" : "blocked",
                    Target = target,
                    Report = report
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Switching the Torr2Jelly backend failed");
                result = new EngineModeSwitchStatus { State = "failed", Target = target, Error = ex.Message };
            }

            lock (_switchLock)
            {
                result.StartedUtc = _switch.StartedUtc;
                result.FinishedUtc = DateTime.UtcNow;
                _switch = result;
            }
        });

        return true;
    }

    /// <summary>
    /// Switches the backend. Refused (nothing changed) when the target does not answer, or lacks torrents of the
    /// library and <paramref name="allowMissing"/> is false.
    /// </summary>
    public async Task<EngineModeReport> SwitchAsync(string target, bool allowMissing, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("The plugin is not initialised.");

        await _gate.WaitAsync(cancellationToken);
        var switched = false;
        try
        {
            var (files, _) = await ListStrmFilesAsync(cancellationToken);
            var report = await CheckTargetAsync(plugin.Configuration, target, files, cancellationToken);
            if (report.Blocked != null)
            {
                return report;
            }

            if (string.Equals(report.From, report.To, StringComparison.Ordinal))
            {
                report.Blocked = "The plugin already uses this backend.";
                return report;
            }

            if (report.MissingInTarget > 0 && !allowMissing)
            {
                report.Blocked = $"{report.MissingInTarget} torrent(s) of the library are missing in the target backend; import them first, or confirm the switch anyway (their files stay, they just will not play).";
                return report;
            }

            // The pass is owed before the mode changes: if anything stops the switch from here on, the next pass still
            // knows the old base. (A pass while the mode is still the old one finds nothing: the old base is current.)
            var history = StreamBaseHistory.Load(_paths.StreamBaseFile);
            history.Switch(report.OldStreamBase, report.NewStreamBase, DateTime.UtcNow);
            history.Save(_paths.StreamBaseFile);

            // From here on every new .strm is written with the new base.
            await Torr2JellyApiController.SettingsLock.WaitAsync(cancellationToken);
            try
            {
                var engine = plugin.Configuration.Engine ?? new EngineConfiguration();
                engine.Mode = report.To;
                if (report.To == EngineConfiguration.ModeEmbedded)
                {
                    engine.Enabled = true;
                }

                plugin.Configuration.Engine = engine;
                plugin.SaveConfiguration();
            }
            finally
            {
                Torr2JellyApiController.SettingsLock.Release();
            }

            switched = true;
            report.Switched = true;
            _logger.LogInformation(
                "Torr2Jelly now uses the {Mode} backend ({Url}); rewriting the .strm addresses from {Old} to {New}",
                report.To == EngineConfiguration.ModeEmbedded ? "embedded engine" : "external TorrServer",
                EngineEndpoints.ApiBase(plugin.Configuration), report.OldStreamBase, report.NewStreamBase);

            var pass = await RunPassCoreAsync(cancellationToken);
            report.StrmFiles = pass?.Rewritten ?? 0;
            report.StrmFailed = pass?.Failed ?? 0;

            await _daemonManager.CheckExternalServerAsync(cancellationToken);
            return report;
        }
        finally
        {
            _gate.Release();
            if (switched)
            {
                // Also when the pass or the status check above failed: the engine follows the new mode, and the
                // follow-up pass finishes what this one could not.
                _engine.Wake();
                ScheduleFollowUpPass(FollowUpPassDelay);
            }
        }
    }

    /// <summary>
    /// After the stream base changed for another reason (the engine port of the embedded mode): records the old base
    /// and rewrites the library.
    /// </summary>
    public async Task<StreamBaseRewriteReport?> OnStreamBaseChangedAsync(string oldBase, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var history = StreamBaseHistory.Load(_paths.StreamBaseFile);
            history.Switch(oldBase, EngineEndpoints.StreamBase(config), DateTime.UtcNow);
            history.Save(_paths.StreamBaseFile);
            return await RunPassCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
            ScheduleFollowUpPass(FollowUpPassDelay);
        }
    }

    /// <summary>Brings every .strm to the current base (no-op when nothing is pending).</summary>
    public async Task<StreamBaseRewriteReport?> RunPendingPassAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await RunPassCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StreamBaseRewriteReport?> RunPassCoreAsync(CancellationToken cancellationToken)
    {
        var history = StreamBaseHistory.Load(_paths.StreamBaseFile);
        if (!history.Pending || history.Previous.Count == 0)
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var current = EngineEndpoints.StreamBase(config);
        var oldBases = history.Previous
            .Where(b => !string.Equals(StreamBaseRewriter.NormalizeBase(b), StreamBaseRewriter.NormalizeBase(current), StringComparison.OrdinalIgnoreCase))
            .ToList();

        var (files, failedRoots) = await ListStrmFilesAsync(cancellationToken);
        var report = await Task.Run(() => _rewriter.Rewrite(files, oldBases, current, dryRun: false, cancellationToken), cancellationToken);

        // A root that could not be walked to the end leaves files unvisited: the pass counts as failed, so the old base
        // stays owed and the next pass tries again.
        if (failedRoots > 0)
        {
            report = report with { Failed = report.Failed + failedRoots };
        }

        history = StreamBaseHistory.Load(_paths.StreamBaseFile);
        history.Current = StreamBaseRewriter.NormalizeBase(current);
        history.LastRunUtc = DateTime.UtcNow;
        history.LastRewritten = report.Rewritten;
        history.LastFailed = report.Failed;

        // Done once a pass after the follow-up delay finds nothing left to rewrite and nothing failed.
        var settled = history.SwitchedUtc == null || DateTime.UtcNow - history.SwitchedUtc.Value >= FollowUpPassDelay - TimeSpan.FromSeconds(30);
        if (report.Rewritten == 0 && report.Failed == 0 && settled)
        {
            history.Pending = false;
        }

        history.Save(_paths.StreamBaseFile);

        if (report.Rewritten > 0)
        {
            _logger.LogInformation(
                "Rewrote the stream address of {Count} .strm file(s) to {Base} ({Failed} failed, {Scanned} scanned); a library scan is queued",
                report.Rewritten, current, report.Failed, report.Scanned);

            // Jellyfin reads a .strm (ShortcutPath) when it refreshes the item; the changed file time makes it do so.
            _libraryManager.QueueLibraryScan();
        }
        else if (report.Failed > 0)
        {
            _logger.LogWarning("{Failed} .strm file(s) could not be rewritten to {Base}; they are tried again later", report.Failed, current);
        }

        return report;
    }

    // One chain of follow-up passes at a time: a pass after the delay, and another one later while the history says a
    // pass is still owed.
    private int _followUpActive;

    private void ScheduleFollowUpPass(TimeSpan delay)
    {
        if (Interlocked.CompareExchange(ref _followUpActive, 1, 0) != 0)
        {
            return;
        }

        RunFollowUpChain(delay);
    }

    private void RunFollowUpChain(TimeSpan delay)
    {
        var token = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            var again = false;
            try
            {
                await Task.Delay(delay, token);
                await RunPendingPassAsync(token);
                again = StreamBaseHistory.Load(_paths.StreamBaseFile).Pending;
            }
            catch (OperationCanceledException)
            {
                // shutting down
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The follow-up pass over the .strm addresses failed");
                again = !token.IsCancellationRequested;
            }
            finally
            {
                if (again)
                {
                    RunFollowUpChain(FollowUpPassDelay);
                }
                else
                {
                    Interlocked.Exchange(ref _followUpActive, 0);
                }
            }
        }, CancellationToken.None);
    }

    private async Task<EngineModeReport> CheckTargetAsync(PluginConfiguration config, string target, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var to = string.Equals(target?.Trim(), EngineConfiguration.ModeEmbedded, StringComparison.OrdinalIgnoreCase)
            ? EngineConfiguration.ModeEmbedded
            : EngineConfiguration.ModeExternal;
        var engine = (config.Engine ?? new EngineConfiguration()).Normalized();

        var report = new EngineModeReport
        {
            From = engine.Mode,
            To = to,
            OldStreamBase = EngineEndpoints.StreamBase(config),
            NewStreamBase = to == EngineConfiguration.ModeEmbedded ? EngineApiClient.BaseUrl(engine) : EngineEndpoints.ExternalStreamBase(config)
        };

        var targetApi = to == EngineConfiguration.ModeEmbedded ? EngineApiClient.BaseUrl(engine) : EngineEndpoints.ExternalApiBase(config);

        // The .strm files then name 127.0.0.1, which only the server can reach: clients must not try them directly.
        if (to == EngineConfiguration.ModeEmbedded && !config.RouteStreamsThroughJellyfin)
        {
            report.Blocked = RoutingRequired;
            return report;
        }

        if (to == EngineConfiguration.ModeEmbedded && !_engine.IsAvailable)
        {
            report.Blocked = "The embedded engine is not running. Turn it on and wait until its status says it runs.";
            return report;
        }

        var targetHashes = await _api.ListHashesAsync(targetApi, cancellationToken);
        report.TargetReachable = targetHashes != null;
        if (targetHashes == null)
        {
            report.Blocked = to == EngineConfiguration.ModeEmbedded
                ? "The embedded engine did not return its torrent list."
                : "The external TorrServer did not return its torrent list; check its URL.";
            return report;
        }

        // The torrents of exactly the files the switch rewrites.
        var library = await Task.Run(() => LibraryHashes(files), cancellationToken);
        var missing = library.Where(h => !targetHashes.Contains(h)).OrderBy(h => h, StringComparer.Ordinal).ToList();
        report.LibraryTorrents = library.Count;
        report.MissingInTarget = missing.Count;
        report.MissingSample = missing.Take(MissingSampleSize).ToList();
        return report;
    }

    private async Task<(List<string> Files, int FailedRoots)> ListStrmFilesAsync(CancellationToken cancellationToken) =>
        await Task.Run(() =>
        {
            var files = _strmEngine.ListCategoryStrmFiles(out var failedRoots);
            return (files, failedRoots);
        }, cancellationToken);

    /// <summary>The torrent hashes the given .strm files point at.</summary>
    internal static HashSet<string> LibraryHashes(IEnumerable<string> files)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > MaxStrmBytes)
                {
                    continue;
                }

                if (TorrentHash.TryExtractFromStrm(File.ReadAllText(file, Encoding.UTF8), out var hash))
                {
                    hashes.Add(hash);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // unreadable right now: neither counted nor rewritten in this pass
            }
        }

        return hashes;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _gate.Dispose();
    }
}
