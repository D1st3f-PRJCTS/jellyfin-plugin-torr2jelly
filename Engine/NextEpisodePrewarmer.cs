using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One prewarm, for the status endpoint.</summary>
public sealed class PrewarmRecordDto
{
    public string Series { get; set; } = string.Empty;
    public string Episode { get; set; } = string.Empty;
    public string? TorrentHash { get; set; }
    public DateTime StartedUtc { get; set; }
    public double Seconds { get; set; }
    public long Bytes { get; set; }

    /// <summary>done | failed | skipped.</summary>
    public string Result { get; set; } = string.Empty;
    public string? Detail { get; set; }
}

/// <summary>
/// While an episode plays, asks TorrServer for the start (and the last few MB, where MKV and MP4 keep their index) of
/// the next episode's file, so it starts at once when its turn comes. Jellyfin reports playback of every client (the
/// TV apps too) to the server, so this works wherever the user watches.
///
/// It wakes as little as possible: only after the episode has played for <see cref="PluginConfiguration.PrewarmAfterSeconds"/>
/// (a session cut short asks for nothing), only the one next file, each file at most once in
/// <see cref="Remember"/>, and at most <see cref="MaxParallel"/> at a time. The data is read through TorrServer's own
/// stream with an HTTP range, so exactly the requested amount is fetched.
/// </summary>
public sealed class NextEpisodePrewarmer : IHostedService, IDisposable
{
    public const string HttpClientName = "Torr2JellyPrewarm";
    internal const int MaxParallel = 2;
    internal static readonly TimeSpan Remember = TimeSpan.FromHours(6);
    private const long TailBytes = 8L * 1024 * 1024;
    private const int MaxRecords = 30;
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan QueueWait = TimeSpan.FromMinutes(2);
    private static readonly Regex IndexParameter = new(@"[?&]index=(\d{1,6})(?:&|$|\s)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ContentRangeTotal = new(@"/(\d+)\s*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private readonly ISessionManager _sessions;
    private readonly ILibraryManager _library;
    private readonly StrmEngine _engine;
    private readonly TorrServerDaemonManager _daemon;
    private readonly IHttpClientFactory _factory;
    private readonly ILogger<NextEpisodePrewarmer> _logger;
    private readonly SemaphoreSlim _parallel = new(MaxParallel, MaxParallel);
    private readonly ConcurrentDictionary<string, DateTime> _triggered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _warmed = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<PrewarmRecordDto> _records = new();
    private CancellationTokenSource _stop = new();

    public NextEpisodePrewarmer(ISessionManager sessions, ILibraryManager library, StrmEngine engine, TorrServerDaemonManager daemon, IHttpClientFactory factory, ILogger<NextEpisodePrewarmer> logger)
    {
        _sessions = sessions;
        _library = library;
        _engine = engine;
        _daemon = daemon;
        _factory = factory;
        _logger = logger;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        _sessions.PlaybackStart += OnPlayback;
        _sessions.PlaybackProgress += OnPlayback;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnPlayback;
        _sessions.PlaybackProgress -= OnPlayback;
        _stop.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _stop.Dispose();
        _parallel.Dispose();
    }

    /// <summary>The latest prewarms, newest first.</summary>
    public List<PrewarmRecordDto> Recent()
    {
        lock (_records)
        {
            return _records.ToList();
        }
    }

    private void OnPlayback(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            if (e.Item is not Episode episode)
            {
                return;
            }

            var position = e.PlaybackPositionTicks ?? 0;
            Trigger(episode, e.MediaSourceId, position, e.DeviceId);
        }
        catch (Exception ex)
        {
            // Playback events must never be disturbed by the plugin.
            _logger.LogDebug(ex, "Prewarm trigger failed");
        }
    }

