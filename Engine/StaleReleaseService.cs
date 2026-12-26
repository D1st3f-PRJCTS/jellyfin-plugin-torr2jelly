using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One torrent of the library, as the check of stale releases sees it.</summary>
public sealed class StaleEntryDto
{
    public string Hash { get; set; } = string.Empty;

    /// <summary>The movie or series.</summary>
    public string Name { get; set; } = string.Empty;

    public Guid? ItemId { get; set; }

    /// <summary>"movie" or "series".</summary>
    public string Kind { get; set; } = "movie";

    /// <summary>The torrent's name.</summary>
    public string? ReleaseTitle { get; set; }

    /// <summary>The item folder (server path); blanked by the API.</summary>
    public string? Dir { get; set; }

    /// <summary>The episodes the torrent plays ("S02E01"), for a series.</summary>
    public List<string> Episodes { get; set; } = new();

    /// <summary>known | unknown (searched, not recognised) | pending (not searched yet).</summary>
    public string Origin { get; set; } = "pending";

    /// <summary>The release's tracker pages ("Toloka.to: toloka.to/123456").</summary>
    public List<string> Topics { get; set; } = new();

    public int BootstrapTries { get; set; }

    // Search signals.
    public int MissingCount { get; set; }
    public DateTime? MissingSinceUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }

    /// <summary>Looks in a row that found the release's page listing the torrent.</summary>
    public int SeenStreak { get; set; }
    public int? LastSeenSeeders { get; set; }
    public DateTime? ZeroSeedersSinceUtc { get; set; }

    /// <summary>Checks in a row that found the release's page listing another .torrent.</summary>
    public int ReplacedCount { get; set; }
    public bool ReplacedExact { get; set; }
    public string? ReuploadTitle { get; set; }
    public long? ReuploadSize { get; set; }
    public DateTime? ReuploadSeenUtc { get; set; }

    // Tracker signals (announce probes of t2j-stream).
    /// <summary>unregistered | frozen | pending | null (see <see cref="StaleSignals.Classify"/>).</summary>
    public string? TrackerVerdict { get; set; }
    public int TrackerFails { get; set; }
    public string? TrackerMessage { get; set; }
    public DateTime? TrackerAtUtc { get; set; }

    /// <summary>When the tracker first answered "not registered" / "frozen" in the current run of such answers.</summary>
    public DateTime? TrackerFirstFailUtc { get; set; }

    public DateTime? LastProbeUtc { get; set; }

    /// <summary>The signal codes of the last verdict (<see cref="StaleSignals"/>).</summary>
    public List<string> Signals { get; set; } = new();

    /// <summary>
    /// ok | suspect | stale (waiting for its replacement) | replaced | version_added (a lower-quality version was added;
    /// the old one goes once its tracker confirms it is dead) | no_replacement | watched (everyone watched it: no
    /// replacement is fetched) | error.
    /// </summary>
    public string State { get; set; } = "ok";

    public string? Message { get; set; }
    public DateTime? FirstStaleUtc { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime? NextCheckUtc { get; set; }

    /// <summary>The torrent that replaced it (state replaced) or was added as a version (state version_added).</summary>
    public string? NewHash { get; set; }
    public string? NewTitle { get; set; }
    public DateTime? ReplacedUtc { get; set; }

    /// <summary>The state an attention message was sent for (sent once per state).</summary>
    public string? NotifiedState { get; set; }

    public List<PickCandidateDto> Candidates { get; set; } = new();
    public Dictionary<string, int> RejectionCounts { get; set; } = new();
    public DateTime? LastCandidatesUtc { get; set; }
}

public sealed class StaleRunReport
{
    public int Torrents { get; set; }
    public int Searched { get; set; }
    public int Probed { get; set; }
    public int Stale { get; set; }
    public int Replaced { get; set; }
    public int VersionsAdded { get; set; }
    public List<string> Changes { get; set; } = new();
}

/// <summary>
/// Notices torrents of the library that their tracker replaced or dropped, and replaces them. A tracker that gives a
/// release a new .torrent (an ongoing season grows, a better copy absorbs the topic, a trump) stops tracking the old
/// one: a private torrent then finds no peers and stops playing once the last seeders leave. The signals and the rule
/// that weighs them are in <see cref="StaleSignals"/>; the release's pages come from <see cref="ReleaseOrigins"/> (torrents
/// added before the pages were recorded are recognised in a search first).
///
/// A stale torrent is replaced the way the other automatic picks work (the release's own new torrent first, then the
/// quality profile, the grab memory, a grab budget per run):
/// <list type="bullet">
/// <item>a replacement at least as good (resolution, HDR, source) takes its place: episodes are overwritten in
/// place (<see cref="StrmEngine.ReplaceSeriesTorrentsAsync"/>), a movie's .strm is rewritten in place
/// (<see cref="StrmEngine.ReplaceMovieStreamAsync"/>), so items keep their watched state; the old torrent is removed
/// only after the new one is written;</item>
/// <item>a worse picture is added as one more version; the old version stays until its
/// tracker confirms it is dead, then goes (its watched state carried to the new version);</item>
/// <item>the audio language is not weighed: the user's trackers decide it;</item>
/// <item>nothing found: "no_replacement", a message; nothing is deleted.</item>
/// </list>
/// What is being played is left for a later run.
/// </summary>
public sealed class StaleReleaseService
{
    private const int MaxCandidates = 5;
    private const int MaxProbesPerRun = 10;
    private const int MaxNameSearchesPerGroup = 2;
    private static readonly TimeSpan RetryStale = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetrySoon = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryWatched = TimeSpan.FromDays(7);
    private static readonly TimeSpan RetryUnknown = TimeSpan.FromDays(7);
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromHours(24);
    private static readonly TimeSpan ProbeConfirm = StaleSignals.ConfirmAfter;
    private static readonly TimeSpan ControlSeenWithin = TimeSpan.FromDays(3);
    private const int IncidentTorrents = 3;
    private static readonly TimeSpan ProbeUnknownEvery = TimeSpan.FromDays(7);
    private static readonly TimeSpan ProbeUnsupportedFor = TimeSpan.FromHours(24);
    private static readonly TimeSpan KeepReplaced = TimeSpan.FromDays(14);
    private const int BootstrapTriesBeforeBackoff = 3;

    private readonly StrmEngine _engine;
    private readonly TorrentSearchService _search;
    private readonly TorrClientService _torr;
    private readonly TorrentLinkResolver _links;
    private readonly ILibraryManager _library;
    private readonly ILogger<StaleReleaseService> _logger;
    private readonly ReleaseOrigins _origins;
    private readonly TorrentGrabMemory? _grabs;
    private readonly WatchedStateGuard? _guard;
    private readonly Notifier? _notifier;
    private readonly ISessionManager? _sessions;
    private readonly UserPlayState? _plays;
    private readonly string _statePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private StateFile? _state;
    private DateTime? _probeUnsupportedUntil;

