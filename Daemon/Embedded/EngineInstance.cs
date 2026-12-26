using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>One engine process: started by this plugin, or picked up after a Jellyfin restart.</summary>
internal sealed class EngineInstance : IDisposable
{
    private readonly Process _process;
    private readonly EngineLogForwarder? _forwarder;
    private readonly string _listen;
    private readonly string _dataDir;
    private readonly string _cacheDir;

    // When the process started, to tell it from a later process that got the same pid.
    private readonly DateTime? _startTime;
    private volatile string? _lastErrorLine;
    private volatile string? _crashLine;
    private volatile bool _sawGoroutineDump;
    private bool _detached;
    private bool _disposed;
    private Task _drains = Task.CompletedTask;

    private EngineInstance(Process process, string baseUrl, string? instanceId, bool adopted, bool detached, string dataDir, string cacheDir, EngineLogForwarder? forwarder)
    {
        _process = process;
        BaseUrl = baseUrl;
        InstanceId = instanceId;
        Adopted = adopted;
        Detached = detached;
        _forwarder = forwarder;
        _listen = baseUrl.StartsWith("http://", StringComparison.Ordinal) ? baseUrl["http://".Length..] : baseUrl;
        _dataDir = dataDir;
        _cacheDir = cacheDir;
        Pid = SafePid(process);
        _startTime = SafeStartTime(process);
    }

    public int Pid { get; }

    public string BaseUrl { get; }

    public string? InstanceId { get; }

    /// <summary>Picked up after a restart (not started by this plugin instance).</summary>
    public bool Adopted { get; }

    /// <summary>
    /// Runs without --exit-with-stdin (kept running across Jellyfin restarts). A picked-up engine counts as detached:
    /// it outlived the plugin instance that started it.
    /// </summary>
    public bool Detached { get; }

    /// <summary>The last line the process wrote to stderr (errors before its log file opened, e.g. a bad config).</summary>
    public string? LastErrorLine => _lastErrorLine;

    /// <summary>
    /// The first line of a Go crash (<c>panic: …</c> or <c>fatal error: …</c>) the process wrote to stderr, or null.
    /// A Go panic exits with code 2, like a bad configuration; this tells the two apart.
    /// </summary>
    public string? CrashLine => _crashLine ?? (_sawGoroutineDump ? _lastErrorLine : null);

    public static EngineInstance Start(Process process, string baseUrl, EngineConfiguration engine, EnginePaths paths, EngineLogForwarder forwarder, bool detached, ILogger engineLogger)
    {
        var instance = new EngineInstance(process, baseUrl, null, adopted: false, detached, paths.DataDirectory(engine), paths.CacheDirectory(engine), forwarder);

        // Drained until the end, also after the plugin let go of a detached engine: a full pipe would block it.
        instance._drains = Task.WhenAll(
            Task.Run(() => instance.DrainAsync(process.StandardError, engineLogger, isError: true)),
            Task.Run(() => instance.DrainAsync(process.StandardOutput, engineLogger, isError: false)));
        return instance;
    }

    /// <summary>
    /// An engine found running. Its folders are the ones it reports (<c>data_dir</c>, <c>cache_dir</c> of its health),
    /// not the current settings, so a change made while Jellyfin was down still restarts it.
    /// </summary>
    public static EngineInstance Adopt(Process process, string baseUrl, string instanceId, EngineHealth? health, EngineConfiguration engine, EnginePaths paths, EngineLogForwarder forwarder) =>
        new(process, baseUrl, instanceId, adopted: true, detached: true,
            string.IsNullOrWhiteSpace(health?.DataDir) ? paths.DataDirectory(engine) : health!.DataDir!,
            string.IsNullOrWhiteSpace(health?.CacheDir) ? paths.CacheDirectory(engine) : health!.CacheDir!,
            forwarder);

