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
using MediaBrowser.Controller.Session;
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

    public int Skipped { get; set; }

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
/// (see <see cref="StreamDetailsNfo"/>). The result is also kept by file (<see cref="MediaProbeCache"/>) and, when
/// <see cref="PluginConfiguration.WriteStreamDetailsNfo"/> is on, written into the plugin's NFO.
/// </para>
/// <para>
/// Every probe opens the stream, so for a torrent TorrServer has closed it is a wake-up: peers, trackers and
/// <c>TorrentDisconnectTimeout</c> of activity afterwards (30 s in a stock TorrServer, an hour where the plugin manages
/// it). The rules that keep that in check:
/// a new .strm is probed only when its torrent was active when the file was written (it was just added), and at most
/// <see cref="MaxAddProbesPerTorrent"/> files of one torrent, the rest is left to the backfill; older items are probed
/// only by the scheduled backfill, which wakes at most <see cref="PluginConfiguration.ProbeBackfillMaxTorrents"/>
/// torrents per run; a torrent somebody is watching is never probed; a file whose probe failed waits 1, 3, then 7 days.
/// A Jellyfin refresh of a primary version also probes its other versions (12.4 Video.RefreshedOwnedItems), so their
/// torrents count as woken too. Items Jellyfin has already probed (they were played) need no probe at all.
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

    /// <summary>Files of one newly added torrent probed right away; the others wait for the backfill.</summary>
    public const int MaxAddProbesPerTorrent = 3;

    private readonly ILogger<MediaProbeService> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly StrmEngine _engine;
    private readonly TorrClientService _torrClient;
    private readonly MediaProbeCache _cache;
    private readonly ISessionManager _sessionManager;

    private readonly ConcurrentDictionary<string, PendingProbe> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Count, DateTime FirstUtc)> _addProbes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _sweepGate = new(1, 1);
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly SemaphoreSlim _statsGate = new(1, 1);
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
        MediaProbeCache cache,
        ISessionManager sessionManager)
    {
        _sessionManager = sessionManager;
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
        _engine.StrmFilesWritten += OnStrmFilesWritten;
        _libraryManager.ItemAdded += OnItemAdded;
        _timer = new Timer(_ => _ = SweepAsync(), null, SweepInterval, SweepInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _engine.StrmFilesWritten -= OnStrmFilesWritten;
        _libraryManager.ItemAdded -= OnItemAdded;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        _stopping.Cancel();
        _cache.Flush();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _stopping.Dispose();
        _sweepGate.Dispose();
        _probeGate.Dispose();
        _statsGate.Dispose();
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
    /// The torrents a Jellyfin refresh of <paramref name="item"/> opens: its own (<paramref name="ownHash"/>) and those of
    /// its other versions and parts, which the refresh of a primary version probes along with it.
    /// </summary>
    internal static HashSet<string> VersionHashes(BaseItem item, string ownHash)
    {
        var paths = new List<string>();
        if (item is Video video)
        {
            paths.AddRange(video.LocalAlternateVersions ?? Array.Empty<string>());
            paths.AddRange(video.AdditionalParts ?? Array.Empty<string>());
            paths.AddRange((video.LinkedAlternateVersions ?? Array.Empty<LinkedChild>()).Select(l => l?.Path).OfType<string>());
        }

        return CollectHashes(ownHash, paths);
    }

    /// <summary><paramref name="ownHash"/> plus the torrent hashes of those of <paramref name="strmPaths"/> that are plugin .strm files.</summary>
    internal static HashSet<string> CollectHashes(string ownHash, IEnumerable<string> strmPaths)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TorrentHash.Normalize(ownHash) };
        foreach (var path in strmPaths)
        {
            if (!string.IsNullOrEmpty(path) && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
                && TryParseStream(ReadStrm(path), out var hash, out _))
            {
                hashes.Add(hash);
            }
        }

        return hashes;
    }

    /// <summary>
    /// Which never-probed files a backfill run probes: files whose torrents are all open come first (free), then the
    /// newest, as long as the torrents to wake stay within <paramref name="maxTorrents"/> and the files within
    /// <paramref name="maxFiles"/>. Files of a torrent being watched, of a torrent TorrServer does not know, or with
    /// TorrServer unreachable (<paramref name="stats"/> null) are left out. Returns the files and the torrents woken.
    /// </summary>
    internal static (List<Candidate> Chosen, HashSet<string> Woken) SelectBackfill(
        IEnumerable<Candidate> candidates,
        IReadOnlyDictionary<string, int>? stats,
        ISet<string> playing,
        int maxTorrents,
        int maxFiles)
    {
        var chosen = new List<Candidate>();
        var woken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (stats == null || maxFiles <= 0)
        {
            return (chosen, woken);
        }

        bool Active(string hash) => stats.TryGetValue(hash, out var stat) && IsActiveStat(stat);

        var groups = candidates
            .Where(c => c.Hashes.All(stats.ContainsKey) && !c.Hashes.Overlaps(playing))
            .GroupBy(c => c.Hash, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.All(c => c.Hashes.All(Active)))
            .ThenByDescending(g => g.Max(c => c.Created));

        foreach (var group in groups)
        {
            foreach (var candidate in group.OrderBy(c => c.Path, StringComparer.Ordinal))
            {
                if (chosen.Count >= maxFiles)
                {
                    return (chosen, woken);
                }

                var wake = candidate.Hashes.Where(h => !Active(h) && !woken.Contains(h)).ToList();
                if (woken.Count + wake.Count > Math.Max(0, maxTorrents))
                {
                    continue;
                }

                woken.UnionWith(wake);
                chosen.Add(candidate);
            }
        }

        return (chosen, woken);
    }

    /// <summary>
    /// Fills in what is missing for a bounded number of existing items: results of items Jellyfin probed already (no
    /// torrent is touched), then Jellyfin probes chosen by <see cref="SelectBackfill"/>.
    /// </summary>
    public async Task<MediaProbeReport> RunBackfillAsync(int maxTorrents, int maxFiles, IProgress<double>? progress, CancellationToken ct)
    {
        var report = new MediaProbeReport();
        var index = _engine.BuildStrmIndex();
        var stats = await GetTorrentStatsAsync(ct, force: true);
        var now = DateTime.UtcNow;
        var candidates = new List<Candidate>();

        try
        {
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

                    if (!probedBefore && !_cache.IsBackedOff(fileHash, fileIndex, now))
                    {
                        candidates.Add(new Candidate(fileHash, fileIndex, path, item.DateCreated, VersionHashes(item, fileHash)));
                    }
                }
            }

            if (stats != null)
            {
                // Results of torrents that are gone from TorrServer and from the library are of no further use.
                _cache.Prune(h => stats.ContainsKey(h) || index.ContainsKey(h));
            }

            var (chosen, woken) = SelectBackfill(candidates, stats, PlayingHashes(), maxTorrents, maxFiles);
            report.TorrentsWoken = woken.Count;
            report.Remaining = candidates.Count - chosen.Count;
            var failedTorrents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < chosen.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(100.0 * i / chosen.Count);
                var c = chosen[i];
                var item = _libraryManager.FindByPath(c.Path, false);
                if (item == null || failedTorrents.Contains(c.Hash) || c.Hashes.Overlaps(PlayingHashes()))
                {
                    report.Skipped++;
                    continue;
                }

                // A refresh of its primary version earlier in this run may have probed it already.
                if (HasVideoStream(item))
                {
                    if (BuildFromItem(item) is { } known)
                    {
                        _cache.Set(c.Hash, c.Index, known);
                        report.FromLibrary++;
                        if (await ApplyToNfoAsync(c.Path, item, known, ct))
                        {
                            report.NfoUpdated++;
                        }
                    }

                    continue;
                }

                var result = await ProbeWithJellyfinAsync(item, c.Hash, c.Index, ct);
                if (result == null)
                {
                    // One failure is enough to leave the torrent's other files for another night.
                    failedTorrents.Add(c.Hash);
                    report.Failed++;
                    continue;
                }

                report.Probed++;
                if (await ApplyToNfoAsync(c.Path, item, result, ct))
                {
                    report.NfoUpdated++;
                }
            }
        }
        finally
        {
            _cache.Flush();
        }

        progress?.Report(100);
        return report;
    }

    // ------------------------------------------------------------------------------------------------------------
    // On add
    // ------------------------------------------------------------------------------------------------------------

    private void OnStrmFilesWritten(IReadOnlyList<string> paths)
    {
        if (!Config.ProbeStreamsOnAdd || paths.Count == 0)
        {
            return;
        }

        // Called with the engine's file lock held: only note the files here.
        var now = DateTime.UtcNow;
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (TryParseStream(ReadStrm(path), out var hash, out var fileIndex))
            {
                // A rewrite starts over: whether the earlier torrent was active says nothing about this one.
                _pending.AddOrUpdate(path, _ => new PendingProbe(hash, fileIndex, now), (_, old) => old with { Hash = hash, Index = fileIndex, CreatedUtc = now, ActiveAtWrite = false });
                hashes.Add(hash);
            }
        }

        if (hashes.Count > 0)
        {
            _ = Task.Run(() => MarkActiveAtWriteAsync(hashes));
        }
    }

    // Whether the torrent was open when its file was written decides later whether the file may be probed, even if
    // TorrServer has closed the torrent by then (a stock TorrServer keeps it 30 s).
    private async Task MarkActiveAtWriteAsync(HashSet<string> hashes)
    {
        try
        {
            var stats = await GetTorrentStatsAsync(_stopping.Token, force: false, mustContain: hashes);
            if (stats == null)
            {
                return;
            }

            foreach (var (path, pending) in _pending.ToArray())
            {
                if (hashes.Contains(pending.Hash) && stats.TryGetValue(pending.Hash, out var stat) && IsActiveStat(stat))
                {
                    _pending.TryUpdate(path, pending with { ActiveAtWrite = true }, pending);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not check whether new torrents are active");
        }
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

                // The file may have changed since it was noted (another torrent, or a rollback to a placeholder).
                if (!TryParseStream(ReadStrm(path), out var hash, out var fileIndex)
                    || !string.Equals(hash, pending.Hash, StringComparison.OrdinalIgnoreCase)
                    || fileIndex != pending.Index)
                {
                    continue;
                }

                await ProcessNewAsync(path, item, pending, ct);
            }

            foreach (var (hash, counter) in _addProbes.ToArray())
            {
                if (now - counter.FirstUtc > PendingLifetime)
                {
                    _addProbes.TryRemove(hash, out _);
                }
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
            _cache.Flush();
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
            var veto = await AddTimeVetoAsync(item, pending, ct);
            if (veto != null)
            {
                _logger.LogDebug("Not probing {Path} now: {Reason}; left to the backfill task", path, veto);
            }
            else
            {
                _addProbes.AddOrUpdate(pending.Hash, _ => (1, DateTime.UtcNow), (_, c) => (c.Count + 1, c.FirstUtc));
                result = await ProbeWithJellyfinAsync(item, pending.Hash, pending.Index, ct) ?? result;
            }
        }

        if (result != null)
        {
            await ApplyToNfoAsync(path, item, result, ct);
        }
    }

    /// <summary>Why a new file must not be probed right now, or null when it may (see <see cref="AddTimeVeto"/>).</summary>
    private async Task<string?> AddTimeVetoAsync(BaseItem item, PendingProbe pending, CancellationToken ct)
    {
        var probed = _addProbes.TryGetValue(pending.Hash, out var counter) ? counter.Count : 0;
        var backedOff = _cache.IsBackedOff(pending.Hash, pending.Index, DateTime.UtcNow);
        if (backedOff || probed >= MaxAddProbesPerTorrent)
        {
            return AddTimeVeto(pending.Hash, pending.ActiveAtWrite, backedOff, probed, new HashSet<string>(), new HashSet<string>(), null);
        }

        var hashes = VersionHashes(item, pending.Hash);
        var playing = PlayingHashes();
        var stats = hashes.Overlaps(playing) ? null : await GetTorrentStatsAsync(ct, force: false, mustContain: hashes);
        return AddTimeVeto(pending.Hash, pending.ActiveAtWrite, backedOff, probed, hashes, playing, stats);
    }

    /// <summary>
    /// The rules for probing a just-written file: not after a failed probe still in its back-off, not beyond
    /// <see cref="MaxAddProbesPerTorrent"/> files of the torrent, not while any torrent its refresh opens
    /// (<paramref name="hashes"/>) is being played, only when its own torrent was active when the file was written or
    /// is active now, and only when the torrents of its other versions are active. Null when the probe may run.
    /// </summary>
    internal static string? AddTimeVeto(
        string ownHash,
        bool activeAtWrite,
        bool backedOff,
        int probedForTorrent,
        ISet<string> hashes,
        ISet<string> playing,
        IReadOnlyDictionary<string, int>? stats)
    {
        if (backedOff)
        {
            return "an earlier probe of it failed";
        }

        if (probedForTorrent >= MaxAddProbesPerTorrent)
        {
            return $"{MaxAddProbesPerTorrent} files of its torrent were probed already";
        }

        if (hashes.Overlaps(playing))
        {
            return "its torrent is being played";
        }

        if (stats == null)
        {
            return "TorrServer is unreachable";
        }

        bool Active(string hash) => stats.TryGetValue(hash, out var stat) && IsActiveStat(stat);
        if (!activeAtWrite && !Active(ownHash))
        {
            return "its torrent was not active when the file was written";
        }

        return hashes.Any(h => !string.Equals(h, ownHash, StringComparison.OrdinalIgnoreCase) && !Active(h))
            ? "the torrent of another version is not active"
            : null;
    }

    /// <summary>Torrents of what is being played right now, in any session.</summary>
    private HashSet<string> PlayingHashes()
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var session in _sessionManager.Sessions)
            {
                var paths = new List<string?> { session.FullNowPlayingItem?.Path, session.NowPlayingItem?.Path };
                if (Guid.TryParse(session.PlayState?.MediaSourceId, out var sourceId))
                {
                    paths.Add(_libraryManager.GetItemById(sourceId)?.Path);
                }

                foreach (var path in paths)
                {
                    if (path != null && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) && TryParseStream(ReadStrm(path), out var hash, out _))
                    {
                        hashes.Add(hash);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the playing sessions");
        }

        return hashes;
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
                _cache.RecordFailure(hash, fileIndex, DateTime.UtcNow);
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
            _cache.RecordFailure(hash, fileIndex, DateTime.UtcNow);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Probe of {Path} failed", item.Path);
            _cache.RecordFailure(hash, fileIndex, DateTime.UtcNow);
            return null;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    /// <summary>
    /// Writes the result into the existing NFO(s) of the .strm (see <see cref="StreamDetailsNfo.ResolveTargets"/>), only
    /// when <see cref="PluginConfiguration.WriteStreamDetailsNfo"/> is on and only inside the plugin's category folders,
    /// never elsewhere in a library (where the NFOs are not the plugin's).
    /// </summary>
    private async Task<bool> ApplyToNfoAsync(string strmPath, BaseItem item, MediaProbeResult result, CancellationToken ct)
    {
        var isEpisode = item is Episode;
        if (!Config.WriteStreamDetailsNfo || (!isEpisode && item is not Movie) || !_engine.IsPathInsideCategoryRoots(strmPath))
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
        foreach (var target in StreamDetailsNfo.ResolveTargets(strmPath, isEpisode))
        {
            if (!File.Exists(target))
            {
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

    // One list request at a time: the files of a new torrent arrive together and would otherwise each ask.
    private async Task<Dictionary<string, int>?> GetTorrentStatsAsync(CancellationToken ct, bool force, IReadOnlyCollection<string>? mustContain = null)
    {
        await _statsGate.WaitAsync(ct);
        try
        {
            var cached = _torrentStats;
            if (!force && cached != null && DateTime.UtcNow - _torrentStatsAtUtc < TorrentListMaxAge
                && (mustContain == null || mustContain.All(cached.ContainsKey)))
            {
                return cached;
            }

            return await ListTorrentStatsAsync(ct);
        }
        finally
        {
            _statsGate.Release();
        }
    }

    private async Task<Dictionary<string, int>?> ListTorrentStatsAsync(CancellationToken ct)
    {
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

    private sealed record PendingProbe(string Hash, int Index, DateTime CreatedUtc, DateTime? ItemSeenUtc = null, bool ActiveAtWrite = false);

    /// <summary>A never-probed file: its torrent, index, .strm, when the item was added, and every torrent its refresh opens.</summary>
    internal sealed record Candidate(string Hash, int Index, string Path, DateTime Created, HashSet<string> Hashes);
}