    public StaleReleaseService(
        StrmEngine engine,
        TorrentSearchService search,
        TorrClientService torr,
        TorrentLinkResolver links,
        ILibraryManager library,
        IApplicationPaths paths,
        ILogger<StaleReleaseService> logger,
        ReleaseOrigins origins,
        TorrentGrabMemory? grabs = null,
        WatchedStateGuard? guard = null,
        Notifier? notifier = null,
        ISessionManager? sessions = null,
        IUserManager? users = null,
        IUserDataManager? userData = null)
    {
        _engine = engine;
        _search = search;
        _torr = torr;
        _links = links;
        _library = library;
        _logger = logger;
        _origins = origins;
        _grabs = grabs;
        _guard = guard;
        _notifier = notifier;
        _sessions = sessions;
        _plays = users != null && userData != null ? new UserPlayState(users, userData) : null;
        _statePath = Path.Combine(paths.DataPath, "torr2jelly-stale.json");
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Pause between two searches (indexer rate limits).</summary>
    internal TimeSpan SearchDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Wait between looks at the engine while it reads a just-added torrent's file list.</summary>
    internal TimeSpan PollDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>.torrent files downloaded per run at most: every download is a grab on a private tracker.</summary>
    internal int MaxGrabsPerRun { get; set; } = 10;

    /// <summary>The library item of a path (folder: a series folder), when Jellyfin has one (tests replace it).</summary>
    internal Func<string, bool, BaseItem?>? FindItem { get; set; }

    /// <summary>Whether every user has watched an item (tests replace it).</summary>
    internal Func<BaseItem, bool>? IsPlayedByAll { get; set; }

    /// <summary>Torrents of what is being played right now (tests replace it).</summary>
    internal Func<IReadOnlySet<string>>? PlayingHashes { get; set; }

    /// <summary>The engine's announce probe (tests replace it).</summary>
    internal Func<string, CancellationToken, Task<TrackerProbeResult?>>? Probe { get; set; }

    private sealed class StateFile
    {
        public List<StaleEntryDto> Items { get; set; } = new();
    }

    /// <summary>What the check knows of one library torrent in this run.</summary>
    internal sealed record Target(
        string Hash, TorrTorrent Torrent, ManifestEntry Entry, bool IsSeries, string Dir, LibraryInfo Library,
        IReadOnlySet<(int Season, int Episode)> Episodes, IReadOnlyList<string> Files);

    /// <summary>The movie or series a torrent belongs to.</summary>
    internal sealed record LibraryInfo(Guid? ItemId, string Name, string? OriginalTitle, int? Year, string? Imdb, int? Tmdb, int? Tvdb, BaseItem? Item);

    // ------------------------------------------------------------------------------------------------------------
    // Public surface
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Every torrent with something to say (not "ok"), the stale ones first; <paramref name="all"/> lists the healthy ones too.</summary>
    public List<StaleEntryDto> Status(bool all = false, Guid? itemId = null)
    {
        lock (_stateLock)
        {
            return LoadState().Items
                .Where(i => (all || i.State != "ok") && (itemId == null || i.ItemId == itemId))
                .Select(i => JsonSerializer.Deserialize<StaleEntryDto>(JsonSerializer.Serialize(i))!)
                .OrderBy(i => Rank(i.State))
                .ThenByDescending(i => i.FirstStaleUtc ?? i.ReplacedUtc ?? DateTime.MinValue)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Forgets what the check found about torrent <paramref name="hash"/> (its signals, its state): it is looked at
    /// again from scratch in the next run. Returns false when the check does not know it.
    /// </summary>
    public bool Reset(string hash)
    {
        lock (_stateLock)
        {
            var entry = LoadState().Items.FirstOrDefault(i => TorrentHash.Equal(i.Hash, hash));
            if (entry == null)
            {
                return false;
            }

            LoadState().Items.Remove(entry);
            SaveState();
            return true;
        }
    }

    private static int Rank(string state) => state switch
    {
        "stale" => 0,
        "no_replacement" => 1,
        "version_added" => 3,
        "error" => 4,
        "suspect" => 5,
        "replaced" => 6,
        "watched" => 7,
        _ => 8
    };

    /// <summary>
    /// Looks at the torrents that are due (all of them with <paramref name="force"/>; only <paramref name="onlyHash"/>'s
    /// item when given): probes the suspect ones, searches their releases, and replaces what turned out stale.
    /// </summary>
    public async Task<StaleRunReport> RunAsync(bool force, CancellationToken ct, IProgress<double>? progress = null, string? onlyHash = null)
    {
        var report = new StaleRunReport();
        await _gate.WaitAsync(ct);
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            using var budget = GrabBudget.Begin(MaxGrabsPerRun);
            var torrents = await _torr.ListTorrentsAsync(ct);
            if (torrents == null)
            {
                _logger.LogInformation("Stale-release check skipped: the engine is not reachable");
                return report;
            }

            var live = torrents.Where(t => TorrentHash.IsValid(TorrentHash.Normalize(t.Hash)))
                .GroupBy(t => TorrentHash.Normalize(t.Hash))
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var targets = BuildTargets(live);
            report.Torrents = targets.Count;
            var now = Clock();
            var only = onlyHash != null ? TorrentHash.Normalize(onlyHash) : null;
            string? onlyDir = only != null && targets.TryGetValue(only, out var onlyTarget) ? onlyTarget.Dir : null;

            lock (_stateLock)
            {
                var state = LoadState();

                // Gone from the engine: forgotten, except what was replaced lately (shown for a while).
                state.Items.RemoveAll(i => i.State == "replaced" ? now - (i.ReplacedUtc ?? now) >= KeepReplaced : !live.ContainsKey(i.Hash));
                foreach (var target in targets.Values)
                {
                    var entry = state.Items.FirstOrDefault(i => TorrentHash.Equal(i.Hash, target.Hash));
                    if (entry == null)
                    {
                        entry = new StaleEntryDto { Hash = target.Hash };
                        state.Items.Add(entry);
                    }

                    entry.Name = target.Library.Name;
                    entry.ItemId = target.Library.ItemId;
                    entry.Kind = target.IsSeries ? "series" : "movie";
                    entry.ReleaseTitle = target.Torrent.Title;
                    entry.Dir = target.Dir;
                    entry.Episodes = target.Episodes.OrderBy(e => e).Select(Tag).ToList();
                    ApplyTrackers(entry, target.Torrent.Trackers);
                }

                // Torrents of the engine that are not in the library are not the check's business.
                state.Items.RemoveAll(i => live.ContainsKey(i.Hash) && !targets.ContainsKey(i.Hash) && i.State != "replaced");
                SaveState();
            }

            _origins.Prune(h => live.ContainsKey(h));

            var playing = Playing();
            await RemoveReplacedAsync(live, playing, ct);
            await ProbeAsync(targets, playing, only, report, now, ct);

            List<List<(StaleEntryDto Entry, Target Target)>> groups;
            lock (_stateLock)
            {
                var state = LoadState();
                foreach (var entry in state.Items.Where(i => targets.ContainsKey(i.Hash)))
                {
                    Judge(entry, now);
                }

                groups = state.Items
                    .Where(i => targets.TryGetValue(i.Hash, out var t) && i.State is not ("replaced") &&
                                (only == null ? force || i.NextCheckUtc == null || i.NextCheckUtc <= now : PathEquals(t.Dir, onlyDir)))
                    .Select(i => (Entry: i, Target: targets[i.Hash]))
                    .GroupBy(x => x.Target.Dir, StringComparer.Ordinal)
                    .OrderBy(g => g.Min(x => Rank(x.Entry.State)))
                    .ThenBy(g => g.Min(x => x.Entry.NextCheckUtc ?? DateTime.MinValue))
                    .Take(only != null ? 1 : Math.Max(1, config.StaleSearchesPerRun))
                    .Select(g => g.ToList())
                    .ToList();
                SaveState();
            }

            var replacementsLeft = config.StaleReplacementsPerRun;
            for (var i = 0; i < groups.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    replacementsLeft = await CheckGroupAsync(groups[i], targets, playing, config, replacementsLeft, report, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Type names only: tracker links carry keys.
                    _logger.LogWarning("Stale-release check of '{Name}' failed ({Type})", groups[i][0].Entry.Name, ex.GetType().Name);
                    foreach (var (entry, _) in groups[i])
                    {
                        entry.Message = "помилка перевірки, див. журнал Jellyfin";
                        entry.NextCheckUtc = Clock() + RetrySoon;
                    }
                }

                report.Searched++;
                lock (_stateLock)
                {
                    SaveState();
                }

                progress?.Report(90.0 * (i + 1) / Math.Max(1, groups.Count));
                if (i + 1 < groups.Count && SearchDelay > TimeSpan.Zero)
                {
                    await Task.Delay(SearchDelay, ct);
                }
            }

            // Versions added in place of a dead torrent: the old version goes once its tracker confirms it is dead.
            await RetireOldVersionsAsync(targets, live, playing, report, ct);

            lock (_stateLock)
            {
                report.Stale = LoadState().Items.Count(i => i.State is "stale" or "no_replacement" or "watched" or "version_added");
                SaveState();
            }

            return report;
        }
        finally
        {
            _grabs?.Flush();
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The torrents of the library
    // ------------------------------------------------------------------------------------------------------------

    private Dictionary<string, Target> BuildTargets(IReadOnlyDictionary<string, TorrTorrent> live)
    {
        var targets = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawHash, entry) in _engine.GetManifestEntries())
        {
            var hash = TorrentHash.Normalize(rawHash);
            if (!live.TryGetValue(hash, out var torrent) || entry.Stub || entry.PurgedUtc != null || entry.FolderGoneUtc != null || entry.GoneSinceUtc != null)
            {
                continue;
            }

            try
            {
                var dir = entry.Dir;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || !_engine.IsPathInsideManagedRoots(dir))
                {
                    continue;
                }

                var files = entry.AllFiles().Where(File.Exists).ToList();
                var isSeries = entry.Kind is ManifestEntry.KindShow or ManifestEntry.KindSeries;
                var episodes = new HashSet<(int Season, int Episode)>();
                if (isSeries)
                {
                    foreach (var file in _engine.ListSeriesEpisodes(dir).Where(f => TorrentHash.Equal(f.Hash, hash) && !f.IsPlaceholder))
                    {
                        for (var e = file.Episode; e <= Math.Max(file.Episode, file.LastEpisode); e++)
                        {
                            episodes.Add((file.Season, e));
                        }
                    }

                    if (episodes.Count == 0)
                    {
                        continue;
                    }
                }
                else if (files.Count == 0)
                {
                    continue;
                }

                var library = Describe(entry, dir, isSeries, files);
                targets[hash] = new Target(hash, torrent, entry, isSeries, dir, library, episodes, files);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read the folder of torrent {Hash}", hash);
            }
        }

        return targets;
    }

    private LibraryInfo Describe(ManifestEntry entry, string dir, bool isSeries, IReadOnlyList<string> files)
    {
        BaseItem? item = null;
        try
        {
            item = isSeries ? Find(dir, true) : files.Select(f => Find(f, false)).FirstOrDefault(i => i != null);
        }
        catch (Exception)
        {
            // the item is a hint
        }

        if (item != null)
        {
            return new LibraryInfo(
                item.Id,
                item.Name ?? Path.GetFileName(dir),
                item.OriginalTitle,
                item.ProductionYear,
                MediaSearchIds.NormalizeImdb(item.GetProviderId(MetadataProvider.Imdb)) ?? entry.ImdbId,
                ParseId(item.GetProviderId(MetadataProvider.Tmdb)) ?? entry.TmdbId,
                ParseId(item.GetProviderId(MetadataProvider.Tvdb)) ?? entry.TvdbId,
                item);
        }

        var (clean, original, year) = TitleCleaner.CleanTitleAndExtractYear(Path.GetFileName(dir));
        return new LibraryInfo(entry.ItemId, string.IsNullOrWhiteSpace(clean) ? Path.GetFileName(dir) : clean, original, year, entry.ImdbId, entry.TmdbId, entry.TvdbId, null);
    }

    private BaseItem? Find(string path, bool folder) => FindItem != null ? FindItem(path, folder) : _library.FindByPath(path, folder);

    // ------------------------------------------------------------------------------------------------------------
    // Tracker probes
    // ------------------------------------------------------------------------------------------------------------

    private static void ApplyTrackers(StaleEntryDto entry, IReadOnlyList<TorrTrackerStatus>? trackers)
    {
        var summary = StaleSignals.Summarize(trackers);
        if (summary == null || (entry.TrackerAtUtc is { } known && summary.AtUtc is { } at && at <= known))
        {
            return;
        }

        // When the tracker first said it no longer knows the torrent: the second "no" must come hours later.
        var dead = summary.Verdict is StaleSignals.Unregistered or StaleSignals.Frozen;
        entry.TrackerFirstFailUtc = dead ? entry.TrackerFirstFailUtc ?? summary.AtUtc : null;
        entry.TrackerVerdict = summary.Verdict;
        entry.TrackerFails = summary.Verdict == null ? 0 : summary.Fails;
        entry.TrackerMessage = summary.AnyOk ? null : summary.Message;
        entry.TrackerAtUtc = summary.AtUtc;

        // Nobody seeding, as the trackers answered the announce: from when it was first said, until a seeder shows.
        if (summary.OkSeeders is { } seeders)
        {
            entry.ZeroSeedersSinceUtc = seeders == 0 ? entry.ZeroSeedersSinceUtc ?? summary.AtUtc : null;
        }
    }

    private async Task ProbeAsync(IReadOnlyDictionary<string, Target> targets, IReadOnlySet<string> playing, string? only, StaleRunReport report, DateTime now, CancellationToken ct)
    {
        if (_probeUnsupportedUntil is { } until && now < until)
        {
            return;
        }

        List<StaleEntryDto> due;
        lock (_stateLock)
        {
            due = LoadState().Items
                .Where(i => targets.ContainsKey(i.Hash) && !playing.Contains(i.Hash) && (only == null || TorrentHash.Equal(i.Hash, only)) && NeedsProbe(i, now))
                .OrderBy(i => Rank(i.State))
                .ThenBy(i => i.LastProbeUtc ?? DateTime.MinValue)
                .Take(MaxProbesPerRun)
                .ToList();
        }

        var answers = new List<(StaleEntryDto Entry, TrackerProbeResult Result)>();
        foreach (var entry in due)
        {
            ct.ThrowIfCancellationRequested();
            var result = await ProbeOnceAsync(entry.Hash, now, ct);
            if (result == null)
            {
                break; // the engine is in trouble, or has no probe: not now
            }

            if (result.NotFound || string.Equals(result.Note, "active", StringComparison.OrdinalIgnoreCase))
            {
                continue; // played or seeding right now: its own announces say it all, and it is not touched anyway
            }

            answers.Add((entry, result));
        }

        // A tracker that suddenly does not know several torrents at once is more likely down than having dropped them all:
        // one torrent of it that searches show alive is probed too, and when that one is "unknown" as well (or there is
        // none to ask and three or more said so) the answers of that tracker in this run are not taken.
        var incidents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var probed = answers.Select(a => a.Entry.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byHost = answers.SelectMany(a => DeadHosts(a.Result.Trackers).Select(h => (Host: h, a.Entry))).GroupBy(x => x.Host, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var host in byHost)
        {
            var dead = host.Select(x => x.Entry).ToList();
            if (dead.Count < 2)
            {
                continue;
            }

            bool? controlDead = null;
            var control = PickControl(dead, targets, playing, probed, now);
            if (control != null)
            {
                var answer = await ProbeOnceAsync(control.Hash, now, ct);
                if (answer is { Probed: true } && answer.Trackers?.Any(t => string.Equals(t.Host, host.Key, StringComparison.OrdinalIgnoreCase)) == true)
                {
                    controlDead = DeadHosts(answer.Trackers).Contains(host.Key, StringComparer.OrdinalIgnoreCase);
                    if (controlDead == false)
                    {
                        answers.Add((control, answer));
                    }
                }
            }

            if (controlDead == true || (controlDead == null && dead.Count >= IncidentTorrents))
            {
                incidents.Add(host.Key);
                _logger.LogWarning("Tracker {Host} answered {Count} torrents as unknown in one run; taken as a tracker problem, not as stale releases", host.Key, dead.Count);
            }
        }

        lock (_stateLock)
        {
            foreach (var (entry, result) in answers)
            {
                if (DeadHosts(result.Trackers).Any(incidents.Contains))
                {
                    // Not taken, and not taken again from the engine's list either (same answer, same time).
                    var at = StaleSignals.Summarize(result.Trackers)?.AtUtc;
                    if (at != null && (entry.TrackerAtUtc == null || at > entry.TrackerAtUtc))
                    {
                        entry.TrackerAtUtc = at;
                    }
                }
                else
                {
                    ApplyTrackers(entry, result.Trackers);
                }

                if (result.Probed || string.Equals(result.Note, "no trackers", StringComparison.OrdinalIgnoreCase))
                {
                    // A torrent without a tracker to ask is not asked again every run either.
                    entry.LastProbeUtc = now;
                    report.Probed += result.Probed ? 1 : 0;
                }
            }

            SaveState();
        }
    }

    // One probe; null when the engine cannot answer now (and the rest of this run's probes are skipped).
    private async Task<TrackerProbeResult?> ProbeOnceAsync(string hash, DateTime now, CancellationToken ct)
    {
        var result = Probe != null ? await Probe(hash, ct) : await _torr.ProbeTrackersAsync(hash, ct);
        if (result == null)
        {
            return null;
        }

        if (!result.Supported)
        {
            _probeUnsupportedUntil = now + ProbeUnsupportedFor;
            _logger.LogDebug("The engine has no tracker probe; the stale-release check uses searches only");
            return null;
        }

        // The engine's own network is down: nothing a tracker said.
        return string.Equals(result.Note, "network down", StringComparison.OrdinalIgnoreCase) ? null : result;
    }

    private static IEnumerable<string> DeadHosts(IReadOnlyList<TorrTrackerStatus>? trackers) =>
        trackers?.Where(t => t != null && !t.Ok && StaleSignals.Classify(t.Error) is StaleSignals.Unregistered or StaleSignals.Frozen)
            .Select(t => t.Host).Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase)
        ?? Enumerable.Empty<string>();

    // A torrent of the same tracker (an indexer its pages share) that a search lately showed alive.
    private StaleEntryDto? PickControl(IReadOnlyList<StaleEntryDto> dead, IReadOnlyDictionary<string, Target> targets, IReadOnlySet<string> playing, IReadOnlySet<string> probed, DateTime now)
    {
        var indexers = dead.SelectMany(e => _origins.Get(e.Hash)?.Topics.Select(t => t.Indexer) ?? Enumerable.Empty<string>())
            .Where(i => !string.IsNullOrWhiteSpace(i)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (indexers.Count == 0)
        {
            return null;
        }

        lock (_stateLock)
        {
            return LoadState().Items
                .Where(i => i.State == "ok" && i.Origin == "known" && i.LastSeenUtc is { } seen && now - seen <= ControlSeenWithin &&
                            targets.ContainsKey(i.Hash) && !playing.Contains(i.Hash) && !probed.Contains(i.Hash) &&
                            (_origins.Get(i.Hash)?.Topics.Any(t => indexers.Contains(t.Indexer)) ?? false))
                .OrderByDescending(i => i.LastSeenUtc)
                .FirstOrDefault();
        }
    }

    // A torrent is probed when a search made it suspect, while a version added in its place waits for its confirmation,
    // and (rarely) when its release could not be recognised in any search.
    private static bool NeedsProbe(StaleEntryDto entry, DateTime now)
    {
        var every = entry.TrackerVerdict is StaleSignals.Unregistered or StaleSignals.Frozen && entry.TrackerFails < StaleSignals.ConfirmingFails
            ? ProbeConfirm
            : entry.State is "suspect" or "version_added" or "stale" or "no_replacement"
                ? ProbeEvery
                : entry.Origin == "unknown" && entry.BootstrapTries > 0
                    ? ProbeUnknownEvery
                    : (TimeSpan?)null;
        return every != null && (entry.LastProbeUtc == null || now - entry.LastProbeUtc >= every);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Searching
    // ------------------------------------------------------------------------------------------------------------

    private async Task<int> CheckGroupAsync(
        List<(StaleEntryDto Entry, Target Target)> group, IReadOnlyDictionary<string, Target> targets, IReadOnlySet<string> playing,
        PluginConfiguration config, int replacementsLeft, StaleRunReport report, CancellationToken ct)
    {
        var lib = group[0].Target.Library;
        var ids = new MediaSearchIds(group[0].Target.IsSeries, lib.Imdb, lib.Tmdb, lib.Tvdb);
        var titles = new[] { lib.OriginalTitle, lib.Name }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        List<TorrentSearchResult> results;
        IReadOnlyList<TorrentSearchResult> notFree;
        using (var drops = SearchDropScope.Begin())
        {
            results = await _search.SearchForItemAsync(ids, titles!, lib.Year, true, ct);
            notFree = drops.NotFreeleech;
        }

        // A release that stopped being freeleech is still listed: the pages are looked for among every listing.
        var listed = TorrentSearchService.MergeDistinct(results, notFree);

        // A page the title's search did not show is looked for once more by its own release name (at most twice a group),
        // so that "gone" means gone rather than "not among the first answers".
        var byName = 0;
        foreach (var (_, target) in group)
        {
            var origin = _origins.Get(target.Hash);
            var name = origin?.Topics.Select(t => t.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (byName >= MaxNameSearchesPerGroup || origin == null || name == null)
            {
                continue;
            }

            var first = StaleSignals.Observe(origin, target.Hash, listed);
            if (first.Seen > 0 || first.Replaced > 0 || first.Missing + first.Inconclusive == 0)
            {
                continue;
            }

            if (SearchDelay > TimeSpan.Zero)
            {
                await Task.Delay(SearchDelay, ct);
            }

            using (var drops = SearchDropScope.Begin())
            {
                var named = await _search.SearchForItemAsync(new MediaSearchIds(target.IsSeries, null, null, null), new[] { NameQuery(name) }, null, true, ct);
                results = TorrentSearchService.MergeDistinct(results, named);
                notFree = TorrentSearchService.MergeDistinct(notFree, drops.NotFreeleech);
                listed = TorrentSearchService.MergeDistinct(listed, named, drops.NotFreeleech);
            }

            byName++;
            report.Searched++;
        }

        var now = Clock();
        foreach (var (entry, target) in group)
        {
            lock (_stateLock)
            {
                Observe(entry, target, listed, now);
                Judge(entry, now, searched: true);
                entry.LastCheckedUtc = now;
            }
        }

        foreach (var (entry, target) in group.Where(x => x.Entry.State is "stale" or "no_replacement" or "watched"))
        {
            if (replacementsLeft <= 0)
            {
                lock (_stateLock)
                {
                    entry.Message = config.StaleReplacementsPerRun <= 0
                        ? "реліз неактуальний; автоматичну заміну вимкнено"
                        : "реліз неактуальний; заміну шукатимемо наступного прогону (ліміт замін за прогін)";
                    entry.NextCheckUtc = now;
                }

                continue;
            }

            if (playing.Contains(entry.Hash) || StartedPlaying(entry.Hash))
            {
                lock (_stateLock)
                {
                    entry.Message = "реліз неактуальний; зараз відтворюється — замінимо пізніше";
                    entry.NextCheckUtc = now + RetrySoon;
                }

                continue;
            }

            if (PlayedByAll(target))
            {
                lock (_stateLock)
                {
                    entry.State = "watched";
                    entry.Message = "реліз неактуальний, але всі вже переглянули: заміну не завантажуємо";
                    entry.NextCheckUtc = now + RetryWatched;
                }

                continue;
            }

            var outcome = await ReplaceAsync(entry, target, targets, results, notFree, config, ct);
            lock (_stateLock)
            {
                Settle(entry, target, outcome, report);
            }

            if (outcome.Kind is OutcomeKind.Replaced or OutcomeKind.VersionAdded)
            {
                replacementsLeft--;
            }
        }

        return replacementsLeft;
    }

    // Callers hold _stateLock.
    private void Observe(StaleEntryDto entry, Target target, IReadOnlyList<TorrentSearchResult> listed, DateTime now)
    {
        var origin = _origins.Get(target.Hash);
        if (origin == null)
        {
            DateTime? added = target.Torrent.Timestamp > 0 ? DateTimeOffset.FromUnixTimeSeconds(Math.Min(target.Torrent.Timestamp, 253402300799)).UtcDateTime : null;
            var topics = StaleSignals.Recognize(target.Hash, target.Torrent.Title, target.Torrent.TorrentSize, listed, added, r => RecognitionIdentity(r, target) == null);
            if (topics.Count == 0)
            {
                entry.Origin = "unknown";
                entry.BootstrapTries++;
                entry.Topics = new List<string>();
                return; // a torrent whose page is not known says nothing by not being found
            }

            origin = new ReleaseOrigin { Topics = topics, Source = ReleaseOrigin.SourceBootstrap, RecordedUtc = now };
            _origins.Set(target.Hash, origin);
        }

        entry.Origin = "known";
        var seen = StaleSignals.Observe(origin, target.Hash, listed);
        if (seen.NewTopics.Count > 0)
        {
            origin.Topics.AddRange(seen.NewTopics);
            _origins.Set(target.Hash, origin);
        }

        entry.Topics = origin.Topics.Select(ReleaseOrigins.Describe).ToList();
        if (seen.Seen > 0)
        {
            entry.MissingCount = 0;
            entry.MissingSinceUtc = null;
            entry.ReplacedCount = 0;
            entry.ReplacedExact = false;
            entry.ReuploadTitle = null;
            entry.ReuploadSize = null;
            entry.LastSeenUtc = now;
            entry.SeenStreak++;
            entry.LastSeenSeeders = seen.SeenSeeders;
            return;
        }

        if (seen.Replaced > 0 || seen.Missing > 0)
        {
            entry.SeenStreak = 0;
        }

        if (seen.Replaced > 0)
        {
            entry.ReplacedCount++;
            entry.ReplacedExact |= seen.ReplacedExact;
            entry.ReuploadTitle = seen.Replacement?.Title;
            entry.ReuploadSize = seen.Replacement?.Size;
            entry.ReuploadSeenUtc = now;
            return;
        }

        if (seen.Missing > 0)
        {
            entry.MissingCount++;
            entry.MissingSinceUtc ??= now;
        }
    }

    // Callers hold _stateLock. Turns the signals into the state; leaves the outcome states of a replacement alone until
    // the torrent is healthy again. <paramref name="searched"/>: the torrent's release was just looked for, so its next
    // look is scheduled (a torrent that turns stale is due at once either way).
    private void Judge(StaleEntryDto entry, DateTime now, bool searched = false)
    {
        var verdict = StaleSignals.Evaluate(entry, now);
        entry.Signals = verdict.Signals.ToList();
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var interval = TimeSpan.FromHours(Math.Max(6, config.StaleCheckIntervalHours));
        if (verdict.Stale)
        {
            entry.FirstStaleUtc ??= now;
            if (entry.State is "ok" or "suspect" or "error")
            {
                entry.State = "stale";
                entry.Message = "реліз неактуальний: " + Explain(entry.Signals);
                entry.NextCheckUtc = now; // searched (and replaced) in this run when the limits allow
            }

            return;
        }

        if (entry.State is "version_added")
        {
            // The old version waits for its tracker's confirmation.
            if (searched)
            {
                entry.NextCheckUtc = now + RetryStale;
            }

            return;
        }

        entry.FirstStaleUtc = null;
        entry.NotifiedState = null;
        if (verdict.Suspect)
        {
            entry.State = "suspect";
            entry.Message = "підозра: " + Explain(entry.Signals);
        }
        else
        {
            entry.State = "ok";
            entry.Message = entry.Origin == "unknown" ? "роздачу торента не знайдено в пошуку; стежимо за відповіддю трекера" : null;
        }

        if (searched)
        {
            entry.NextCheckUtc = now + (entry.Origin == "unknown" && entry.BootstrapTries >= BootstrapTriesBeforeBackoff ? RetryUnknown : interval * HealthyFactor(entry, now));
        }
    }

    /// <summary>
    /// How much longer than the interval a healthy torrent waits for its next look: its page was seen again and again
    /// (2× after two looks in a row, 4× after three), or its tracker answered fine lately (4×). Searches are what the
    /// trackers feel; a torrent that keeps being fine is not worth one a day.
    /// </summary>
    internal static int HealthyFactor(StaleEntryDto entry, DateTime now)
    {
        if (entry.State != "ok")
        {
            return 1;
        }

        var trackerAlive = entry.TrackerVerdict == null && entry.TrackerMessage == null && entry.TrackerAtUtc is { } at && now - at <= TimeSpan.FromHours(48);
        return trackerAlive || entry.SeenStreak >= 3 ? 4 : entry.SeenStreak == 2 ? 2 : 1;
    }

    internal static string Explain(IEnumerable<string> signals)
    {
        var words = signals.Select(s => s switch
        {
            StaleSignals.SignalTrackerUnregistered => "трекер не знає торента",
            StaleSignals.SignalTrackerFrozen => "трекер закрив роздачу",
            StaleSignals.SignalTrackerPending => "роздача на модерації",
            StaleSignals.SignalReuploaded => "у роздачі новий .torrent",
            StaleSignals.SignalMissing => "роздача зникла з пошуку",
            StaleSignals.SignalNoSeeders => "немає сидів",
            _ => s
        }).ToList();
        return words.Count == 0 ? "без ознак" : string.Join(", ", words);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Replacing
    // ------------------------------------------------------------------------------------------------------------

    private enum OutcomeKind
    {
        None,
        Replaced,
        VersionAdded,

        /// <summary>The page's "new" torrent was the torrent itself (its listing only changed size): not stale after all.</summary>
        NotStale
    }

    private sealed class Outcome
    {
        public OutcomeKind Kind { get; set; }
        public bool Transient { get; set; }

        /// <summary>No other candidate is tried: the refusal was about the old placement, not about the release.</summary>
        public bool Stop { get; set; }

        /// <summary>The release's own page turned out to list the stale torrent itself (see <see cref="OutcomeKind.NotStale"/>).</summary>
        public bool SameTorrentSeen { get; set; }

        public string? Reason { get; set; }
        public TorrentSearchResult? Picked { get; set; }
        public string? Hash { get; set; }
        public PickRecorder Recorder { get; } = new();
    }

    /// <summary>A candidate: the release, whether it is the stale release's own page, and whether it may take the old one's place.</summary>
    private sealed record Candidate(TorrentSearchResult Release, bool SameTopic, bool InPlace, double Score);

    private const string GrabLimitReason = "вичерпано ліміт завантажень .torrent за прогін; продовжимо наступного разу";

    private async Task<Outcome> ReplaceAsync(
        StaleEntryDto entry, Target target, IReadOnlyDictionary<string, Target> targets, List<TorrentSearchResult> results, IReadOnlyList<TorrentSearchResult> notFree,
        PluginConfiguration config, CancellationToken ct)
    {
        var outcome = new Outcome();
        var held = await HeldAsync(ct);
        if (held == null)
        {
            outcome.Transient = true;
            outcome.Reason = "двигун недоступний";
            return outcome;
        }

        var origin = _origins.Get(target.Hash);
        var ownKeys = origin?.Topics.Select(t => t.Key).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        // What the old release was: its page's name says more than the torrent's (often a file name).
        var oldLabels = ReleaseLabels.Parse(origin?.Topics.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Title))?.Title ?? target.Torrent.Title, target.Torrent.TorrentSize);
        var staleHashes = StaleHashes();

        // A replacement is weighed by its picture only: the audio language is left to the trackers the user chose.
        var profile = QualityProfile.Current.WithoutLanguage();

        // What every candidate must be, before the quality profile: the right title, not something we hold, not a stale
        // torrent itself (the old listing of the very page, a mirror of the dead torrent).
        string? Screen(TorrentSearchResult release, bool sameTopic, out string? detail)
        {
            detail = null;
            if (!Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "no_torrent_file";
            if (!string.IsNullOrWhiteSpace(release.InfoHash) && staleHashes.Contains(TorrentHash.Normalize(release.InfoHash))) return "stale_release";
            if (origin != null && origin.Topics.Any(t => string.Equals(ReleaseOrigins.TopicKeyOf(release), t.Key, StringComparison.Ordinal) && StaleSignals.SameTorrent(release, t, target.Hash))) return "stale_release";
            if (!string.IsNullOrWhiteSpace(release.InfoHash) && held(release.InfoHash)) return "already_held";
            // A season released as a title of its own carries the season's title, not the series': only its own page's
            // new torrent replaces it, recognised as the same release name as the one downloaded.
            if (target.IsSeries && target.Entry.SeasonMap is { Count: > 0 })
            {
                var continued = sameTopic && origin != null && origin.Topics.Any(t => t.Source && !string.IsNullOrWhiteSpace(t.Title) &&
                    string.Equals(ReleaseOrigins.TopicKeyOf(release), t.Key, StringComparison.Ordinal) && SeasonTag.ReleaseKey(t.Title) == SeasonTag.ReleaseKey(release.Title));
                if (!continued)
                {
                    detail = "сезон як окремий тайтл: замінюємо лише новою роздачею тієї самої теми з тією самою назвою";
                    return "season_numbering";
                }

                return null;
            }

            // The right title, always: the release's own page may have been recognised wrongly (by its size alone).
            return target.IsSeries ? ScreenSeries(release, target) : ScreenMovie(release, target, config);
        }

        var candidates = new List<Candidate>();
        foreach (var release in results)
        {
            var sameTopic = ReleaseOrigins.TopicKeyOf(release) is { } key && ownKeys.Contains(key);
            var rejection = Screen(release, sameTopic, out var detail);
            if (rejection != null)
            {
                outcome.Recorder.Reject(release, rejection, detail);
                continue;
            }

            var labels = release.Labels ?? ReleaseLabels.Parse(release);

            // The release's own new torrent replaces it whatever the profile says (the user chose that release); any
            // other release has to pass the profile.
            var verdict = profile.Evaluate(release, episode: target.IsSeries);
            if (!verdict.Accepted && !sameTopic)
            {
                outcome.Recorder.Reject(release, verdict.Rejection!, verdict.Detail);
                continue;
            }

            // The release's own new torrent, or one at least as good, takes the old one's place; a worse picture is one more
            // version next to it.
            var inPlace = sameTopic || !StaleSignals.IsWorse(oldLabels, labels);
            var score = verdict.Accepted ? verdict.Score : profile.Score(release, labels);
            outcome.Recorder.Accept(release, score);
            candidates.Add(new Candidate(release, sameTopic, inPlace, score));
        }

        foreach (var release in notFree)
        {
            if (outcome.Recorder.Find(release) == null)
            {
                var sameTopic = ReleaseOrigins.TopicKeyOf(release) is { } key && ownKeys.Contains(key);
                outcome.Recorder.Reject(release, Screen(release, sameTopic, out _) ?? "not_freeleech");
            }
        }

        var ranked = candidates
            .OrderByDescending(c => c.SameTopic)
            .ThenByDescending(c => c.InPlace)
            .ThenByDescending(c => c.Score)
            .ThenByDescending(c => c.Release.Seeders)
            .DistinctBy(c => TorrentGrabMemory.KeyOf(c.Release) ?? c.Release.DownloadUrl)
            .Take(MaxCandidates)
            .ToList();
        if (ranked.Count == 0)
        {
            return outcome;
        }

        foreach (var candidate in ranked)
        {
            ct.ThrowIfCancellationRequested();
            var done = target.IsSeries
                ? await TrySeriesAsync(target, targets, candidate, held, outcome, ct)
                : await TryMovieAsync(target, candidate, held, config, outcome, ct);
            if (outcome.SameTorrentSeen && outcome.Kind == OutcomeKind.None)
            {
                // The page was never re-uploaded: its re-upload signal goes. Still stale on other signals (the tracker
                // dropped it), the other candidates are looked at; otherwise there is nothing to replace.
                lock (_stateLock)
                {
                    entry.ReplacedCount = 0;
                    entry.ReplacedExact = false;
                    entry.ReuploadTitle = null;
                    entry.ReuploadSize = null;
                    if (!StaleSignals.Evaluate(entry, Clock()).Stale)
                    {
                        outcome.Kind = OutcomeKind.NotStale;
                        break;
                    }
                }
            }

            if (done || outcome.Stop || outcome.Reason == GrabLimitReason)
            {
                break;
            }
        }

        return outcome;
    }

    private static string? ScreenMovie(TorrentSearchResult release, Target target, PluginConfiguration config) =>
        MovieReleaseVerifier.CheckResult(MovieOf(target), release, config.AutoPickAllowTitleMatch);

    private static string? ScreenSeries(TorrentSearchResult release, Target target)
    {
        var lib = target.Library;
        var ids = new MediaSearchIds(true, lib.Imdb, lib.Tmdb, lib.Tvdb);
        var idMatch = ids.Matches(release.ImdbId, release.TmdbId, release.TvdbId);
        if (idMatch == false) return "id_conflict";
        var phrases = new[] { lib.OriginalTitle, lib.Name }.Select(t => SearchTitles.Tokenize(t)).Where(w => w.Length > 0).ToList();
        if (idMatch == null && SearchTitles.Match(release.Title, phrases) != TitleMatch.Exact) return "title_mismatch";
        var seasons = target.Episodes.Select(e => e.Season).ToHashSet();
        var tag = SeasonTag.Parse(release.Title);
        if (tag.Seasons.Count > 0 && !seasons.All(tag.Seasons.Contains)) return "wrong_season";
        return null;
    }

    /// <summary>
    /// Why a listing is not the torrent's movie or series, for recognising a torrent's page (null: it is): its ids, or the
    /// exact title (with the year, for a movie), and the seasons. Unlike the pick of a replacement it asks nothing of the
    /// release's swarm or discount: a listing of the very torrent is what is looked for.
    /// </summary>
    internal static string? RecognitionIdentity(TorrentSearchResult release, Target target)
    {
        if (target.IsSeries)
        {
            return ScreenSeries(release, target);
        }

        var lib = target.Library;
        var idMatch = new MediaSearchIds(false, lib.Imdb, lib.Tmdb, lib.Tvdb).Matches(release.ImdbId, release.TmdbId, release.TvdbId);
        if (idMatch == false) return "id_conflict";
        if (idMatch == true) return null;
        var phrases = new[] { lib.OriginalTitle, lib.Name }.Select(t => SearchTitles.Tokenize(t)).Where(w => w.Length > 0).ToList();
        if (SearchTitles.Match(release.Title, phrases) != TitleMatch.Exact) return "title_mismatch";
        return lib.Year is > 0 && !SearchTitles.ContainsYear(release.Title, lib.Year) ? "title_or_year_mismatch" : null;
    }

    private static DiscoveryMovieDto MovieOf(Target target)
    {
        var lib = target.Library;
        return new DiscoveryMovieDto
        {
            TmdbId = lib.Tmdb ?? 0,
            ImdbId = lib.Imdb,
            Title = lib.Name,
            OriginalTitle = lib.OriginalTitle,
            Year = lib.Year,
            Titles = new[] { lib.Name, lib.OriginalTitle }.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList()
        };
    }

    /// <summary>What the grab memory knows of a release from an earlier download: a refusal to record without downloading again, or null.</summary>
    private string? FromMemory(TorrentSearchResult release, Func<string, bool> held, string? subject, Func<TorrentGrabMemory.GrabRecord, string?> check, out string? detail)
    {
        detail = null;
        if (_grabs?.Recall(release) is not { } known)
        {
            return null;
        }

        detail = "перевірено раніше";
        if (held(known.Hash))
        {
            _grabs.Refresh(release);
            return "already_held";
        }

        if (StaleHashes().Contains(known.Hash)) return "stale_release";
        if (known.RejectionFor(subject) is { } rejection) return rejection;
        var checkedOut = check(known);
        if (checkedOut == null)
        {
            detail = null;
        }

        return checkedOut;
    }

    private async Task<bool> TryMovieAsync(Target target, Candidate candidate, Func<string, bool> held, PluginConfiguration config, Outcome outcome, CancellationToken ct)
    {
        var release = candidate.Release;
        var recorder = outcome.Recorder;
        var lib = target.Library;
        var subject = TorrentGrabMemory.SubjectOf(lib.Imdb, lib.Tmdb);
        var profile = QualityProfile.Current;
        if (candidate.SameTopic && _grabs?.Recall(release) is { } knownOwn && TorrentHash.Equal(knownOwn.Hash, target.Hash))
        {
            return SameTorrentAfterAll(target, release, outcome);
        }

        var remembered = FromMemory(release, held, subject, known =>
            !candidate.SameTopic && known.MainBytes is { } bytes ? profile.CheckSize(bytes, episode: false)?.Rejection : null, out var rememberedDetail);
        if (remembered != null)
        {
            recorder.Reject(release, remembered, rememberedDetail);
            return false;
        }

        if (!GrabBudget.TryTake())
        {
            outcome.Transient = true;
            outcome.Reason = GrabLimitReason;
            return false;
        }

        var (data, metadata) = await FetchAsync(release, outcome, ct);
        if (metadata == null)
        {
            return false;
        }

        if (candidate.SameTopic && TorrentHash.Equal(metadata.Hash, target.Hash))
        {
            _grabs?.Remember(release, metadata, null, episodes: target.IsSeries);
            return SameTorrentAfterAll(target, release, outcome);
        }

        var movie = MovieOf(target);
        var fileError = MovieReleaseVerifier.CheckFiles(movie, metadata, out var main);
        _grabs?.Remember(release, metadata, fileError, main?.Length, subject: subject);
        if (held(metadata.Hash) || StaleHashes().Contains(TorrentHash.Normalize(metadata.Hash)))
        {
            recorder.Reject(release, held(metadata.Hash) ? "already_held" : "stale_release");
            return false;
        }

        if (fileError != null)
        {
            recorder.Reject(release, fileError);
            return false;
        }

        if (!candidate.SameTopic && profile.CheckSize(main!.Length, episode: false) is { } size)
        {
            recorder.Reject(release, size.Rejection!, size.Detail);
            return false;
        }

        // From the add to the placement the automatic sync must not lay the new torrent out as an item of its own.
        using var reservation = _engine.ReservePlacement(metadata.Hash);
        var torrent = await UploadAsync(data!, metadata.Hash, release.Title, target.Torrent.Category, ct);
        if (torrent == null)
        {
            recorder.Reject(release, "torrserver_rejected");
            outcome.Transient = true;
            return false;
        }

        var selected = torrent.GetEffectiveFiles().Where(f => f.Id > 0 && f.Length == main!.Length && MovieDiscoveryService.SamePath(f.Path, main.Path, metadata.Name)).ToList();
        if (selected.Count != 1)
        {
            recorder.Reject(release, torrent.GetEffectiveFiles().Count == 0 ? "metadata_pending" : "file_metadata_mismatch");
            await RemoveIfUnreferencedAsync(metadata.Hash, ct);
            outcome.Transient = true;
            return false;
        }

        var hash = TorrentHash.Normalize(metadata.Hash);
        if (StartedPlaying(target.Hash))
        {
            await RemoveIfUnreferencedAsync(hash, ct);
            return Postpone(release, outcome);
        }

        if (candidate.InPlace)
        {
            // In place: the old .strm plays the new torrent (same item, same watched state).
            var swapped = await _engine.ReplaceMovieStreamAsync(target.Hash, torrent, selected[0].Id, release.Title, ct, StrmEngine.AddedByStaleReplace);
            var temporary = IsTemporaryRefusal(swapped.ErrorMessage);
            if (!swapped.Success && swapped.ErrorMessage == StrmEngine.MovieSwapSeveralFilesMessage)
            {
                // The old torrent plays several files (a collection): the new version is added in this movie's folder and
                // the old torrent's files here go; only this movie's own file hands its watched state on.
                swapped = await AddVersionAsync(target, torrent, selected[0], release, ct);
                if (swapped.Success)
                {
                    if (MovieFileOf(target) is { } own)
                    {
                        _guard?.CarryOver(new[] { (own, swapped.StrmFilePath) });
                    }

                    await _engine.DeleteStreamByHashAsync(target.Dir, target.Hash, ct);
                }
                else
                {
                    temporary = true; // the version could not be written: a disk or engine problem, tried again soon
                }
            }

            if (!swapped.Success)
            {
                // Any other refusal says something about the old placement, not about this release: no other release
                // would fare better, so the search stops here with the reason (and comes back soon when it may pass).
                recorder.Reject(release, "write_failed", swapped.ErrorMessage);
                await RemoveIfUnreferencedAsync(hash, ct);
                outcome.Transient = temporary;
                outcome.Reason = "заміну знайдено, але поставити її на місце старої не вдалося: " + swapped.ErrorMessage;
                outcome.Stop = true;
                return false;
            }

            await RemoveOldTorrentAsync(target.Hash, ct);
            outcome.Kind = OutcomeKind.Replaced;
        }
        else
        {
            var added = await AddVersionAsync(target, torrent, selected[0], release, ct);
            if (!added.Success)
            {
                recorder.Reject(release, "write_failed", added.ErrorMessage);
                await RemoveIfUnreferencedAsync(hash, ct);
                outcome.Transient = true;
                return false;
            }

            outcome.Kind = OutcomeKind.VersionAdded;
        }

        recorder.Pick(release);
        outcome.Picked = release;
        outcome.Hash = hash;
        return true;
    }

    /// <summary>
    /// The release's own page listed the stale torrent itself after all (its listing only changed size or name): the page
    /// is recorded as it is listed now, so the next look sees it unchanged, and the candidate is not taken.
    /// </summary>
    private bool SameTorrentAfterAll(Target target, TorrentSearchResult release, Outcome outcome)
    {
        var key = ReleaseOrigins.TopicKeyOf(release);
        if (key != null && _origins.Get(target.Hash) is { } origin)
        {
            foreach (var topic in origin.Topics.Where(t => string.Equals(t.Key, key, StringComparison.Ordinal)))
            {
                topic.Size = release.Size;
                topic.Title = release.Title;
                topic.InfoHash = string.IsNullOrWhiteSpace(release.InfoHash) ? topic.InfoHash : TorrentHash.Normalize(release.InfoHash);
                topic.PublishedUtc = release.PublishDate?.ToUniversalTime() ?? topic.PublishedUtc;
            }

            _origins.Set(target.Hash, origin);
        }

        outcome.Recorder.Reject(release, "same_torrent", "сторінка досі роздає цей самий торент");
        outcome.SameTorrentSeen = true;
        return false;
    }

    // Whether a torrent is being played right now (asked again at the moment it matters, not from the run's start).
    private bool StartedPlaying(string hash) => Playing().Contains(TorrentHash.Normalize(hash));

    // The replacement waits: something started playing the stale torrent while its replacement was being fetched.
    private static bool Postpone(TorrentSearchResult release, Outcome outcome)
    {
        outcome.Recorder.Reject(release, "playing", "стара роздача зараз відтворюється");
        outcome.Transient = true;
        outcome.Reason = "стара роздача зараз відтворюється — замінимо пізніше";
        outcome.Stop = true;
        return false;
    }

    // The replaced torrent leaves the engine once nothing plays it; while it is being played it stays, and a later run
    // removes it (see RemoveReplacedAsync).
    private async Task RemoveOldTorrentAsync(string hash, CancellationToken ct)
    {
        if (!StartedPlaying(hash))
        {
            await RemoveIfUnreferencedAsync(hash, ct);
        }
    }

    /// <summary>Old torrents a replacement left in the engine because they were being played: removed now, when unused.</summary>
    private async Task RemoveReplacedAsync(IReadOnlyDictionary<string, TorrTorrent> live, IReadOnlySet<string> playing, CancellationToken ct)
    {
        List<string> leftovers;
        lock (_stateLock)
        {
            leftovers = LoadState().Items.Where(i => i.State == "replaced" && i.NewHash != null && live.ContainsKey(i.Hash) && !playing.Contains(i.Hash))
                .Select(i => i.Hash).ToList();
        }

        foreach (var hash in leftovers)
        {
            await RemoveIfUnreferencedAsync(hash, ct);
        }
    }

    // The refusals of ReplaceMovieStreamAsync that may pass on a later try (recovery of an interrupted write, a write error).
    private static bool IsTemporaryRefusal(string? message) =>
        message != null && (message.Contains("recovery pending", StringComparison.OrdinalIgnoreCase) ||
                            message.StartsWith("Failed to write", StringComparison.OrdinalIgnoreCase));

    /// <summary>The .strm of the movie itself among an old torrent's files: the file of the item, else the one named like the folder.</summary>
    private string? MovieFileOf(Target target)
    {
        var inFolder = target.Files.Where(f => string.Equals(Path.GetDirectoryName(Path.GetFullPath(f)), Path.GetFullPath(target.Dir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal)).ToList();
        if (target.Library.ItemId is { } itemId)
        {
            foreach (var file in inFolder)
            {
                try
                {
                    if (Find(file, false)?.Id == itemId)
                    {
                        return file;
                    }
                }
                catch (Exception)
                {
                    // the item is a hint
                }
            }
        }

        var folder = Path.GetFileName(target.Dir.TrimEnd(Path.DirectorySeparatorChar));
        return inFolder.FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), folder, StringComparison.OrdinalIgnoreCase))
               ?? inFolder.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).StartsWith(folder + " - ", StringComparison.OrdinalIgnoreCase));
    }