    private async Task DrainAsync(StreamReader reader, ILogger logger, bool isError)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var text = line.Length > 2000 ? line[..2000] : line;
                if (isError)
                {
                    _lastErrorLine = text;
                    switch (EngineCrash.Classify(text))
                    {
                        case EngineCrash.Line.Start:
                            _crashLine ??= text.Trim();
                            break;
                        case EngineCrash.Line.GoroutineDump:
                            _sawGoroutineDump = true;
                            break;
                    }
                }

                try
                {
                    logger.Log(isError ? LogLevel.Warning : LogLevel.Information, "t2j-stream: {Message}", text);
                }
                catch
                {
                    // the logger of a stopped host; keep draining
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // process gone
        }
    }

    /// <summary>
    /// Waits until stdout and stderr of an exited process are read to the end, so <see cref="LastErrorLine"/> holds the
    /// reason it gave (the process may exit before its last line is read).
    /// </summary>
    public async Task WaitForOutputAsync(TimeSpan timeout)
    {
        try
        {
            await _drains.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            // whatever was read so far
        }
    }

    /// <summary>Whether the engine was started with this address and these folders (otherwise it needs a restart).</summary>
    public bool StartedWith(EngineConfiguration engine, EnginePaths paths) =>
        string.Equals(_listen, EngineConfigBuilder.ListenAddress(engine), StringComparison.Ordinal) &&
        SamePath(_dataDir, paths.DataDirectory(engine)) &&
        SamePath(_cacheDir, paths.CacheDirectory(engine)) &&
        Detached == engine.KeepRunningAcrossRestarts;

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(a, b, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Whether the pid still names the process this instance was made for (and not a later one that got the pid).
    /// A child of this plugin: as long as it has not exited. A picked-up engine: its start time is unchanged, or,
    /// where that cannot be read, its name is still the engine's.
    /// </summary>
    public bool IsSameProcess()
    {
        try
        {
            _process.Refresh();
            if (_process.HasExited)
            {
                return false;
            }

            // A child this plugin started: .NET tracks its exit itself, and a clock jump must not block the signal.
            if (!Adopted)
            {
                return true;
            }

            if (_startTime is { } started)
            {
                return SafeStartTime(_process) == started;
            }

            return _process.ProcessName.Contains("t2j-stream", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    public bool HasExited(out int exitCode)
    {
        exitCode = 0;
        try
        {
            if (!_process.HasExited)
            {
                return false;
            }

            exitCode = Adopted ? -1 : _process.ExitCode;
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (Win32Exception)
        {
            // no access to the process (adopted under another user): judge by the API instead
            return false;
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await _process.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return true;
        }
    }

    /// <summary>Closes the engine's stdin (the engine started with --exit-with-stdin then shuts down).</summary>
    public void CloseStdin()
    {
        if (Adopted)
        {
            return;
        }

        try
        {
            if (_process.StartInfo.RedirectStandardInput)
            {
                _process.StandardInput.Close();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // already closed
        }
    }

    /// <summary>Sends SIGTERM on Unix (kill(2)); false where that is not possible, or when the pid now names another process.</summary>
    public bool SendTerminate()
    {
        if (OperatingSystem.IsWindows() || !IsSameProcess())
        {
            return false;
        }

        return UnixSignal.Terminate(Pid);
    }

    /// <summary>Kills the process itself (not its tree), and only when the pid still names it.</summary>
    public void Kill()
    {
        if (!IsSameProcess())
        {
            return;
        }

        try
        {
            _process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // gone already
        }
    }

    /// <summary>Lets go of the process without stopping it (kept running across a Jellyfin restart).</summary>
    public void Detach()
    {
        _detached = true;
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _forwarder?.Dispose();

        // A detached engine keeps its pipes: closing stdin would end an engine started with --exit-with-stdin, and the
        // drains go on until the process ends.
        if (!_detached)
        {
            _process.Dispose();
        }
    }

    private static DateTime? SafeStartTime(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static int SafePid(Process process)
    {
        try
        {
            return process.Id;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }
}
