using System.Collections.Concurrent;
using System.Threading.Channels;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;

/// <summary>What happened. Each kind has its own switch in the settings (see <see cref="Notifier.IsWanted"/>).</summary>
public enum NotificationKind
{
    EpisodeAdded,
    PlaceholderFilled,
    AudioVersionAdded,

    /// <summary>A stale torrent was replaced, given a version, or its dead old version removed.</summary>
    StaleReplaced,

    /// <summary>A stale torrent has no replacement (or only a worse one).</summary>
    StaleAttention,
    RequestReady,
    RequestNotFound,
    NewRequest,
    Failure,
    Recovery,
    Test
}

/// <summary>
/// One message. <paramref name="DedupKey"/>: a message with the same key is sent at most once per
/// <see cref="Notifier.DedupWindow"/> (a failure that lasts is said once, not every minute).
/// </summary>
public sealed record Notification(NotificationKind Kind, string Text, string? DedupKey = null);

/// <summary>A way to reach the user. Telegram today; another messenger is one more implementation.</summary>
public interface INotificationChannel
{
    string Name { get; }

    bool IsConfigured(PluginConfiguration config);

    /// <summary>Sends one message; returns null when it was delivered, otherwise a short code (never a secret).</summary>
    Task<string?> SendAsync(Notification notification, PluginConfiguration config, CancellationToken ct);
}

/// <summary>
/// Sends the plugin's notifications in the background, so the work that produced one (a scheduled task, a library
/// change) never waits for a messenger or fails with it. Nothing is sent until a channel is configured.
/// </summary>
public sealed class Notifier : IHostedService, IDisposable
{
    internal static readonly TimeSpan DedupWindow = TimeSpan.FromHours(6);
    private const int MaxQueued = 100;
    private const int MaxTextLength = 3500; // Telegram's limit is 4096

    private readonly IReadOnlyList<INotificationChannel> _channels;
    private readonly ILogger<Notifier> _logger;
    private readonly Channel<Notification> _queue = Channel.CreateBounded<Notification>(new BoundedChannelOptions(MaxQueued) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly ConcurrentDictionary<string, DateTime> _sentKeys = new(StringComparer.Ordinal);
    private CancellationTokenSource? _stop;
    private Task? _worker;

    public Notifier(IEnumerable<INotificationChannel> channels, ILogger<Notifier> logger)
    {
        _channels = channels.ToList();
        _logger = logger;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Pause between two messages (messenger rate limits).</summary>
    internal TimeSpan SendGap { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>What was handed to the channels (tests).</summary>
    internal List<Notification> Sent { get; } = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        _worker = Task.Run(() => RunAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        _stop?.Cancel();
        if (_worker != null)
        {
            try
            {
                await _worker.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
            }
        }
    }

    public void Dispose() => _stop?.Dispose();

    /// <summary>True when a channel is configured and the user wants this kind of message.</summary>
    public bool IsWanted(NotificationKind kind, PluginConfiguration? config = null)
    {
        config ??= Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!_channels.Any(c => c.IsConfigured(config)))
        {
            return false;
        }

        return kind switch
        {
            NotificationKind.EpisodeAdded => config.NotifyNewEpisodes,
            NotificationKind.PlaceholderFilled => config.NotifyPlaceholderFilled,
            NotificationKind.AudioVersionAdded => config.NotifyAudioUpgrade,
            NotificationKind.StaleReplaced or NotificationKind.StaleAttention => config.NotifyStaleReleases,
            NotificationKind.RequestReady or NotificationKind.RequestNotFound or NotificationKind.NewRequest => config.NotifyRequests,
            NotificationKind.Failure or NotificationKind.Recovery => config.NotifyFailures,
            _ => true
        };
    }

    /// <summary>Queues a message; returns at once. Dropped when nobody wants it or it was said recently.</summary>
    public void Publish(NotificationKind kind, string text, string? dedupKey = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text) || !IsWanted(kind))
            {
                return;
            }

            if (dedupKey != null)
            {
                var now = Clock();
                if (_sentKeys.TryGetValue(dedupKey, out var at) && now - at < DedupWindow)
                {
                    return;
                }

                _sentKeys[dedupKey] = now;
                foreach (var (key, when) in _sentKeys.ToArray())
                {
                    if (now - when >= DedupWindow)
                    {
                        _sentKeys.TryRemove(key, out _);
                    }
                }
            }

            _queue.Writer.TryWrite(new Notification(kind, Trim(text), dedupKey));
        }
        catch (Exception ex)
        {
            // A notification is never worth failing the work that produced it.
            _logger.LogDebug(ex, "Could not queue a notification");
        }
    }

    /// <summary>Forgets that a message with <paramref name="dedupKey"/> was sent (the problem it reported is over).</summary>
    public void Forget(string dedupKey) => _sentKeys.TryRemove(dedupKey, out _);

    /// <summary>
    /// Sends a test message right away through every configured channel; null when delivered, otherwise a code:
    /// not_configured, unauthorized, chat_not_found, failed.
    /// </summary>
    public async Task<string?> SendTestAsync(CancellationToken ct)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var channels = _channels.Where(c => c.IsConfigured(config)).ToList();
        if (channels.Count == 0)
        {
            return "not_configured";
        }

        string? error = null;
        foreach (var channel in channels)
        {
            error ??= await channel.SendAsync(new Notification(NotificationKind.Test, "✅ Torr2Jelly: тестове повідомлення. Сповіщення працюють."), config, ct);
        }

        return error;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var notification in _queue.Reader.ReadAllAsync(ct))
            {
                var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
                foreach (var channel in _channels.Where(c => c.IsConfigured(config)))
                {
                    try
                    {
                        lock (Sent)
                        {
                            if (Sent.Count < 1000) Sent.Add(notification);
                        }

                        var error = await channel.SendAsync(notification, config, ct);
                        if (error != null)
                        {
                            _logger.LogWarning("The {Channel} notification was not delivered ({Code})", channel.Name, error);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("The {Channel} notification failed ({Type})", channel.Name, ex.GetType().Name);
                    }
                }

                if (SendGap > TimeSpan.Zero)
                {
                    await Task.Delay(SendGap, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static string Trim(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "…";
}
