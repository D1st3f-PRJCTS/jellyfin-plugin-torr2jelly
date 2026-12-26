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
    private volatile string? _lastErrorLine;
    private bool _detached;
    private bool _disposed;
    private Task _drains = Task.CompletedTask;

    private EngineInstance(Process process, string baseUrl, string? instanceId, bool adopted, EngineConfiguration engine, EnginePaths paths, EngineLogForwarder? forwarder)
    {
        _process = process;
        BaseUrl = baseUrl;
        InstanceId = instanceId;
        Adopted = adopted;
        _forwarder = forwarder;
        _listen = baseUrl.StartsWith("http://", StringComparison.Ordinal) ? baseUrl["http://".Length..] : baseUrl;
        _dataDir = paths.DataDirectory(engine);
        _cacheDir = paths.CacheDirectory(engine);
        Pid = SafePid(process);
    }

    public int Pid { get; }

    public string BaseUrl { get; }

    public string? InstanceId { get; }

    /// <summary>Picked up after a restart (not started by this plugin instance).</summary>
    public bool Adopted { get; }

    /// <summary>The last line the process wrote to stderr (errors before its log file opened, e.g. a bad config).</summary>
    public string? LastErrorLine => _lastErrorLine;

    public static EngineInstance Start(Process process, string baseUrl, EngineConfiguration engine, EnginePaths paths, EngineLogForwarder forwarder, bool detached, ILogger engineLogger)
    {
        var instance = new EngineInstance(process, baseUrl, null, adopted: false, engine, paths, forwarder);

        // Drained until the end, also after the plugin let go of a detached engine: a full pipe would block it.
        instance._drains = Task.WhenAll(
            Task.Run(() => instance.DrainAsync(process.StandardError, engineLogger, isError: true)),
            Task.Run(() => instance.DrainAsync(process.StandardOutput, engineLogger, isError: false)));
        return instance;
    }

    public static EngineInstance Adopt(Process process, string baseUrl, string instanceId, EngineConfiguration engine, EnginePaths paths, EngineLogForwarder forwarder) =>
        new(process, baseUrl, instanceId, adopted: true, engine, paths, forwarder);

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
        string.Equals(_dataDir, paths.DataDirectory(engine), StringComparison.Ordinal) &&
        string.Equals(_cacheDir, paths.CacheDirectory(engine), StringComparison.Ordinal);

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

    /// <summary>Sends SIGTERM on Unix (through kill(1)); false where that is not possible.</summary>
    public bool SendTerminate()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        foreach (var kill in new[] { "/bin/kill", "/usr/bin/kill" })
        {
            if (!File.Exists(kill))
            {
                continue;
            }

            try
            {
                var psi = new ProcessStartInfo(kill) { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add("-TERM");
                psi.ArgumentList.Add(Pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var p = Process.Start(psi);
                p?.WaitForExit(2000);
                return p != null && p.HasExited && p.ExitCode == 0;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return false;
            }
        }

        return false;
    }

    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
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