    private Task<AlternateStreamResultDto> AddVersionAsync(Target target, TorrTorrent torrent, TorrTorrentFile main, TorrentSearchResult release, CancellationToken ct)
    {
        torrent.FileStats = new List<TorrTorrentFile> { main };
        var lib = target.Library;
        return _engine.AddAlternateStreamAsync(target.Dir, torrent, new AddAlternateStreamRequestDto
        {
            TargetItemId = lib.ItemId,
            TargetFolderPath = target.Dir,
            QualityTag = TitleCleaner.ExtractQualityTag(release.Title),
            LocalizedTitle = lib.Name,
            OriginalTitle = lib.OriginalTitle,
            Year = lib.Year,
            TmdbId = lib.Tmdb,
            ImdbId = lib.Imdb,
            TorrentTitle = release.Title,
            Seeders = release.Seeders,
            Tracker = release.Indexer
        }, ct, StrmEngine.AddedByStaleReplace);
    }

    private async Task<bool> TrySeriesAsync(Target target, IReadOnlyDictionary<string, Target> targets, Candidate candidate, Func<string, bool> held, Outcome outcome, CancellationToken ct)
    {
        var release = candidate.Release;
        var recorder = outcome.Recorder;
        var profile = QualityProfile.Current;
        var seasonMap = candidate.SameTopic ? target.Entry.SeasonMap : null;
        var wanted = target.Episodes;

        if (candidate.SameTopic && _grabs?.Recall(release) is { } knownOwn && TorrentHash.Equal(knownOwn.Hash, target.Hash))
        {
            return SameTorrentAfterAll(target, release, outcome);
        }

        var remembered = FromMemory(release, held, null, known =>
        {
            if (!known.HasEpisodes) return null;
            var inside = known.EpisodeSet().Select(e => Map(seasonMap, e)).ToHashSet();
            if (!wanted.All(inside.Contains)) return "missing_episodes";
            return !candidate.SameTopic ? profile.CheckSize(known.EpisodeBytes(known.EpisodeSet()), episode: true)?.Rejection : null;
        }, out var rememberedDetail);
        if (remembered != null)
        {
            recorder.Reject(release, remembered, rememberedDetail);
            return false;
        }

        if (!GrabBudget.TryTake())
        {
            outcome.Transient = true;
            outcome.Reason = GrabLimitReason;
            return false;
        }

        var (data, metadata) = await FetchAsync(release, outcome, ct);
        if (metadata == null)
        {
            return false;
        }

        if (candidate.SameTopic && TorrentHash.Equal(metadata.Hash, target.Hash))
        {
            _grabs?.Remember(release, metadata, null, episodes: target.IsSeries);
            return SameTorrentAfterAll(target, release, outcome);
        }

        _grabs?.Remember(release, metadata, null, episodes: true);
        var hash = TorrentHash.Normalize(metadata.Hash);
        if (held(hash) || StaleHashes().Contains(hash))
        {
            recorder.Reject(release, held(hash) ? "already_held" : "stale_release");
            return false;
        }

        var all = NewEpisodesService.EpisodesInside(metadata, seasonMap);
        var lacking = wanted.Where(e => !all.Contains(e)).OrderBy(e => e).ToList();
        if (lacking.Count > 0)
        {
            recorder.Reject(release, "missing_episodes", "немає " + string.Join(", ", lacking.Take(5).Select(Tag)));
            return false;
        }

        if (!candidate.SameTopic && profile.CheckSize(NewEpisodesService.EpisodeBytes(metadata, all, seasonMap), episode: true) is { } size)
        {
            recorder.Reject(release, size.Rejection!, size.Detail);
            return false;
        }

        // What the series has before, in every folder it lies in (a series added torrent by torrent can be several), for
        // the episodes the new torrent brings that it did not have anywhere: they must not arrive marked watched.
        var folders = targets.Values.Where(t => t.IsSeries && (string.Equals(t.Dir, target.Dir, StringComparison.Ordinal) || SameSeries(t.Library, target.Library)))
            .Select(t => t.Dir).Append(target.Dir).Distinct(StringComparer.Ordinal).Where(Directory.Exists).ToList();
        var before = folders.SelectMany(dir => _engine.ListSeriesEpisodes(dir)).Where(f => f.Hash != null)
            .SelectMany(f => Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Select(e => (f.Season, e)))
            .ToHashSet();

        // From the add to the placement the automatic sync must not lay the new torrent out as a series of its own.
        using var reservation = _engine.ReservePlacement(hash);
        var torrent = await UploadAsync(data!, hash, release.Title, target.Torrent.Category, ct);
        if (torrent == null)
        {
            recorder.Reject(release, "torrserver_rejected");
            outcome.Transient = true;
            return false;
        }

        if (StartedPlaying(target.Hash))
        {
            await RemoveIfUnreferencedAsync(hash, ct);
            return Postpone(release, outcome);
        }

        SeriesTorrentResultDto added;
        if (torrent.GetEffectiveFiles().Count == 0)
        {
            added = new SeriesTorrentResultDto { Pending = true };
        }
        else if (candidate.InPlace)
        {
            added = await _engine.ReplaceSeriesTorrentsAsync(target.Dir, torrent, new[] { target.Hash }, ct, StrmEngine.AddedByStaleReplace, seasonMap: seasonMap);
        }
        else
        {
            added = await _engine.AddTorrentToSeriesAsync(target.Dir, torrent, ct, StrmEngine.AddedByStaleReplace, seasonMap: seasonMap);
        }

        if (!added.Success || added.Pending)
        {
            // A failed add was taken back by the engine (overwritten episodes included): only a pending registration is
            // left to forget. Blindly deleting the new hash's files could remove episodes the old torrent still plays.
            if (added.Pending)
            {
                await _engine.DeleteTorrentFilesAsync(hash, ct);
            }

            await RemoveIfUnreferencedAsync(hash, ct);
            recorder.Reject(release, added.Pending ? "metadata_pending" : added.Failure == SeriesTorrentFailure.InvalidSeasonMap ? "season_numbering" : "write_failed",
                added.Failure == SeriesTorrentFailure.InvalidSeasonMap ? added.Message : null);
            outcome.Transient = true;
            return false;
        }

        // Only the seasons the old torrent played: an episode of another season the pack brings along is left as
        // Jellyfin finds it (as the switch to the preferred audio language does).
        var oldSeasons = target.Episodes.Select(e => e.Season).ToHashSet();
        var fresh = all.Where(e => oldSeasons.Contains(e.Season) && !before.Contains(e)).ToHashSet();
        if (fresh.Count > 0)
        {
            _guard?.MarkFresh(_engine.ListSeriesEpisodes(target.Dir)
                .Where(f => TorrentHash.Equal(f.Hash, hash) && Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Any(e => fresh.Contains((f.Season, e))))
                .Select(f => f.Path));
        }

        if (candidate.InPlace)
        {
            await RemoveOldTorrentAsync(target.Hash, ct);
        }

        recorder.Pick(release);
        outcome.Kind = candidate.InPlace ? OutcomeKind.Replaced : OutcomeKind.VersionAdded;
        outcome.Picked = release;
        outcome.Hash = hash;
        return true;
    }