    /// <summary>
    /// Starts the prewarm of the episode after <paramref name="episode"/> when it has played long enough and was not
    /// handled yet. Returns the task (tests wait for it), or null when nothing is started.
    /// </summary>
    internal Task? Trigger(Episode episode, string? mediaSourceId, long positionTicks, string? deviceId)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.PrewarmNextEpisodeEnabled || positionTicks < TimeSpan.FromSeconds(config.PrewarmAfterSeconds).Ticks)
        {
            return null;
        }

        // One prewarm per playing episode and device, however many progress reports follow.
        var now = Clock();
        var key = episode.Id.ToString("N") + "|" + (deviceId ?? string.Empty);
        if (_triggered.TryGetValue(key, out var at) && now - at < Remember)
        {
            return null;
        }

        _triggered[key] = now;
        Prune(_triggered, now);
        var token = _stop.Token;
        return Task.Run(() => PrewarmNextAsync(episode, mediaSourceId, config, token), token);
    }

    internal async Task PrewarmNextAsync(Episode episode, string? mediaSourceId, PluginConfiguration config, CancellationToken ct)
    {
        (string SeriesName, StrmEngine.SeriesEpisodeFile File, string Hash, int Index)? next;
        try
        {
            next = FindNext(episode, mediaSourceId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not find the episode after {Path}", episode.Path);
            return;
        }

        if (next == null)
        {
            return;
        }

        var (seriesName, file, hash, index) = next.Value;
        var record = new PrewarmRecordDto
        {
            Series = seriesName,
            Episode = $"S{file.Season:D2}E{file.Episode:D2}",
            TorrentHash = hash,
            StartedUtc = Clock()
        };

        // With its cache in memory TorrServer would only push the playing episode's data out for the next one.
        if (await UsesDiskCacheAsync(ct) == false)
        {
            record.Result = "skipped";
            record.Detail = "кеш TorrServer у пам'яті (UseDisk вимкнено)";
            Add(record);
            return;
        }

        var fileKey = hash + "|" + index.ToString(CultureInfo.InvariantCulture);
        var now = Clock();
        if (_warmed.TryGetValue(fileKey, out var warmedAt) && now - warmedAt < Remember)
        {
            return; // fetched lately: TorrServer keeps the start and the end of a file in its cache
        }

        _warmed[fileKey] = now;
        Prune(_warmed, now);

        if (!await _parallel.WaitAsync(QueueWait, ct))
        {
            // Busy with others for long: TorrServer is slow right now, and another fetch would only make it slower.
            _warmed.TryRemove(fileKey, out _);
            record.Result = "skipped";
            record.Detail = "уже прогріваються інші";
            Add(record);
            return;
        }

        var watch = Stopwatch.StartNew();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(Deadline);
            var url = $"{_daemon.GetEffectiveUrl().TrimEnd('/')}/stream?link={hash}&index={index.ToString(CultureInfo.InvariantCulture)}&play";
            var head = Math.Max(1, config.PrewarmMegabytes) * 1024L * 1024;
            var (read, total) = await ReadRangeAsync(url, 0, head - 1, deadline.Token);
            record.Bytes = read;
            if (total is { } length && length > head + TailBytes)
            {
                var (tail, _) = await ReadRangeAsync(url, length - TailBytes, length - 1, deadline.Token);
                record.Bytes += tail;
            }

            record.Result = "done";
            _logger.LogInformation("Prewarmed the next episode of '{Series}' ({Episode}): {Megabytes} MB in {Seconds:0.0} s", seriesName, record.Episode, record.Bytes / (1024 * 1024), watch.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            record.Result = "failed";
            record.Detail = "зупинено";
        }
        catch (Exception ex)
        {
            // A later playback simply starts the usual way; the file may be retried after a while.
            _warmed.TryRemove(fileKey, out _);
            record.Result = "failed";
            record.Detail = ex is OperationCanceledException ? "TorrServer не встиг за 3 хв" : ex.GetType().Name;
            _logger.LogInformation("Prewarm of the next episode of '{Series}' ({Episode}) failed ({Type})", seriesName, record.Episode, ex.GetType().Name);
        }
        finally
        {
            _parallel.Release();
            record.Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
            Add(record);
        }
    }

    /// <summary>
    /// The file of the episode after the one playing: the next episode number in the season, or the first episode of
    /// a later season, among the series' streams (placeholders never count). Of several versions, the one from the
    /// torrent playing now, else the first by name (Jellyfin's default version).
    /// </summary>
    internal (string SeriesName, StrmEngine.SeriesEpisodeFile File, string Hash, int Index)? FindNext(Episode episode, string? mediaSourceId)
    {
        var series = episode.SeriesId == Guid.Empty ? null : _library.GetItemById(episode.SeriesId);
        var dir = series?.Path;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || !_engine.IsPathInsideManagedRoots(dir))
        {
            return null;
        }

        var playingPath = episode.Path;
        if (Guid.TryParse(mediaSourceId, out var sourceId) && sourceId != episode.Id && _library.GetItemById(sourceId) is { } version && !string.IsNullOrWhiteSpace(version.Path))
        {
            playingPath = version.Path; // another version of the episode is playing
        }

        var files = _engine.ListSeriesEpisodes(dir).Where(f => f.Hash != null && !f.IsPlaceholder).ToList();
        var playing = files.FirstOrDefault(f => !string.IsNullOrEmpty(playingPath) && string.Equals(Path.GetFullPath(f.Path), Path.GetFullPath(playingPath), StringComparison.Ordinal));
        var season = playing?.Season ?? episode.ParentIndexNumber;
        var last = playing != null ? Math.Max(playing.Episode, playing.LastEpisode) : episode.IndexNumberEnd ?? episode.IndexNumber;
        if (season == null || last == null)
        {
            return null;
        }

        var next = files
            .Where(f => f.Season > 0 && (f.Season > season || (f.Season == season && f.Episode > last)))
            .OrderBy(f => f.Season)
            .ThenBy(f => f.Episode)
            .ToList();
        if (next.Count == 0)
        {
            return null;
        }

        var first = next[0];
        var file = next.Where(f => f.Season == first.Season && f.Episode == first.Episode)
            .OrderByDescending(f => playing != null && TorrentHash.Equal(f.Hash, playing.Hash))
            .ThenBy(f => Path.GetFileName(f.Path), StringComparer.Ordinal)
            .First();

        var text = File.ReadAllText(file.Path);
        var match = IndexParameter.Match(text);
        if (!TorrentHash.TryExtractFromStrm(text, out var hash) || !match.Success)
        {
            return null;
        }

        return (series!.Name ?? Path.GetFileName(dir), file, TorrentHash.Normalize(hash), int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    private static readonly TimeSpan SettingsFor = TimeSpan.FromMinutes(10);
    private (DateTime At, bool? UseDisk) _diskCache = (DateTime.MinValue, null);

    /// <summary>TorrServer's own <c>UseDisk</c> (it turns it off by itself without a cache path); null when it cannot be read.</summary>
    internal async Task<bool?> UsesDiskCacheAsync(CancellationToken ct)
    {
        var now = Clock();
        if (now - _diskCache.At < SettingsFor)
        {
            return _diskCache.UseDisk;
        }

        bool? useDisk = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var client = _factory.CreateClient(HttpClientName);
            using var response = await client.PostAsync(
                $"{_daemon.GetEffectiveUrl().TrimEnd('/')}/settings",
                new StringContent("{\"action\":\"get\"}", System.Text.Encoding.UTF8, "application/json"),
                timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("UseDisk", out var value) && value.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                {
                    useDisk = value.GetBoolean();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not read TorrServer's settings ({Type})", ex.GetType().Name);
        }

        _diskCache = (now, useDisk);
        return useDisk;
    }

    /// <summary>Reads (and drops) bytes <paramref name="from"/>..<paramref name="to"/>; returns how many and the file's length when the server said.</summary>
    private async Task<(long Read, long? Total)> ReadRangeAsync(string url, long from, long to, CancellationToken ct)
    {
        using var client = _factory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(from, to);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentRange?.Length;
        if (total == null && response.Content.Headers.TryGetValues("Content-Range", out var values))
        {
            var match = ContentRangeTotal.Match(values.FirstOrDefault() ?? string.Empty);
            total = match.Success ? long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }

        // A server that ignores the range answers 200 with the whole file: still read no more than asked.
        var wanted = to - from + 1;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long read = 0;
        while (read < wanted)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, wanted - read)), ct);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return (read, total);
    }

    private void Add(PrewarmRecordDto record)
    {
        lock (_records)
        {
            _records.AddFirst(record);
            while (_records.Count > MaxRecords)
            {
                _records.RemoveLast();
            }
        }
    }

    private static void Prune(ConcurrentDictionary<string, DateTime> map, DateTime now)
    {
        if (map.Count < 256)
        {
            return;
        }

        foreach (var (key, at) in map.ToArray())
        {
            if (now - at >= Remember)
            {
                map.TryRemove(key, out _);
            }
        }
    }
}
