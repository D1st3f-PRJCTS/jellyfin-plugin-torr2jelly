using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>Counts of one backfill run of <see cref="MediaProbeService.RunBackfillAsync"/>.</summary>
public sealed class MediaProbeReport
{
    public int Files { get; set; }

    public int Probed { get; set; }

    public int FromLibrary { get; set; }

    public int NfoUpdated { get; set; }

    public int Failed { get; set; }

    public int TorrentsWoken { get; set; }

    public int Remaining { get; set; }
}

/// <summary>
/// Gets the duration and the tracks of TorrServer .strm items into Jellyfin before anyone plays them.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin does not probe a .strm during a library scan; it probes one only when it is played
/// (MediaSourceManager.GetPlaybackMediaSources: a refresh with <c>EnableRemoteContentProbe</c>, ffprobe on the stream
/// URL). Until then the item has no runtime and no audio or subtitle tracks. This service runs that same refresh
/// earlier: Jellyfin's own ffprobe reads the header through TorrServer and stores the tracks (languages, codecs,
/// HDR/DV) in its database, which is the only place clients read them from; an NFO cannot carry them
/// (see <see cref="StreamDetailsNfo"/>). The result is also kept by file (<see cref="MediaProbeCache"/>) and written into
/// the NFO.
/// </para>
/// <para>
/// Every probe opens the stream, so for a torrent TorrServer has closed it is a wake-up (peers, trackers, an hour of
/// activity). Two rules keep that in check: a new .strm is probed only while its torrent is active anyway (just added),
/// and older items are probed only by the scheduled backfill, which wakes at most
/// <see cref="PluginConfiguration.ProbeBackfillMaxTorrents"/> torrents per run. Items Jellyfin has already probed (they
/// were played) and files with a cached result need no probe at all.
/// </para>
/// </remarks>
public sealed class MediaProbeService : IHostedService, IDisposable
{
    private static readonly Regex IndexParameter = new(@"[?&]index=(\d{1,6})(?=[&#\s]|$)", RegexOptions.Compiled);
    private static readonly MethodInfo? GetMediaStreamsMethod = typeof(BaseItem).GetMethod("GetMediaStreams", Type.EmptyTypes);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);
    // Leaves time for the refresh Jellyfin itself queues for a new item, so the two rarely overlap.
    private static readonly TimeSpan AfterItemAdded = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WithoutItemAdded = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan TorrentListMaxAge = TimeSpan.FromSeconds(20);

    private readonly ILogger<MediaProbeService> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly StrmEngine _engine;
    private readonly TorrClientService _torrClient;
    private readonly MediaProbeCache _cache;

    private readonly ConcurrentDictionary<string, PendingProbe> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sweepGate = new(1, 1);
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private Timer? _timer;
    private Dictionary<string, int>? _torrentStats;
    private DateTime _torrentStatsAtUtc;

    public MediaProbeService(
        ILogger<MediaProbeService> logger,
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        StrmEngine engine,
        TorrClientService torrClient,
        MediaProbeCache cache)
    {
        _logger = logger;
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _engine = engine;
        _torrClient = torrClient;
        _cache = cache;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _engine.PathChanged += OnPathChanged;
        _libraryManager.ItemAdded += OnItemAdded;
        _timer = new Timer(_ => _ = SweepAsync(), null, SweepInterval, SweepInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _engine.PathChanged -= OnPathChanged;
        _libraryManager.ItemAdded -= OnItemAdded;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _stopping.Dispose();
        _sweepGate.Dispose();
        _probeGate.Dispose();
    }

    /// <summary>Reads the torrent hash and TorrServer file index from the content of a .strm written by the plugin.</summary>
    public static bool TryParseStream(string? strmContent, out string hash, out int fileIndex)
    {
        fileIndex = -1;
        if (!TorrentHash.TryExtractFromStrm(strmContent, out hash))
        {
            return false;
        }

        var match = IndexParameter.Match(strmContent!);
        return match.Success && int.TryParse(match.Groups[1].Value, out fileIndex) && fileIndex >= 0;
    }

    /// <summary>TorrServer stat values of a torrent that is open right now: added, getting info, preload, working.</summary>
    public static bool IsActiveStat(int stat) => stat is >= 0 and <= 3;

    /// <summary>The probe result of what Jellyfin knows about the item (after a probe or an earlier playback), or null.</summary>
    internal static MediaProbeResult? BuildFromItem(BaseItem item)
    {
        var streams = GetStreams(item);
        var video = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video && !s.IsExternal);
        var ticks = item.RunTimeTicks;
        if (video == null && ticks is not > 0)
        {
            return null;
        }

        var result = new MediaProbeResult
        {
            DurationSeconds = ticks is > 0 ? ticks.Value / TimeSpan.TicksPerSecond : null,
            Container = string.IsNullOrWhiteSpace(item.Container) ? null : item.Container,
            ProbedUtc = DateTime.UtcNow
        };

        if (video != null)
        {
            result.Video = new ProbeVideoTrack
            {
                Codec = video.Codec,
                Width = video.Width,
                Height = video.Height,
                AspectRatio = video.AspectRatio,
                FrameRate = video.AverageFrameRate ?? video.RealFrameRate,
                BitRate = video.BitRate,
                Interlaced = video.IsInterlaced,
                Hdr = MapHdr(ReadEnumName(video, "VideoRangeType")),
                DvProfile = video.DvProfile
            };
        }

        foreach (var audio in streams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal))
        {
            result.Audio.Add(new ProbeAudioTrack
            {
                Codec = audio.Codec,
                Language = audio.Language,
                Title = audio.Title,
                Channels = audio.Channels,
                SampleRate = audio.SampleRate,
                IsDefault = audio.IsDefault,
                IsForced = audio.IsForced
            });
        }

        foreach (var subtitle in streams.Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal))
        {
            result.Subtitles.Add(new ProbeSubtitleTrack
            {
                Codec = subtitle.Codec,
                Language = subtitle.Language,
                Title = subtitle.Title,
                IsDefault = subtitle.IsDefault,
                IsForced = subtitle.IsForced
            });
        }

        return result;
    }

    /// <summary>Kodi's hdrtype for Jellyfin's VideoRangeType name; null for SDR and unknown.</summary>
    internal static string? MapHdr(string? videoRangeType)
    {
        if (string.IsNullOrEmpty(videoRangeType))
        {
            return null;
        }

        if (videoRangeType.StartsWith("DOVI", StringComparison.OrdinalIgnoreCase))
        {
            return "dolbyvision";
        }

        if (videoRangeType.StartsWith("HDR10", StringComparison.OrdinalIgnoreCase))
        {
            return "hdr10";
        }

        return videoRangeType.Equals("HLG", StringComparison.OrdinalIgnoreCase) ? "hlg" : null;
    }

    /// <summary>True when Jellyfin has a video track for the item, i.e. it was probed already.</summary>
    internal static bool HasVideoStream(BaseItem item)
        => GetStreams(item).Any(s => s.Type == MediaStreamType.Video && !s.IsExternal);

    /// <summary>
    /// Fills in what is missing for a bounded number of existing items: NFOs from cached or already known results
    /// (no torrent is touched), then Jellyfin probes, torrents TorrServer has open first, then at most
    /// <paramref name="maxTorrents"/> others, <paramref name="maxFiles"/> probes in all.
    /// </summary>
    public async Task<MediaProbeReport> RunBackfillAsync(int maxTorrents, int maxFiles, IProgress<double>? progress, CancellationToken ct)
    {
        var report = new MediaProbeReport();
        var index = _engine.BuildStrmIndex();
        var stats = await GetTorrentStatsAsync(ct, force: true);
        var candidates = new List<Candidate>();

        foreach (var (hash, paths) in index)
        {
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryParseStream(ReadStrm(path), out var fileHash, out var fileIndex) || _libraryManager.FindByPath(path, false) is not { } item)
                {
                    continue;
                }

                report.Files++;
                var probedBefore = HasVideoStream(item);
                var cached = _cache.Get(fileHash, fileIndex);
                if (cached == null && probedBefore && BuildFromItem(item) is { } known)
                {
                    _cache.Set(fileHash, fileIndex, known);
                    cached = known;
                    report.FromLibrary++;
                }

                if (cached != null && await ApplyToNfoAsync(path, item, cached, ct))
                {
                    report.NfoUpdated++;
                }

                if (!probedBefore)
                {
                    candidates.Add(new Candidate(fileHash, fileIndex, path, item.DateCreated));
                }
            }
        }

        var active = stats == null
            ? new List<IGrouping<string, Candidate>>()
            : candidates.GroupBy(c => c.Hash).Where(g => stats.TryGetValue(g.Key, out var s) && IsActiveStat(s)).ToList();

        // An unreachable TorrServer wakes nothing: it would only fail every probe.
        var inactive = stats == null
            ? new List<IGrouping<string, Candidate>>()
            : candidates.GroupBy(c => c.Hash)
                .Where(g => stats.ContainsKey(g.Key) && !IsActiveStat(stats[g.Key]))
                .OrderByDescending(g => g.Max(c => c.Created))
                .Take(Math.Max(0, maxTorrents))
                .ToList();

        var chosen = active.Concat(inactive).SelectMany(g => g.OrderBy(c => c.Path, StringComparer.Ordinal)).Take(Math.Max(0, maxFiles)).ToList();
        report.TorrentsWoken = chosen.Select(c => c.Hash).Distinct().Count(h => inactive.Any(g => g.Key == h));
        report.Remaining = candidates.Count - chosen.Count;

        for (var i = 0; i < chosen.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(100.0 * i / chosen.Count);
            var c = chosen[i];
            var item = _libraryManager.FindByPath(c.Path, false);
            if (item == null)
            {
                continue;
            }

            var result = await ProbeWithJellyfinAsync(item, c.Hash, c.Index, ct);
            if (result == null)
            {
                report.Failed++;
                continue;
            }

            report.Probed++;
            if (await ApplyToNfoAsync(c.Path, item, result, ct))
            {
                report.NfoUpdated++;
            }
        }

        progress?.Report(100);
        return report;
    }

    // ------------------------------------------------------------------------------------------------------------
    // On add
    // ------------------------------------------------------------------------------------------------------------

    private void OnPathChanged(string folderPath)
    {
        if (!Config.ProbeStreamsOnAdd || string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        // Called with the engine's file lock held: collect the files off that path.
        _ = Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(folderPath))
                {
                    return;
                }

                var now = DateTime.UtcNow;
                foreach (var strm in Directory.EnumerateFiles(folderPath, "*.strm", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }))
                {
                    if (TryParseStream(ReadStrm(strm), out var hash, out var fileIndex))
                    {
                        _pending.AddOrUpdate(strm, _ => new PendingProbe(hash, fileIndex, now), (_, old) => old with { Hash = hash, Index = fileIndex });
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not collect .strm files to probe in {Folder}", folderPath);
            }
        });
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        var path = e.Item?.Path;
        if (path != null && _pending.TryGetValue(path, out var pending) && pending.ItemSeenUtc == null)
        {
            _pending[path] = pending with { ItemSeenUtc = DateTime.UtcNow };
        }
    }

    private async Task SweepAsync()
    {
        if (_pending.IsEmpty || !await _sweepGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            var ct = _stopping.Token;
            var now = DateTime.UtcNow;
            foreach (var (path, pending) in _pending.ToArray())
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (now - pending.CreatedUtc > PendingLifetime || !File.Exists(path))
                {
                    _pending.TryRemove(path, out _);
                    continue;
                }

                var due = pending.ItemSeenUtc is { } seen ? now - seen >= AfterItemAdded : now - pending.CreatedUtc >= WithoutItemAdded;
                if (!due || _libraryManager.FindByPath(path, false) is not { } item)
                {
                    continue;
                }

                _pending.TryRemove(path, out _);
                await ProcessNewAsync(path, item, pending, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Probing new .strm files failed");
        }
        finally
        {
            _sweepGate.Release();
        }
    }

    private async Task ProcessNewAsync(string path, BaseItem item, PendingProbe pending, CancellationToken ct)
    {
        var result = _cache.Get(pending.Hash, pending.Index);
        if (HasVideoStream(item))
        {
            // Jellyfin knows the item already (played before, or the file was only rewritten).
            if (result == null && BuildFromItem(item) is { } known)
            {
                _cache.Set(pending.Hash, pending.Index, known);
                result = known;
            }
        }
        else
        {
            var stats = await GetTorrentStatsAsync(ct, force: false);
            if (stats != null && stats.TryGetValue(pending.Hash, out var stat) && IsActiveStat(stat))
            {
                result = await ProbeWithJellyfinAsync(item, pending.Hash, pending.Index, ct) ?? result;
            }
            else
            {
                _logger.LogDebug("Not probing {Path}: torrent {Hash} is not active (left to the backfill task)", path, pending.Hash);
            }
        }

        if (result != null)
        {
            await ApplyToNfoAsync(path, item, result, ct);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Probe, NFO
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Jellyfin's own probe of the item (the refresh it runs when a .strm is played), then the cached result.</summary>
    private async Task<MediaProbeResult?> ProbeWithJellyfinAsync(BaseItem item, string hash, int fileIndex, CancellationToken ct)
    {
        await _probeGate.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProbeTimeout);
            var started = DateTime.UtcNow;
            await item.RefreshMetadata(
                new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    EnableRemoteContentProbe = true,
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh
                },
                timeout.Token);

            // RefreshMetadata updates this instance; reload in case the library hands out another one.
            var refreshed = _libraryManager.GetItemById(item.Id) ?? item;
            var result = HasVideoStream(refreshed) ? BuildFromItem(refreshed) : null;
            if (result == null)
            {
                _logger.LogInformation("Probe of {Path} gave no video track", item.Path);
                return null;
            }

            _cache.Set(hash, fileIndex, result);
            _logger.LogInformation(
                "Probed {Path} in {Seconds:0.0} s: {Duration} s, {Video}, audio {Audio}, subtitles {Subtitles}",
                item.Path,
                (DateTime.UtcNow - started).TotalSeconds,
                result.DurationSeconds,
                result.Video == null ? "no video" : $"{result.Video.Codec} {result.Video.Width}x{result.Video.Height} {result.Video.Hdr ?? "sdr"}",
                string.Join(",", result.Audio.Select(a => a.Language ?? "und")),
                string.Join(",", result.Subtitles.Select(s => s.Language ?? "und")));
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Probe of {Path} timed out after {Minutes} min", item.Path, ProbeTimeout.TotalMinutes);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Probe of {Path} failed", item.Path);
            return null;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    /// <summary>Writes the result into the NFO(s) Jellyfin reads for the .strm (see <see cref="StreamDetailsNfo.ResolveTargets"/>).</summary>
    private async Task<bool> ApplyToNfoAsync(string strmPath, BaseItem item, MediaProbeResult result, CancellationToken ct)
    {
        var isEpisode = item is Episode;
        if (!isEpisode && item is not Movie)
        {
            return false;
        }

        try
        {
            return await _engine.WithDiscoveryCommitLockAsync(
                () => Task.FromResult(WriteNfo(strmPath, isEpisode, result)),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not write the stream details of {Path} into its NFO", strmPath);
            return false;
        }
    }

    private static bool WriteNfo(string strmPath, bool isEpisode, MediaProbeResult result)
    {
        if (!File.Exists(strmPath))
        {
            return false;
        }

        var changed = false;
        foreach (var target in StreamDetailsNfo.ResolveTargets(strmPath, isEpisode, out var create))
        {
            if (!File.Exists(target))
            {
                if (create)
                {
                    WriteAtomic(target, StreamDetailsNfo.CreateEpisodeNfo(result));
                    changed = true;
                }

                continue;
            }

            var text = File.ReadAllText(target);
            var root = StreamDetailsNfo.GetRoot(text);
            if (root != (isEpisode ? StreamDetailsNfo.EpisodeRoot : StreamDetailsNfo.MovieRoot) || StreamDetailsNfo.HasStreamDetails(text))
            {
                continue;
            }

            var merged = StreamDetailsNfo.Merge(text, result);
            if (!string.Equals(merged, text, StringComparison.Ordinal))
            {
                WriteAtomic(target, merged);
                changed = true;
            }
        }

        return changed;
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".t2j.tmp");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private async Task<Dictionary<string, int>?> GetTorrentStatsAsync(CancellationToken ct, bool force)
    {
        if (!force && _torrentStats != null && DateTime.UtcNow - _torrentStatsAtUtc < TorrentListMaxAge)
        {
            return _torrentStats;
        }

        try
        {
            // The list comes from TorrServer's database and its open torrents; it opens nothing.
            var torrents = await _torrClient.ListTorrentsAsync(ct);
            if (torrents == null)
            {
                return null;
            }

            var stats = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var torrent in torrents)
            {
                if (!string.IsNullOrWhiteSpace(torrent?.Hash))
                {
                    stats[TorrentHash.Normalize(torrent.Hash)] = torrent.Stat;
                }
            }

            _torrentStats = stats;
            _torrentStatsAtUtc = DateTime.UtcNow;
            return stats;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not list TorrServer torrents");
            return null;
        }
    }

    private static string? ReadStrm(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[4096];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // GetMediaStreams returns List in 10.9/10.10 and IReadOnlyList later: bind it by name so one binary runs on both.
    private static IReadOnlyList<MediaStream> GetStreams(BaseItem item)
    {
        try
        {
            if (GetMediaStreamsMethod?.Invoke(item, null) is IEnumerable streams)
            {
                return streams.OfType<MediaStream>().ToList();
            }
        }
        catch (TargetInvocationException)
        {
            // an item without media streams
        }

        return Array.Empty<MediaStream>();
    }

    // Read by name: the enum's home assembly has moved between Jellyfin releases.
    private static string? ReadEnumName(object target, string property)
        => target.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target)?.ToString();

    private sealed record PendingProbe(string Hash, int Index, DateTime CreatedUtc, DateTime? ItemSeenUtc = null);

    private sealed record Candidate(string Hash, int Index, string Path, DateTime Created);
}