    // Callers hold _stateLock.
    private void Settle(StaleEntryDto entry, Target target, Outcome outcome, StaleRunReport report)
    {
        var now = Clock();
        (entry.Candidates, entry.RejectionCounts) = outcome.Recorder.Build();
        entry.LastCandidatesUtc = now;
        var what = target.IsSeries && target.Episodes.Count > 0
            ? $"{entry.Name}, {string.Join(", ", target.Episodes.Select(e => e.Season).Distinct().OrderBy(s => s).Select(s => "сезон " + s))}"
            : entry.Name;
        switch (outcome.Kind)
        {
            case OutcomeKind.Replaced:
                entry.State = "replaced";
                entry.NewHash = outcome.Hash;
                entry.NewTitle = outcome.Picked?.Title;
                entry.ReplacedUtc = now;
                entry.NextCheckUtc = null;
                entry.Message = "замінено: " + outcome.Picked?.Title;
                report.Replaced++;
                report.Changes.Add(what);
                _logger.LogInformation("Stale torrent {Hash} of '{Name}' replaced by {New}", entry.Hash, entry.Name, outcome.Hash);
                _notifier?.Publish(NotificationKind.StaleReplaced,
                    $"♻️ Замінено неактуальну роздачу: {what}\nБуло: {entry.ReleaseTitle}\nСтало: {outcome.Picked?.Title}");
                return;

            case OutcomeKind.VersionAdded:
                entry.State = "version_added";
                entry.NewHash = outcome.Hash;
                entry.NewTitle = outcome.Picked?.Title;
                entry.ReplacedUtc = now;
                entry.NextCheckUtc = now + RetryStale;
                entry.Message = "додано версію нижчої якості; стара лишається, доки трекер не підтвердить, що її видалено";
                report.VersionsAdded++;
                report.Changes.Add(what);
                _logger.LogInformation("Stale torrent {Hash} of '{Name}': a lower-quality version {New} was added next to it", entry.Hash, entry.Name, outcome.Hash);
                _notifier?.Publish(NotificationKind.StaleReplaced,
                    $"♻️ Додано версію нижчої якості, бо стара роздача неактуальна: {what}\nСтара: {entry.ReleaseTitle}\nНова: {outcome.Picked?.Title}");
                return;

            case OutcomeKind.NotStale:
                entry.State = "ok";
                entry.FirstStaleUtc = null;
                entry.NotifiedState = null;
                entry.Signals = StaleSignals.Evaluate(entry, now).Signals.ToList();
                entry.NextCheckUtc = now + TimeSpan.FromHours(Math.Max(6, (Plugin.Instance?.Configuration ?? new PluginConfiguration()).StaleCheckIntervalHours));
                entry.Message = "сторінка роздачі досі роздає цей самий торент (у пошуку змінився лише розмір чи назва)";
                return;

            default:
                entry.State = "no_replacement";
                entry.NextCheckUtc = now + (outcome.Transient ? RetrySoon : RetryStale);
                entry.Message = outcome.Stop && outcome.Reason != null
                    ? "реліз неактуальний; " + outcome.Reason
                    : "реліз неактуальний, заміни не знайдено" + (outcome.Reason != null ? " (" + outcome.Reason + ")" : string.Empty);
                if (!outcome.Transient)
                {
                    NotifyOnce(entry, outcome.Stop && outcome.Reason != null
                        ? $"⚠️ Реліз неактуальний, {outcome.Reason}: {what}\n{entry.ReleaseTitle}"
                        : $"⚠️ Реліз неактуальний, заміни не знайдено: {what}\n{entry.ReleaseTitle}\nЧому неактуальний: {Explain(entry.Signals)}");
                }

                return;
        }
    }

