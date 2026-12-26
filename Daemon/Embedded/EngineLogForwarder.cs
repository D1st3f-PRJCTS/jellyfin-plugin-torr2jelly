using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// Copies the engine's own log file (JSON lines, rotated by the engine with rename) into Jellyfin's log. A file is
/// used instead of the process's stdout so an engine that outlives a Jellyfin restart never writes into a pipe that
/// nobody reads; the same path works for an engine the plugin started and one it picked up.
/// </summary>
public sealed class EngineLogForwarder : IDisposable
{
    private const int MaxLineChars = 4000;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger;
    private readonly string _path;
    private readonly CancellationTokenSource _cts = new();
    private long _position;

    // The first bytes of the file being followed. A rotated (new) file starts with another line (its timestamp), which
    // is how a rotation is told from growth when the new file is already longer than the old position. Creation time
    // cannot be used: without a birth time .NET reports the change time, which moves with every append.
    private byte[] _head = Array.Empty<byte>();
    private Task? _loop;
    private const int HeadBytes = 64;

    private EngineLogForwarder(ILogger logger, string path)
    {
        _logger = logger;
        _path = path;
    }

    /// <summary>Starts forwarding what is appended from now on (older lines were forwarded before, or are history).</summary>
    public static EngineLogForwarder StartAtEnd(ILogger logger, string path)
    {
        var forwarder = new EngineLogForwarder(logger, path);
        var info = new FileInfo(path);
        if (info.Exists)
        {
            forwarder._position = info.Length;
            forwarder._head = ReadHead(path);
        }

        forwarder._loop = Task.Run(() => forwarder.RunAsync(forwarder._cts.Token));
        return forwarder;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var pending = new StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, cancellationToken);
                ReadNew(pending);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // rotated or locked right now; next poll
            }
            catch (Exception ex)
            {
                // A broken logger must never stop the engine's supervision.
                try
                {
                    _logger.LogDebug(ex, "Forwarding the engine log failed");
                }
                catch
                {
                    // nothing left to report to
                }
            }
        }

        // What was read up to the stop.
        try
        {
            ReadNew(pending);
        }
        catch
        {
            // shutting down
        }
    }

    private void ReadNew(StringBuilder pending)
    {
        var info = new FileInfo(_path);
        if (!info.Exists)
        {
            return;
        }

        var head = ReadHead(_path);
        if (info.Length < _position || !SamePrefix(head, _head))
        {
            // The engine renamed the file to engine.log.1 and started a new one.
            _position = 0;
            pending.Clear();
        }

        _head = head;
        if (info.Length == _position)
        {
            return;
        }

        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(_position, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        int read;
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            _position += read;
            var n = decoder.GetChars(buffer, 0, read, chars, 0);
            for (var i = 0; i < n; i++)
            {
                var c = chars[i];
                if (c == '\n')
                {
                    Emit(pending.ToString());
                    pending.Clear();
                }
                else if (c != '\r' && pending.Length < MaxLineChars)
                {
                    pending.Append(c);
                }
            }
        }
    }

    private void Emit(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var (level, message) = Format(line);
        _logger.Log(level, "t2j-stream: {Message}", message);
    }

    /// <summary>
    /// A slog JSON line (<c>time</c>, <c>level</c>, <c>msg</c>, more fields) as a log level and one readable line:
    /// <c>msg key=value ...</c>. Anything else (a Go panic, a crash trace) is passed through, a panic as an error.
    /// </summary>
    internal static (LogLevel Level, string Message) Format(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var level = root.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.String
                        ? MapLevel(lv.GetString())
                        : LogLevel.Information;
                    var sb = new StringBuilder();
                    if (root.TryGetProperty("msg", out var msg) && msg.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(msg.GetString());
                    }

                    foreach (var property in root.EnumerateObject())
                    {
                        if (property.Name is "time" or "level" or "msg")
                        {
                            continue;
                        }

                        sb.Append(' ').Append(property.Name).Append('=');
                        sb.Append(property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.GetRawText());
                        if (sb.Length > MaxLineChars)
                        {
                            break;
                        }
                    }

                    var text = sb.ToString();
                    return (level, text.Length > MaxLineChars ? text[..MaxLineChars] : text);
                }
            }
            catch (JsonException)
            {
                // not JSON after all
            }
        }

        var isCrash = trimmed.StartsWith("panic:", StringComparison.Ordinal) ||
                      trimmed.StartsWith("fatal error:", StringComparison.Ordinal);
        return (isCrash ? LogLevel.Error : LogLevel.Information, trimmed);
    }

    internal static LogLevel MapLevel(string? level)
    {
        var l = (level ?? string.Empty).Trim().ToUpperInvariant();
        if (l.StartsWith("DEBUG", StringComparison.Ordinal)) return LogLevel.Debug;
        if (l.StartsWith("WARN", StringComparison.Ordinal)) return LogLevel.Warning;
        if (l.StartsWith("ERR", StringComparison.Ordinal)) return LogLevel.Error;
        return LogLevel.Information;
    }

    private static byte[] ReadHead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[HeadBytes];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            {
                total += read;
            }

            return buffer.AsSpan(0, total).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>Whether two file heads agree on their common length (a growing file keeps its head).</summary>
    internal static bool SamePrefix(byte[] a, byte[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        return a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, n));
    }

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // stopped
        }

        _cts.Dispose();
    }
}