    private void NotifyOnce(StaleEntryDto entry, string text)
    {
        if (entry.NotifiedState == entry.State)
        {
            return;
        }

        entry.NotifiedState = entry.State;
        _notifier?.Publish(NotificationKind.StaleAttention, text, "stale:" + entry.Hash + ":" + entry.State);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Retiring the old version
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A lower-quality version was added next to a stale torrent; once the old torrent's tracker confirms it no longer
    /// tracks it, and the new version is written and its torrent's file list known, the old version goes (its watched
    /// state carried to the new version's files).
    /// </summary>
    private async Task RetireOldVersionsAsync(IReadOnlyDictionary<string, Target> targets, IReadOnlyDictionary<string, TorrTorrent> live, IReadOnlySet<string> playing, StaleRunReport report, CancellationToken ct)
    {
        List<StaleEntryDto> waiting;
        var now = Clock();
        lock (_stateLock)
        {
            waiting = LoadState().Items.Where(i => i.State == "version_added" && i.NewHash != null && targets.ContainsKey(i.Hash) &&
                                                   StaleSignals.TrackerConfirmed(i, now)).ToList();
        }

        foreach (var entry in waiting)
        {
            ct.ThrowIfCancellationRequested();
            var target = targets[entry.Hash];
            if (playing.Contains(entry.Hash) || !live.TryGetValue(entry.NewHash!, out var fresh) || fresh.GetEffectiveFiles().Count == 0)
            {
                continue;
            }

            var newFiles = _engine.GetManifestEntry(entry.NewHash!)?.AllFiles().Where(File.Exists).ToList() ?? new List<string>();
            if (newFiles.Count == 0)
            {
                continue;
            }

            // Watched state: each old file to the new file of the same episode (a movie: its one file).
            var moves = new List<(string From, string To)>();
            if (target.IsSeries)
            {
                var episodes = _engine.ListSeriesEpisodes(target.Dir);
                var newByEpisode = new Dictionary<(int Season, int Episode), string>();
                foreach (var file in episodes.Where(f => TorrentHash.Equal(f.Hash, entry.NewHash)))
                {
                    for (var e = file.Episode; e <= Math.Max(file.Episode, file.LastEpisode); e++)
                    {
                        newByEpisode.TryAdd((file.Season, e), file.Path);
                    }
                }

                // The old torrent goes only when the new version covers every episode it plays, and it plays nothing
                // outside this folder: deleting it must never take an episode away.
                var oldFiles = episodes.Where(f => TorrentHash.Equal(f.Hash, entry.Hash)).ToList();
                var everywhere = _engine.BuildStrmIndex().TryGetValue(entry.Hash, out var indexed) ? indexed.Where(File.Exists).ToList() : new List<string>();
                var uncovered = oldFiles.Where(f => Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Any(e => !newByEpisode.ContainsKey((f.Season, e)))).ToList();
                var elsewhere = everywhere.Where(p => !oldFiles.Any(f => string.Equals(Path.GetFullPath(f.Path), Path.GetFullPath(p), StringComparison.Ordinal))).ToList();
                if (oldFiles.Count == 0 || uncovered.Count > 0 || elsewhere.Count > 0)
                {
                    lock (_stateLock)
                    {
                        entry.Message = uncovered.Count > 0
                            ? "нова версія не має всіх серій старої (" + string.Join(", ", uncovered.Take(5).Select(f => Tag((f.Season, f.Episode)))) + "); стара лишається"
                            : "стара роздача грає й файли поза цією текою; стара лишається";
                        SaveState();
                    }

                    continue;
                }

                moves.AddRange(oldFiles.Select(f => (f.Path, newByEpisode[(f.Season, f.Episode)])));
            }
            else
            {
                moves.AddRange(target.Files.Select(f => (f, newFiles[0])));
            }

            // Looked at again right before anything goes: playback may have started since the run began.
            if (StartedPlaying(entry.Hash) || StartedPlaying(entry.NewHash!))
            {
                continue;
            }

            _guard?.CarryOver(moves);
            var removed = target.IsSeries
                ? await _engine.DeleteTorrentFilesAsync(entry.Hash, ct) > 0
                : await _engine.DeleteStreamByHashAsync(target.Dir, entry.Hash, ct);
            if (!removed)
            {
                continue;
            }

            await RemoveIfUnreferencedAsync(entry.Hash, ct);
            lock (_stateLock)
            {
                entry.State = "replaced";
                entry.ReplacedUtc = Clock();
                entry.NextCheckUtc = null;
                entry.Message = "стару мертву версію прибрано; лишилася нова: " + entry.NewTitle;
                SaveState();
            }

            report.Replaced++;
            _logger.LogInformation("The dead old version {Hash} of '{Name}' was removed; {New} stays", entry.Hash, entry.Name, entry.NewHash);
            _notifier?.Publish(NotificationKind.StaleReplaced, $"🧹 Прибрано мертву стару версію: {entry.Name}\nБула: {entry.ReleaseTitle}\nЛишилася: {entry.NewTitle}");
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------------------------

    // The torrents known to be stale (and those replaced lately): never taken as a replacement.
    private HashSet<string> StaleHashes()
    {
        lock (_stateLock)
        {
            return LoadState().Items.Where(i => i.State is not ("ok" or "suspect"))
                .Select(i => TorrentHash.Normalize(i.Hash)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    private bool PlayedByAll(Target target)
    {
        try
        {
            var items = target.IsSeries
                ? _engine.ListSeriesEpisodes(target.Dir).Where(f => TorrentHash.Equal(f.Hash, target.Hash)).Select(f => Find(f.Path, false)).ToList()
                : target.Files.Select(f => Find(f, false)).ToList();
            return items.Count > 0 && items.All(i => i != null && (IsPlayedByAll != null ? IsPlayedByAll(i) : _plays?.PlayedByAll(i) == true));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private IReadOnlySet<string> Playing()
    {
        if (PlayingHashes != null)
        {
            return PlayingHashes();
        }

        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_sessions == null)
        {
            return hashes;
        }

        try
        {
            foreach (var session in _sessions.Sessions)
            {
                var paths = new List<string?> { session.FullNowPlayingItem?.Path, session.NowPlayingItem?.Path };
                if (Guid.TryParse(session.PlayState?.MediaSourceId, out var sourceId))
                {
                    paths.Add(_library.GetItemById(sourceId)?.Path);
                }

                foreach (var path in paths.Where(p => p != null && p.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)))
                {
                    if (StrmHash(path!) is { } hash)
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

    /// <summary>Whether a torrent is in the engine or the library already; null when the engine cannot be asked.</summary>
    private async Task<Func<string, bool>?> HeldAsync(CancellationToken ct)
    {
        var list = await _torr.ListTorrentsAsync(ct);
        if (list == null)
        {
            return null;
        }

        var library = _engine.BuildStrmIndex();
        return hash => list.Any(t => TorrentHash.Equal(t.Hash, hash)) || (library.TryGetValue(hash, out var used) && used.Any(File.Exists));
    }

    private async Task<(byte[]? Bytes, TorrentMetadata? Metadata)> FetchAsync(TorrentSearchResult release, Outcome outcome, CancellationToken ct)
    {
        byte[]? bytes;
        try
        {
            if (!Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            {
                outcome.Recorder.Reject(release, "no_torrent_file");
                return (null, null);
            }

            // The resolver downloads the link once and keeps the file: a second request would be a second grab.
            var resolved = await _links.ResolveAsync(release.DownloadUrl, ct);
            if (resolved.Success && resolved.FetchFailed)
            {
                outcome.Transient = true;
                outcome.Recorder.Reject(release, "metadata_unavailable");
                return (null, null);
            }

            bytes = resolved.Success ? resolved.TorrentFile : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            outcome.Transient = true;
            outcome.Recorder.Reject(release, "metadata_unavailable");
            return (null, null);
        }

        var metadata = bytes == null ? null : TorrentMetadata.Read(bytes);
        if (metadata == null)
        {
            outcome.Recorder.Reject(release, bytes == null ? "no_torrent_file" : "metadata_unavailable");
            return (null, null);
        }

        if (!string.IsNullOrWhiteSpace(release.InfoHash) && !TorrentHash.Equal(metadata.Hash, release.InfoHash))
        {
            _grabs?.Remember(release, metadata, "hash_mismatch");
            outcome.Recorder.Reject(release, "hash_mismatch");
            return (null, null);
        }

        return (bytes, metadata);
    }

    private async Task<TorrTorrent?> UploadAsync(byte[] bytes, string hash, string title, string? category, CancellationToken ct)
    {
        var torrent = await _torr.AddTorrentFileAsync(bytes, title.Length > 200 ? title[..200] : title, null, category ?? string.Empty, true, ct);
        if (torrent == null || !TorrentHash.Equal(torrent.Hash, hash))
        {
            return null;
        }

        for (var poll = 0; torrent.GetEffectiveFiles().Count == 0 && poll < 5; poll++)
        {
            await Task.Delay(PollDelay, ct);
            torrent = await _torr.GetTorrentAsync(hash, ct) ?? torrent;
        }

        return torrent;
    }

    private async Task RemoveIfUnreferencedAsync(string hash, CancellationToken ct)
    {
        var index = _engine.BuildStrmIndex();
        if (index.TryGetValue(hash, out var files) && files.Any(File.Exists))
        {
            return;
        }

        if (!await _torr.RemoveTorrentAsync(hash, ct))
        {
            _logger.LogWarning("The engine did not remove the unused torrent {Hash}", hash);
        }
    }

    private static (int Season, int Episode) Map(IReadOnlyDictionary<int, int>? seasonMap, (int Season, int Episode) episode) =>
        seasonMap != null && episode.Season > 0 && seasonMap.TryGetValue(episode.Season, out var mapped) ? (mapped, episode.Episode) : episode;

    private static string Tag((int Season, int Episode) e) => $"S{e.Season:D2}E{e.Episode:D2}";

    private static bool SameSeries(LibraryInfo a, LibraryInfo b) =>
        (a.ItemId != null && a.ItemId == b.ItemId) || (a.Tmdb != null && a.Tmdb == b.Tmdb) || (a.Tvdb != null && a.Tvdb == b.Tvdb) || (a.Imdb != null && a.Imdb == b.Imdb);

    // A release name as a search query: letters and digits only, at most 100 characters.
    internal static string NameQuery(string name)
    {
        var words = string.Join(' ', new string(name.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return words.Length <= 100 ? words : words[..100].TrimEnd();
    }

    private static bool PathEquals(string? a, string? b) =>
        a != null && b != null && string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);

    private static string? StrmHash(string path)
    {
        try
        {
            return TorrentHash.TryExtractFromStrm(File.ReadAllText(path), out var hash) ? TorrentHash.Normalize(hash) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int? ParseId(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    // ------------------------------------------------------------------------------------------------------------
    // State (small JSON file in the plugin data folder)
    // ------------------------------------------------------------------------------------------------------------

    private StateFile LoadState()
    {
        if (_state != null)
        {
            return _state;
        }

        try
        {
            if (File.Exists(_statePath))
            {
                _state = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_statePath)) ?? new StateFile();
                _state.Items.RemoveAll(i => i == null || !TorrentHash.IsValid(TorrentHash.Normalize(i.Hash ?? string.Empty)));
                foreach (var item in _state.Items)
                {
                    item.Hash = TorrentHash.Normalize(item.Hash);

                    // A state of an earlier build that weighed the audio language: looked for again like any other.
                    if (item.State == "worse_only")
                    {
                        item.State = "no_replacement";
                    }
                }

                return _state;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The stale-release state file could not be read ({Type}); starting empty", ex.GetType().Name);
        }

        _state = new StateFile();
        return _state;
    }

    // Callers hold _stateLock.
    private void SaveState()
    {
        try
        {
            var temp = _statePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(LoadState()));
            File.Move(temp, _statePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The stale-release state file could not be written ({Type})", ex.GetType().Name);
        }
    }
}
