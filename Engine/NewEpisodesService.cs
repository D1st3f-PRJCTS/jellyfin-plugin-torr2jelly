using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One series as the new-episode check sees it. Shown on the settings page.</summary>
public sealed class EpisodeWatchDto
{
    public string Key { get; set; } = string.Empty;
    public Guid? ItemId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? TmdbId { get; set; }

    /// <summary>complete | missing | added | placeholder | disabled | no_id | error.</summary>
    public string State { get; set; } = string.Empty;
    public List<string> Missing { get; set; } = new();
    public string? Message { get; set; }
    public string? LastAdded { get; set; }
    public DateTime? LastAddedUtc { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime? NextCheckUtc { get; set; }

    /// <summary>When the episodes now missing were first seen missing: the longer ago, the rarer the search.</summary>
    public DateTime? MissingSinceUtc { get; set; }

    /// <summary>The releases the last search looked at and what was made of them (see <see cref="PickCandidateDto"/>).</summary>
    public List<PickCandidateDto> Candidates { get; set; } = new();

    /// <summary>How many releases the last search refused for each reason.</summary>
    public Dictionary<string, int> RejectionCounts { get; set; } = new();

    public DateTime? LastCandidatesUtc { get; set; }

    /// <summary>
    /// When a full run last saw the series in Jellyfin's library. A series that is not seen (a disk that was briefly
    /// gone, a scan in progress) keeps its state for <see cref="NewEpisodesService.ForgetAfter"/>.
    /// </summary>
    public DateTime? LastSeenUtc { get; set; }
}

public sealed class EpisodesRunReport
{
    public int Checked { get; set; }
    public int Searched { get; set; }
    public int Added { get; set; }
    public List<string> Changes { get; set; } = new();
}

/// <summary>
/// Adds the episodes of the library's series as they air. For every series whose latest season is behind what TMDb
/// says has aired it searches the trackers (same rules as every search: tracker rules, freeleech), reads the candidate
/// .torrent to see which episodes are really inside, and adds it to the series folder.
///
/// Single episodes, seasons and multi-season packs are all candidates: what counts is that the .torrent holds an
/// episode the library lacks. Ukrainian trackers re-release a season under the same topic with one more episode each
/// week, and the old torrent stops being tracked: a new torrent of the same release (same name, other counters) that
/// contains everything the old one has replaces it in place, so the episode files keep their names (and with them the
/// Jellyfin items and watched state). Every other release is added next to what is there; episodes it shares with the
/// library become second versions, which Jellyfin groups under the episode.
/// </summary>
public sealed class NewEpisodesService
{
    private const int MaxCandidates = 5;
    private const int MaxPassesPerSeries = 8;
    private static readonly TimeSpan RetryMissing = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryStale = TimeSpan.FromHours(24);
    private static readonly TimeSpan RecheckEnded = TimeSpan.FromDays(14);
    private static readonly TimeSpan RetryError = TimeSpan.FromHours(1);

    /// <summary>How long the state of a series that Jellyfin no longer lists is kept (audit F14).</summary>
    internal static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(30);

    private const string TmdbKeyPrefix = "tmdb:";

    private readonly WatchedStateGuard? _guard;
    private readonly Notifier? _notifier;
    private readonly AudioUpgradeService? _audio;
    private readonly TorrentGrabMemory? _grabs;
    private readonly ItemRefresher? _refresher;
    private readonly RequestStore? _requests;
    private readonly TmdbClient _tmdb;
    private readonly StrmEngine _engine;
    private readonly TorrentSearchService _search;
    private readonly TorrClientService _torr;
    private readonly TorrentLinkResolver _links;
    private readonly IHttpClientFactory _factory;
    private readonly ILibraryManager _library;
    private readonly ILogger<NewEpisodesService> _logger;
    private readonly string _statePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private Dictionary<string, EpisodeWatchDto>? _state;

    /// <summary>Pause between two series that needed a tracker search (indexer rate limits).</summary>
    internal TimeSpan SearchDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Wait between looks at TorrServer while it reads a just-added torrent's file list.</summary>
    internal TimeSpan PollDelay { get; set; } = TimeSpan.FromSeconds(1);

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>.torrent files downloaded per run at most: every download is a grab on a private tracker.</summary>
    internal int MaxGrabsPerRun { get; set; } = 30;

    public NewEpisodesService(
        TmdbClient tmdb,
        StrmEngine engine,
        TorrentSearchService search,
        TorrClientService torr,
        TorrentLinkResolver links,
        IHttpClientFactory factory,
        ILibraryManager library,
        IApplicationPaths paths,
        ILogger<NewEpisodesService> logger,
        WatchedStateGuard? guard = null,
        Notifier? notifier = null,
        AudioUpgradeService? audio = null,
        TorrentGrabMemory? grabs = null,
        RequestStore? requests = null,
        ItemRefresher? refresher = null)
    {
        _refresher = refresher;
        _guard = guard;
        _notifier = notifier;
        _audio = audio;
        _grabs = grabs;
        _requests = requests;
        _tmdb = tmdb;
        _engine = engine;
        _search = search;
        _torr = torr;
        _links = links;
        _factory = factory;
        _library = library;
        _logger = logger;
        _statePath = Path.Combine(paths.DataPath, "torr2jelly-episodes.json");
    }

    private sealed record SeriesRef(Guid ItemId, string Name, string? OriginalTitle, int? Year, string Dir, string? Imdb, int? Tvdb, int? Tmdb);

    /// <param name="SeasonMap">For a season released as a title of its own (see <see cref="SeasonTitle"/>): its files' season one is the season searched.</param>
    private sealed record Candidate(TorrentSearchResult Release, bool SameRelease, double Score, IReadOnlyDictionary<int, int>? SeasonMap = null);

    // The English season names of a series (TMDb), for a configured language in which a season is only "Сезон 2".
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (DateTime At, IReadOnlyDictionary<int, string> Names)> _englishSeasonNames = new();
    private static readonly TimeSpan SeasonNamesFor = TimeSpan.FromHours(24);

    // The TMDb description of the series checked last (for the .nfo of a series placeholder).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _overviews = new(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------------------------------------------------
    // Public surface
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>The state of every series seen by the last runs, most recently added first.</summary>
    public List<EpisodeWatchDto> Status()
    {
        lock (_stateLock)
        {
            // Copies: callers (the API) blank the server paths, which must not reach the saved state. A series the last
            // full run did not see is kept for a while (see ForgetMissingSeries) but not shown.
            var states = LoadState().Values.ToList();
            var lastRun = states.Max(s => s.LastSeenUtc);
            return states
                .Where(s => lastRun == null || s.LastSeenUtc == null || s.LastSeenUtc >= lastRun)
                .Select(s => JsonSerializer.Deserialize<EpisodeWatchDto>(JsonSerializer.Serialize(s))!)
                .OrderByDescending(s => s.State == "missing")
                .ThenByDescending(s => s.LastAddedUtc ?? DateTime.MinValue)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// One pass over the library's series. <paramref name="force"/> ignores the per-series schedule (the "check now"
    /// button); <paramref name="onlyItem"/> limits the pass to one series.
    /// </summary>
    public async Task<EpisodesRunReport> RunAsync(bool force, Guid? onlyItem, CancellationToken ct, IProgress<double>? progress = null)
    {
        var report = new EpisodesRunReport();
        await _gate.WaitAsync(ct);
        using var budget = GrabBudget.Begin(MaxGrabsPerRun);
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var all = ListSeries();
            var series = all.Where(s => onlyItem == null || s.ItemId == onlyItem).ToList();
            var now = Clock();
            var keys = all.ToDictionary(s => s.Dir, s => KeyOf(s, all), StringComparer.OrdinalIgnoreCase);
            var due = series
                .Select(s => (Series: s, State: StateOf(s, keys[s.Dir], all, onlyItem == null ? now : null)))
                .Where(x => force || x.State.NextCheckUtc == null || x.State.NextCheckUtc <= now)
                .OrderBy(x => x.State.NextCheckUtc ?? DateTime.MinValue)
                .ToList();
            ForgetMissingSeries(keys.Values.ToHashSet(StringComparer.OrdinalIgnoreCase), onlyItem, all.Count, now);
            var limit = Math.Max(1, config.AutoEpisodesMaxSeriesPerRun);

            for (var i = 0; i < due.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (item, state) = due[i];
                var searched = false;
                try
                {
                    var siblings = all.Where(other => other.Dir != item.Dir && SameSeries(other, item)).ToList();
                    searched = await CheckSeriesAsync(item, siblings, state, config, report, report.Searched < limit || onlyItem != null, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Codes and type names only: tracker links and TMDb URLs carry keys.
                    _logger.LogWarning("New-episode check of '{Name}' failed ({Type})", item.Name, ex.GetType().Name);
                    state.State = "error";
                    state.Message = ex is TmdbException tmdb ? "TMDb: " + tmdb.Message : "помилка перевірки, див. журнал Jellyfin";
                    state.LastCheckedUtc = Clock();
                    state.NextCheckUtc = Clock() + RetryError;
                }

                // What a series placeholder waits for, in its tvshow.nfo: the TV apps show it on the item.
                await WriteStatusAsync(item, state, ct);
                report.Checked++;
                SaveState();
                progress?.Report(100.0 * (i + 1) / due.Count);
                if (searched)
                {
                    report.Searched++;
                    if (i + 1 < due.Count && SearchDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(SearchDelay, ct);
                    }
                }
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
    // One series
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Returns true when the trackers were searched (counts against the per-run limit).</summary>
    private async Task<bool> CheckSeriesAsync(SeriesRef item, IReadOnlyList<SeriesRef> siblings, EpisodeWatchDto state, PluginConfiguration config, EpisodesRunReport report, bool maySearch, CancellationToken ct)
    {
        var now = Clock();
        state.LastCheckedUtc = now;
        state.Message = null;

        var tmdbId = item.Tmdb;
        if (tmdbId == null && (item.Imdb != null || item.Tvdb != null))
        {
            tmdbId = await _tmdb.FindSeriesIdAsync(item.Imdb, item.Tvdb, ct);
        }

        state.TmdbId = tmdbId;
        if (tmdbId == null)
        {
            return Rest(state, "no_id", "у Jellyfin немає TMDb, IMDb чи TVDB id цього серіалу", now + RetryStale);
        }

        if (config.AutoEpisodesDisabledSeries.Contains(tmdbId.Value.ToString(CultureInfo.InvariantCulture)))
        {
            return Rest(state, "disabled", "стеження вимкнено", now + RetryStale);
        }

        var files = _engine.ListSeriesEpisodes(item.Dir);
        var real = files.Where(f => f.Hash != null).ToList();

        // The same series in several folders (torrents added one by one, each as an item of its own) is one series:
        // what any folder has is not missing, and new episodes go to the folder that already has the most.
        var elsewhere = new List<StrmEngine.SeriesEpisodeFile>();
        foreach (var twin in siblings)
        {
            var theirs = _engine.ListSeriesEpisodes(twin.Dir).Where(f => f.Hash != null).ToList();
            if (theirs.Count > real.Count || (theirs.Count == real.Count && string.CompareOrdinal(twin.Dir, item.Dir) < 0))
            {
                return Rest(state, "duplicate", $"той самий серіал лежить у кількох теках; нові серії додаються в «{Path.GetFileName(twin.Dir)}»", now + RetryStale);
            }

            elsewhere.AddRange(theirs);
        }

        // A placeholder somebody asked for (an approved request) is searched for even when placeholders are not.
        if (real.Count == 0 && !config.AutoEpisodesFillPlaceholders && _requests?.IsRequestedSeries(tmdbId) != true)
        {
            return Rest(state, "placeholder", "серіал лише заглушкою; автоприв'язку заглушок вимкнено", now + RetryStale);
        }

        var airing = await _tmdb.GetSeriesStateAsync(tmdbId.Value, ct);
        _overviews[item.Dir] = airing.Overview;
        if (EpisodeCoverage.LooksAbsolute(real.Concat(elsewhere), airing))
        {
            // An anime pack numbered 1..N across TMDb's seasons: compared season by season it would look like most of
            // the series is missing, and every check would search the trackers (and wake the pack in TorrServer).
            var count = EpisodeCoverage.AbsoluteCount(real.Concat(elsewhere));
            var total = EpisodeCoverage.AiredTotal(airing);
            state.MissingSinceUtc = null;
            var recheck = airing.Ended ? now + RecheckEnded : now + Interval(config);
            return count >= total
                ? Rest(state, "complete", $"абсолютна нумерація: усі {total} серій є", recheck)
                : Rest(state, "disabled", $"абсолютна нумерація: є серії 1–{count}, TMDb рахує {total} по сезонах; автопошук для такої нумерації вимкнено", recheck);
        }

        var have = Episodes(real.Concat(elsewhere));
        var firstSeason = real.Count == 0 ? 1 : Math.Max(1, real.Concat(elsewhere).Max(f => f.Season));
        var missing = new SortedSet<(int Season, int Episode)>();
        for (var season = firstSeason; season <= airing.LastSeason; season++)
        {
            for (var episode = 1; episode <= airing.Aired(season); episode++)
            {
                if (!have.Contains((season, episode)))
                {
                    missing.Add((season, episode));
                }
            }
        }

        state.Missing = missing.Select(Tag).ToList();
        if (missing.Count == 0)
        {
            state.MissingSinceUtc = null;
            var next = airing.Ended ? now + RecheckEnded : now + Interval(config);
            return Rest(state, "complete", airing.Ended ? "серіал завершено, усі серії є" : "усі серії, що вийшли, є", next);
        }

        state.MissingSinceUtc ??= now;
        state.State = "missing";
        if (!maySearch)
        {
            state.Message = "чекає черги: ліміт серіалів на один запуск";
            state.NextCheckUtc = now;
            return false;
        }

        // Episodes often come one torrent each: keep going while a pass adds something.
        var outcome = new AddOutcome();
        var recorder = new PickRecorder();
        for (var pass = 0; pass < MaxPassesPerSeries && missing.Count > 0; pass++)
        {
            var target = missing.Min.Season;
            var wanted = missing.Where(m => m.Season == target).ToHashSet();
            AddOutcome step;
            using (var drops = SearchDropScope.Begin())
            {
                step = await FindAndAddAsync(item, airing, real, elsewhere, wanted, target, config, recorder, drops, ct);
            }

            (state.Candidates, state.RejectionCounts) = recorder.Build();
            state.LastCandidatesUtc = Clock();
            outcome.Reason = step.Reason;
            outcome.Transient = step.Transient;
            if (step.Added.Count == 0)
            {
                break;
            }

            outcome.Added.UnionWith(step.Added);
            outcome.Replaced += step.Replaced;
            outcome.ReleaseTitle = step.ReleaseTitle;
            outcome.Picked = step.Picked;
            outcome.SeasonTitle = step.SeasonTitle ?? outcome.SeasonTitle;
            missing.ExceptWith(step.Added);
            real = _engine.ListSeriesEpisodes(item.Dir).Where(f => f.Hash != null).ToList();
        }

        if (outcome.Added.Count > 0)
        {
            var added = string.Join(", ", outcome.Added.OrderBy(e => e).Select(Tag));
            state.State = "added";
            state.LastAdded = added;
            state.LastAddedUtc = Clock();
            state.Message = outcome.Replaced > 0 ? $"додано {added}; роздачу сезону оновлено" : $"додано {added}";
            if (outcome.SeasonTitle is { } titled)
            {
                state.Message += $" (реліз під назвою сезону «{titled.Names[0]}»: S01 → S{titled.Season:D2})";
            }
            state.Missing = missing.Select(Tag).ToList();
            state.MissingSinceUtc = state.Missing.Count > 0 ? Clock() : null;
            state.NextCheckUtc = Clock() + (state.Missing.Count > 0 ? RetryMissing : Interval(config));
            report.Added += outcome.Added.Count;
            report.Changes.Add($"{item.Name}: {added}");
            _logger.LogInformation("New episodes of '{Name}': {Episodes} ({Release})", item.Name, added, outcome.ReleaseTitle);
            var labels = outcome.Picked?.Labels;
            _notifier?.Publish(NotificationKind.EpisodeAdded, $"📺 {item.Name}: додано {added}\n{ReleaseLabels.Summary(labels, QualityProfile.Current.AudioLanguage)}\n{outcome.ReleaseTitle}".Replace("\n\n", "\n"));
            return true;
        }

        state.Message = outcome.Reason;
        var waited = now - (state.MissingSinceUtc ?? now);
        state.NextCheckUtc = now + (outcome.Transient ? RetryError : EpisodeCoverage.RetryAfter(waited));
        return true;
    }

    private sealed class AddOutcome
    {
        public HashSet<(int Season, int Episode)> Added { get; } = new();
        public int Replaced { get; set; }

        /// <summary>The season was taken from a release under its own title (renumbered).</summary>
        public SeasonTitle? SeasonTitle { get; set; }
        public string? ReleaseTitle { get; set; }
        public TorrentSearchResult? Picked { get; set; }
        public string Reason { get; set; } = "на трекерах ще немає роздачі з цими серіями";

        /// <summary>The search or TorrServer failed: try again soon instead of backing off.</summary>
        public bool Transient { get; set; }
    }

    private async Task<AddOutcome> FindAndAddAsync(
        SeriesRef item,
        TmdbSeriesState airing,
        List<StrmEngine.SeriesEpisodeFile> real,
        List<StrmEngine.SeriesEpisodeFile> elsewhere,
        HashSet<(int Season, int Episode)> wanted,
        int season,
        PluginConfiguration config,
        PickRecorder recorder,
        SearchDropScope drops,
        CancellationToken ct)
    {
        var outcome = new AddOutcome();
        var profile = QualityProfile.Current;
        var ids = new MediaSearchIds(true, item.Imdb, airing.TmdbId, item.Tvdb);
        var titles = new[] { item.OriginalTitle, airing.OriginalName, item.Name, airing.Name }
            .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var results = await _search.SearchForItemAsync(ids, titles!, item.Year ?? airing.FirstAirYear, true, ct);

        // A season the trackers release as a title of its own ("Show: Other Worlds (2021) S01"): searched by that title
        // too, and taken renumbered when the release proves to be it (see SeasonTitle).
        var seasonTitle = await SeasonTitleAsync(item, airing, season, ct);
        if (seasonTitle != null)
        {
            var queries = new List<string?>();
            foreach (var series in new[] { item.OriginalTitle, airing.OriginalName, item.Name, airing.Name }.Where(t => !string.IsNullOrWhiteSpace(t)))
            {
                queries.AddRange(seasonTitle.Names.Select(name => series + " " + name));
            }

            var extra = await _search.SearchForItemAsync(new MediaSearchIds(true, null, null), queries.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), seasonTitle.Year, true, ct);
            results = TorrentSearchService.MergeDistinct(results, extra);
        }

        // The releases the season's episodes come from now, by name: a release with the same name and other counters
        // is the tracker's updated copy of it.
        // A torrent that TorrServer or the library already holds belongs to something else (another folder, a movie
        // version, a manual add): it is never taken, and above all never cleaned up after.
        var before = await _torr.ListTorrentsAsync(ct);
        if (before == null)
        {
            outcome.Transient = true;
            outcome.Reason = $"{BackendNames.UkTitle()} недоступний";
            return outcome;
        }

        // The titles come from TorrServer's list: "get" would load every one of these torrents into the swarm for
        // TorrentDisconnectTimeout. "get" is only for a torrent the plugin has just added.
        var owners = real.Where(f => f.Season == season).Select(f => f.Hash!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var keyOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in real.Select(f => f.Hash!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var playing = before.FirstOrDefault(t => TorrentHash.Equal(t.Hash, owner));
            if (!string.IsNullOrWhiteSpace(playing?.Title))
            {
                keyOf[owner] = SeasonTag.ReleaseKey(playing.Title);
            }
        }

        var ownerKeys = owners.Where(keyOf.ContainsKey).Select(o => keyOf[o]).ToHashSet(StringComparer.Ordinal);

        var haveLast = real.Where(f => f.Season == season).Select(f => f.LastEpisode).DefaultIfEmpty(0).Max();
        var phrases = titles.Select(t => SearchTitles.Tokenize(t)).Where(words => words.Length > 0).ToList();

        var library = _engine.BuildStrmIndex();
        bool Held(string hash) => before.Any(t => TorrentHash.Equal(t.Hash, hash)) || (library.TryGetValue(hash, out var used) && used.Any(File.Exists));

        // Why a release is not a candidate (null: it is), before the quality profile looks at it.
        string? Screen(TorrentSearchResult release, out string? detail, out bool same)
        {
            detail = null;
            same = false;
            if (!Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                return "no_torrent_file";
            }

            // The right series: its id on the release, or (trackers that file no ids) its exact title in the name.
            var idMatch = ids.Matches(release.ImdbId, release.TmdbId, release.TvdbId);
            if (idMatch == false)
            {
                return "id_conflict";
            }

            if (idMatch == null && SearchTitles.Match(release.Title, phrases) != TitleMatch.Exact)
            {
                return "title_mismatch";
            }

            var tag = SeasonTag.Parse(release.Title);
            if (tag.Seasons.Count > 0 && !tag.Seasons.Contains(season))
            {
                detail = $"{string.Join(", ", tag.Seasons.Take(5).Select(n => $"S{n:D2}"))}, а потрібен S{season:D2}";
                return "wrong_season";
            }

            if (tag.Seasons.Count == 1 && tag.LastEpisode is { } last && last <= haveLast)
            {
                detail = $"до E{last:D2}, а є до E{haveLast:D2}";
                return "nothing_new"; // says itself it has nothing we lack
            }

            if (!string.IsNullOrWhiteSpace(release.InfoHash) && Held(release.InfoHash))
            {
                return "already_held"; // a torrent we already have, here or elsewhere
            }

            same = ownerKeys.Contains(SeasonTag.ReleaseKey(release.Title));
            if (!same && owners.Count > 0 && !config.AutoEpisodesAllowOtherRelease)
            {
                return "other_release";
            }

            return null;
        }

        // A release of the season under its own title (SeasonTitle.Matches): true, with null when it is a candidate or a
        // code when it may not be taken. False for every other release, the usual rules apply to it; a release that
        // carries the season's title but is no such release (numbered as the series, another id, no year) is one of
        // them: only when the usual rules refuse it too is it reported as season_numbering (titledDetail says why).
        bool ScreenSeasonTitled(TorrentSearchResult release, out string? rejection, out string? detail, out bool same, out string? titledDetail)
        {
            rejection = null;
            detail = null;
            same = false;
            titledDetail = null;
            if (seasonTitle == null)
            {
                return false;
            }

            if (!seasonTitle.Matches(release, airing.TmdbId, item.Tvdb, out titledDetail))
            {
                return false;
            }

            if (!Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                rejection = "no_torrent_file";
                return true;
            }

            var tag = SeasonTag.Parse(release.Title);
            if (tag.LastEpisode is { } last && last <= haveLast)
            {
                detail = $"до E{last:D2}, а є до E{haveLast:D2}";
                rejection = "nothing_new";
                return true;
            }

            if (!string.IsNullOrWhiteSpace(release.InfoHash) && Held(release.InfoHash))
            {
                rejection = "already_held";
                return true;
            }

            same = ownerKeys.Contains(SeasonTag.ReleaseKey(release.Title));
            if (!same && owners.Count > 0 && !config.AutoEpisodesAllowOtherRelease)
            {
                rejection = "other_release";
            }

            return true;
        }

        var candidates = new List<Candidate>();
        foreach (var release in results)
        {
            if (ScreenSeasonTitled(release, out var titledRejection, out var titledDetail, out var titledSame, out var notTitled))
            {
                if (titledRejection != null)
                {
                    recorder.Reject(release, titledRejection, titledDetail);
                    continue;
                }

                var titledVerdict = profile.Evaluate(release, episode: true);
                if (!titledVerdict.Accepted && !titledSame)
                {
                    recorder.Reject(release, titledVerdict.Rejection!, titledVerdict.Detail);
                    continue;
                }

                var titledScore = titledVerdict.Accepted ? titledVerdict.Score : profile.Score(release, release.Labels!);
                recorder.Accept(release, titledScore);
                candidates.Add(new Candidate(release, titledSame, titledScore, seasonTitle!.SeasonMap));
                continue;
            }

            var rejection = Screen(release, out var detail, out var same);
            if (rejection != null)
            {
                // Carries the season's title but is neither that release nor one the usual rules take: say why.
                recorder.Reject(release, notTitled != null ? "season_numbering" : rejection, notTitled ?? detail);
                continue;
            }

            // The right series and season: now the quality profile (audio language, resolution, size per episode).
            // The tracker's updated copy of the release the season comes from is the release the user already has: it
            // keeps replacing it in place whatever the profile says, which only ranks it.
            var verdict = profile.Evaluate(release, episode: true);
            if (!verdict.Accepted && !same)
            {
                recorder.Reject(release, verdict.Rejection!, verdict.Detail);
                continue;
            }

            var score = verdict.Accepted ? verdict.Score : profile.Score(release, release.Labels!);
            recorder.Accept(release, score);
            candidates.Add(new Candidate(release, same, score));
        }

        // Releases the search dropped as not freeleech: said as such when they would have been candidates.
        foreach (var release in drops.NotFreeleech)
        {
            if (recorder.Find(release) == null)
            {
                string? rejection;
                string? detail;
                if (!ScreenSeasonTitled(release, out rejection, out detail, out _, out var notTitled))
                {
                    rejection = Screen(release, out detail, out _);
                    if (rejection != null && notTitled != null)
                    {
                        (rejection, detail) = ("season_numbering", notTitled);
                    }
                }

                recorder.Reject(release, rejection ?? "not_freeleech", rejection == null ? null : detail);
            }
        }

        // The release the season comes from first (same picture, same voices), then the profile's score.
        var ranked = candidates
            .OrderByDescending(c => c.SameRelease)
            .ThenByDescending(c => c.Score)
            .ThenByDescending(c => c.Release.Seeders)
            .ThenBy(c => c.Release.Title, StringComparer.Ordinal)
            .DistinctBy(c => TorrentGrabMemory.KeyOf(c.Release) ?? c.Release.DownloadUrl)
            .Take(MaxCandidates)
            .ToList();
        if (ranked.Count == 0)
        {
            outcome.Reason = ExplainNoCandidate(recorder) ?? outcome.Reason;
            return outcome;
        }

        var current = Episodes(real);
        var otherFolders = Episodes(elsewhere);
        var byOwner = real.GroupBy(f => f.Hash!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Episodes(g), StringComparer.OrdinalIgnoreCase);
        var sawNothingNew = false;

        foreach (var candidate in ranked)
        {
            ct.ThrowIfCancellationRequested();
            var release = candidate.Release;

            // A .torrent downloaded before (same link, same size) is judged on what it showed then: a download is a grab.
            if (_grabs?.Recall(release) is { } known)
            {
                if (Held(known.Hash))
                {
                    _grabs!.Refresh(release); // held: its record must not grow old and send it back to the tracker
                    recorder.Reject(release, "already_held");
                    continue;
                }

                if (known.RejectionFor(null) is { } knownRejection)
                {
                    recorder.Reject(release, knownRejection, "перевірено раніше");
                    continue;
                }

                if (profile.RequiresLanguage && known.ExternalFileFor(profile.AudioLanguage) is { } knownExternal && !candidate.SameRelease)
                {
                    recorder.Reject(release, "preferred_audio_external_only", ExternalAudio.Detail(knownExternal, profile.AudioLanguage));
                    continue;
                }

                if (known.HasEpisodes && candidate.SeasonMap != null && seasonTitle != null)
                {
                    // A season under its own title, checked on what its files showed (TMDb's length is read each time).
                    var raw = known.EpisodeSet();
                    var lastRaw = raw.Count == 0 ? 0 : raw.Max(e => e.Episode);
                    if (raw.Any(e => e.Season != 1) || (seasonTitle.EpisodeCount > 0 && lastRaw > seasonTitle.EpisodeCount))
                    {
                        recorder.Reject(release, "season_numbering", "перевірено раніше");
                        continue;
                    }
                }

                if (known.HasEpisodes)
                {
                    // The memory keeps the files' own numbers; a renumbered season counts in the series' numbers.
                    var knownGain = known.EpisodeSet().Where(e => wanted.Contains(Map(candidate.SeasonMap, e))).ToList();
                    if (knownGain.Count == 0)
                    {
                        sawNothingNew = true;
                        recorder.Reject(release, "no_wanted_episodes", "перевірено раніше");
                        continue;
                    }

                    if (!candidate.SameRelease && profile.CheckSize(known.EpisodeBytes(knownGain), episode: true) is { } knownSize)
                    {
                        recorder.Reject(release, knownSize.Rejection!, knownSize.Detail);
                        continue;
                    }
                }
            }

            if (!GrabBudget.TryTake())
            {
                outcome.Transient = true;
                outcome.Reason = "вичерпано ліміт завантажень .torrent за прогін; продовжимо наступного разу";
                break;
            }

            byte[]? bytes;
            try
            {
                (bytes, var failed) = await DownloadAsync(release.DownloadUrl, ct);
                if (failed)
                {
                    // The tracker or indexer did not answer properly: try again soon, not in hours.
                    outcome.Transient = true;
                    recorder.Reject(release, "metadata_unavailable");
                    continue;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                outcome.Transient = true;
                recorder.Reject(release, "metadata_unavailable");
                continue;
            }

            var metadata = bytes == null ? null : TorrentMetadata.Read(bytes);
            if (metadata == null)
            {
                recorder.Reject(release, bytes == null ? "no_torrent_file" : "metadata_unavailable");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(release.InfoHash) && !TorrentHash.Equal(metadata.Hash, release.InfoHash))
            {
                _grabs?.Remember(release, metadata, "hash_mismatch");
                recorder.Reject(release, "hash_mismatch");
                continue;
            }

            // The language only as a separate audio file: a .strm plays the video alone, so it does not count.
            var externalAudio = ExternalAudio.TrackFile(metadata, profile.AudioLanguage);
            _grabs?.Remember(release, metadata, null, episodes: true);
            if (Held(metadata.Hash))
            {
                recorder.Reject(release, "already_held");
                continue;
            }

            if (externalAudio != null && profile.RequiresLanguage && !candidate.SameRelease)
            {
                recorder.Reject(release, "preferred_audio_external_only", ExternalAudio.Detail(externalAudio, profile.AudioLanguage));
                continue;
            }

            // A season under its own title: its files must be season one only and fit the season TMDb describes.
            if (candidate.SeasonMap != null && seasonTitle?.CheckFiles(VideoPaths(metadata)) is { } numbering)
            {
                recorder.Reject(release, "season_numbering", numbering);
                continue;
            }

            var inside = EpisodesInside(metadata, candidate.SeasonMap);
            var gain = inside.Where(wanted.Contains).ToHashSet();
            if (gain.Count == 0)
            {
                sawNothingNew = true;
                recorder.Reject(release, "no_wanted_episodes");
                continue;
            }

            // The name rarely says how big one episode is: the files do (not for the release the season comes from).
            if (!candidate.SameRelease && profile.CheckSize(EpisodeBytes(metadata, gain, candidate.SeasonMap), episode: true) is { } sizeVerdict)
            {
                recorder.Reject(release, sizeVerdict.Rejection!, sizeVerdict.Detail);
                continue;
            }

            // The tracker's updated copy of a release we play (same name, other counters, every old episode inside)
            // replaces it: the old torrent stops being tracked. Anything else is added next to what is there; an
            // episode that is already there becomes a second version of it, which Jellyfin groups under the episode.
            var key = SeasonTag.ReleaseKey(release.Title);
            var superseded = byOwner
                .Where(o => o.Value.Count > 0 && o.Value.IsSubsetOf(inside) && keyOf.TryGetValue(o.Key, out var k) && k == key)
                .Select(o => o.Key)
                .ToList();

            var category = _engine.GetCategoryNameForPath(item.Dir) ?? string.Empty;
            // From the add to the placement the automatic sync must not lay the new torrent out as a series of its own.
            using var reservation = _engine.ReservePlacement(metadata.Hash);
            var torrent = await _torr.AddTorrentFileAsync(bytes!, Truncate(release.Title, 200), null, category, true, ct);
            if (torrent == null || !TorrentHash.Equal(torrent.Hash, metadata.Hash))
            {
                outcome.Transient = true;
                outcome.Reason = "TorrServer не прийняв торент";
                recorder.Reject(release, "torrserver_rejected");
                continue;
            }

            for (var poll = 0; torrent.GetEffectiveFiles().Count == 0 && poll < 5; poll++)
            {
                await Task.Delay(PollDelay, ct);
                torrent = await _torr.GetTorrentAsync(metadata.Hash, ct) ?? torrent;
            }

            SeriesTorrentResultDto added;
            if (torrent.GetEffectiveFiles().Count == 0)
            {
                added = new SeriesTorrentResultDto { Pending = true };
            }
            else if (superseded.Count > 0)
            {
                added = await _engine.ReplaceSeriesTorrentsAsync(item.Dir, torrent, superseded, ct, StrmEngine.AddedByAutoEpisodes, seasonMap: candidate.SeasonMap);
            }
            else
            {
                added = await _engine.AddTorrentToSeriesAsync(item.Dir, torrent, ct, StrmEngine.AddedByAutoEpisodes, seasonMap: candidate.SeasonMap);
            }

            if (!added.Success || added.Pending)
            {
                // Nothing may be left half-done: a registered torrent without files would be written by a later
                // sync next to the old episodes instead of over them. A failed add was taken back by the engine,
                // overwritten episodes included, so only a pending registration is left to forget; deleting the new
                // hash's files blindly could remove episodes the old torrent still plays (audit F5).
                if (added.Pending)
                {
                    await _engine.DeleteTorrentFilesAsync(metadata.Hash, ct);
                }

                await RemoveIfUnreferencedAsync(metadata.Hash, ct);

                outcome.Transient = true;
                outcome.Reason = added.Pending ? "TorrServer ще не прочитав список файлів торента" : "не вдалося записати серії, див. журнал Jellyfin";
                recorder.Reject(release, added.Pending ? "metadata_pending" : added.Failure == SeriesTorrentFailure.InvalidSeasonMap ? "season_numbering" : "write_failed",
                    added.Failure == SeriesTorrentFailure.InvalidSeasonMap ? added.Message : null);
                continue;
            }

            foreach (var old in superseded)
            {
                await RemoveIfUnreferencedAsync(old, ct);
            }

            foreach (var episode in inside.Where(e => !current.Contains(e) && !otherFolders.Contains(e)))
            {
                outcome.Added.Add(episode);
            }

            // Episodes that were not in the library before must not arrive marked watched (see WatchedStateGuard).
            var freshFiles = _engine.ListSeriesEpisodes(item.Dir)
                .Where(f => TorrentHash.Equal(f.Hash, metadata.Hash) && Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Any(e => outcome.Added.Contains((f.Season, e))))
                .Select(f => f.Path)
                .ToList();
            _guard?.MarkFresh(freshFiles);

            // Taken without the preferred audio language: the switch to a version in it looks for one later.
            if (profile.AudioLanguage.Length > 0 && !profile.HasPreferredAudio(release.Labels))
            {
                _audio?.NoteAddedWithoutPreferredAudio(_engine.ListSeriesEpisodes(item.Dir).Where(f => TorrentHash.Equal(f.Hash, metadata.Hash)).Select(f => f.Path), release.Title);
            }

            recorder.Pick(release);
            outcome.Picked = release;
            outcome.SeasonTitle = candidate.SeasonMap != null ? seasonTitle : null;
            outcome.Replaced = superseded.Count;
            outcome.ReleaseTitle = release.Title;
            outcome.Transient = false;
            return outcome;
        }

        if (sawNothingNew && !outcome.Transient)
        {
            outcome.Reason = "знайдені роздачі ще не містять цих серій";
        }

        return outcome;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------------------------

    private static bool Rest(EpisodeWatchDto state, string code, string message, DateTime next)
    {
        state.State = code;
        state.Message = message;
        state.NextCheckUtc = next;
        state.Candidates = new List<PickCandidateDto>();
        state.RejectionCounts = new Dictionary<string, int>();
        if (code != "complete")
        {
            state.Missing = new List<string>();
        }

        return false;
    }

    /// <summary>
    /// The message for a search whose releases were all refused, when the reason is one the user can act on: the
    /// releases exist, but without the preferred audio language, outside the quality profile, or not freeleech.
    /// </summary>
    internal static string? ExplainNoCandidate(PickRecorder recorder)
    {
        var (_, counts) = recorder.Build(0);
        if (counts.ContainsKey("no_preferred_audio"))
        {
            return "роздачі з цими серіями вже є, але без озвучки бажаною мовою; чекаємо на такий реліз";
        }

        if (counts.Keys.Any(k => k is "resolution_too_high" or "too_large" or "too_small" or "dv_without_hdr"))
        {
            return "роздачі з цими серіями є, але жодна не підходить під профіль якості";
        }

        if (counts.ContainsKey("not_freeleech"))
        {
            return "роздачі з цими серіями є, але не freeleech";
        }

        return null;
    }

    /// <summary>
    /// The size of one of the <paramref name="episodes"/> (in the series' numbers, <paramref name="seasonMap"/> applied)
    /// in the torrent: its video files, on average.
    /// </summary>
    internal static long? EpisodeBytes(TorrentMetadata metadata, IReadOnlySet<(int Season, int Episode)> episodes, IReadOnlyDictionary<int, int>? seasonMap = null)
    {
        var lengths = metadata.Files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).GroupBy(f => f.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Length, StringComparer.Ordinal);
        var sizes = new List<long>();
        foreach (var file in LayoutPlanner.EpisodesOf(lengths.Keys, seasonMap))
        {
            var count = file.LastEpisode - file.Episode + 1;
            if (Enumerable.Range(file.Episode, count).Any(e => episodes.Contains((file.Season, e))))
            {
                sizes.Add(lengths[file.Path] / Math.Max(1, count));
            }
        }

        return sizes.Count == 0 ? null : (long)sizes.Average();
    }

    private static TimeSpan Interval(PluginConfiguration config) => TimeSpan.FromMinutes(Math.Max(15, config.AutoEpisodesIntervalMinutes));

    private static string Tag((int Season, int Episode) e) => $"S{e.Season:D2}E{e.Episode:D2}";

    private static string Truncate(string? text, int max) => string.IsNullOrEmpty(text) ? string.Empty : text.Length <= max ? text : text[..max];

    private static HashSet<(int Season, int Episode)> Episodes(IEnumerable<StrmEngine.SeriesEpisodeFile> files)
    {
        var set = new HashSet<(int, int)>();
        foreach (var file in files)
        {
            for (var episode = file.Episode; episode <= Math.Max(file.Episode, file.LastEpisode); episode++)
            {
                set.Add((file.Season, episode));
            }
        }

        return set;
    }

    /// <summary>
    /// The episodes a torrent holds, numbered exactly as the library names them (<see cref="LayoutPlanner.EpisodesOf"/>),
    /// with <paramref name="seasonMap"/> applied.
    /// </summary>
    internal static HashSet<(int Season, int Episode)> EpisodesInside(TorrentMetadata metadata, IReadOnlyDictionary<int, int>? seasonMap = null)
    {
        var set = new HashSet<(int, int)>();
        foreach (var file in LayoutPlanner.EpisodesOf(VideoPaths(metadata), seasonMap))
        {
            for (var episode = file.Episode; episode <= file.LastEpisode; episode++)
            {
                set.Add((file.Season, episode));
            }
        }

        return set;
    }

    /// <summary>
    /// Puts the state of a series that is only a placeholder into its tvshow.nfo (see <see cref="PlaceholderStatusNfo"/>),
    /// or takes it out once the series has episodes. A series with episodes keeps its .nfo as it is: only the
    /// plugin's own line would ever be removed from it. Written only when the line changes.
    /// </summary>
    private async Task WriteStatusAsync(SeriesRef item, EpisodeWatchDto state, CancellationToken ct)
    {
        var nfo = Path.Combine(item.Dir, "tvshow.nfo");
        try
        {
            if (_engine.ListSeriesEpisodes(item.Dir).Any(f => f.Hash != null))
            {
                // The series has episodes now: only the plugin's own line and tag come out, of the .nfo and the item.
                await _engine.UpdateNfoAsync(nfo, PlaceholderStatusNfo.Clear, ct);
                if (_refresher != null)
                {
                    await _refresher.ApplyStatusAsync(item.Dir, isFolder: true, null, null, ct);
                }

                return;
            }

            // A state goes only into a series that is nothing but the plugin's placeholder, inside a category folder: a
            // real series of the user's (videos, no plugin streams), one without ids or not watched, is never written.
            var status = StatusLine(state);
            if (status == null || !_engine.IsPlaceholderOnlyFolder(item.Dir))
            {
                return;
            }

            _overviews.TryRemove(item.Dir, out var overview);
            if (overview == null && state.TmdbId is { } tmdbId && PlaceholderStatusNfo.Read(File.Exists(nfo) ? await File.ReadAllTextAsync(nfo, ct) : null) == null)
            {
                // The first line ever written: a plot in the .nfo takes the place of TMDb's description, which goes below it.
                try
                {
                    overview = (await _tmdb.GetSeriesStateAsync(tmdbId, ct)).Overview;
                }
                catch (TmdbException)
                {
                    overview = null;
                }
            }

            await _engine.UpdateNfoAsync(nfo, current => PlaceholderStatusNfo.Apply(current, status, overview), ct);

            // The .nfo does not reach the item in every Jellyfin release (see ItemRefresher): the item is set as well.
            if (_refresher != null)
            {
                await _refresher.ApplyStatusAsync(item.Dir, isFolder: true, status, overview, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write the state of series placeholder {Dir}", item.Dir);
        }
    }

    /// <summary>The state line of a series placeholder: no time of day or next check in it, so it changes only with the state.</summary>
    internal static string? StatusLine(EpisodeWatchDto state) => state.State switch
    {
        "missing" or "added" => (state.MissingSinceUtc is { } since ? $"шукаємо роздачу з {since.ToLocalTime():dd.MM.yyyy}" : "шукаємо роздачу") +
                                (string.IsNullOrWhiteSpace(state.Message) ? "." : $": {state.Message}."),
        "placeholder" => "автопошук для заглушок серіалів вимкнено в налаштуваннях.",
        "disabled" => "стеження за серіалом вимкнено.",
        "complete" => "ще не вийшло жодної серії.",
        "error" or "no_id" => "автопошук не вдається" + (string.IsNullOrWhiteSpace(state.Message) ? "." : $": {state.Message}."),
        _ => null
    };

    /// <summary>The paths of a torrent's video files.</summary>
    internal static List<string> VideoPaths(TorrentMetadata metadata) =>
        metadata.Files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).Select(f => f.Path).ToList();

    /// <summary>An episode in the files' own numbers, in the series' numbers.</summary>
    private static (int Season, int Episode) Map(IReadOnlyDictionary<int, int>? seasonMap, (int Season, int Episode) episode) =>
        (LayoutPlanner.MapSeason(seasonMap, episode.Season), episode.Episode);

    /// <summary>
    /// The season of a series as a title of its own (see <see cref="SeasonTitle"/>), or null. The season's name comes
    /// from TMDb in the configured language and, when that is not English, in English too (a season without a
    /// translation is only "Сезон 2" there); a failed English lookup only leaves the configured one.
    /// </summary>
    private async Task<SeasonTitle?> SeasonTitleAsync(SeriesRef item, TmdbSeriesState airing, int season, CancellationToken ct)
    {
        if (season < 2 || !airing.Seasons.TryGetValue(season, out var info) || info.Year is not > 0)
        {
            return null;
        }

        var names = new List<string?> { info.Name };
        if (!TmdbClient.ConfiguredLanguage().StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            var now = Clock();
            if (!_englishSeasonNames.TryGetValue(airing.TmdbId, out var cached) || now - cached.At >= SeasonNamesFor)
            {
                try
                {
                    cached = (now, await _tmdb.GetSeasonNamesAsync(airing.TmdbId, "en-US", ct));
                    _englishSeasonNames[airing.TmdbId] = cached;
                }
                catch (TmdbException)
                {
                    cached = (now, new Dictionary<int, string>());
                }
            }

            names.Add(cached.Names.TryGetValue(season, out var english) ? english : null);
        }

        return SeasonTitle.For(season, info, names, new[] { item.OriginalTitle, airing.OriginalName, item.Name, airing.Name });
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
            _logger.LogWarning("TorrServer did not remove the replaced torrent {Hash}", hash);
        }
    }

    // The resolver downloads the link once and keeps the .torrent file: a second request would count as a second
    // download on a private tracker. A magnet (or a link that gave no file) has no file list to check before adding.
    private async Task<(byte[]? Bytes, bool Failed)> DownloadAsync(string link, CancellationToken ct)
    {
        var resolved = await _links.ResolveAsync(link, ct);
        return resolved.Success ? (resolved.TorrentFile, resolved.FetchFailed) : (null, false);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private List<SeriesRef> ListSeries()
    {
        var list = new List<SeriesRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in LibraryItems.Query(_library, new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, Recursive = true }))
        {
            var dir = item.Path;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || !seen.Add(dir) || !_engine.IsValidSeriesDirectory(dir, out _))
            {
                continue;
            }

            list.Add(new SeriesRef(
                item.Id,
                item.Name ?? Path.GetFileName(dir),
                item.OriginalTitle,
                item.ProductionYear,
                dir,
                MediaSearchIds.NormalizeImdb(item.GetProviderId(MetadataProvider.Imdb)),
                ParseId(item.GetProviderId(MetadataProvider.Tvdb)),
                ParseId(item.GetProviderId(MetadataProvider.Tmdb))));
        }

        return list;
    }

    private static bool SameSeries(SeriesRef a, SeriesRef b) =>
        (a.Tmdb != null && a.Tmdb == b.Tmdb) || (a.Tvdb != null && a.Tvdb == b.Tvdb) || (a.Imdb != null && a.Imdb == b.Imdb);

    private static int? ParseId(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    // ------------------------------------------------------------------------------------------------------------
    // State (what was checked when; small JSON file in the plugin data folder)
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The state key of a series: its TMDb id, so the history survives a renamed folder (audit F14). The same series in
    /// several folders keeps one state per folder (its path), since each folder is checked on its own.
    /// </summary>
    private static string KeyOf(SeriesRef item, IReadOnlyList<SeriesRef> all) =>
        item.Tmdb is { } tmdb && all.Count(other => other.Tmdb == tmdb) == 1
            ? TmdbKeyPrefix + tmdb.ToString(CultureInfo.InvariantCulture)
            : item.Dir;

    private EpisodeWatchDto StateOf(SeriesRef item, string key, IReadOnlyList<SeriesRef> all, DateTime? seen)
    {
        lock (_stateLock)
        {
            var state = LoadState();
            if (!state.TryGetValue(key, out var entry))
            {
                // A state saved under the folder path (older versions, or before the series had a TMDb id), or under
                // the old path of a folder that was renamed since: carried over to the new key.
                var listed = all.Select(s => s.Dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var legacy = key != item.Dir && state.TryGetValue(item.Dir, out var byPath)
                    ? byPath
                    : key.StartsWith(TmdbKeyPrefix, StringComparison.Ordinal)
                        ? state.Values.FirstOrDefault(e => !e.Key.StartsWith(TmdbKeyPrefix, StringComparison.Ordinal) && e.TmdbId == item.Tmdb && !listed.Contains(e.Key))
                        : null;
                if (legacy != null)
                {
                    state.Remove(legacy.Key);
                    entry = legacy;
                }
                else
                {
                    entry = new EpisodeWatchDto();
                }

                entry.Key = key;
                state[key] = entry;
            }

            entry.ItemId = item.ItemId;
            entry.Name = item.Name;
            if (seen != null)
            {
                entry.LastSeenUtc = seen;
            }

            return entry;
        }
    }

    /// <summary>
    /// Forgets the state of series a full run no longer finds, but only after <see cref="ForgetAfter"/>: a library that
    /// is briefly incomplete (a mount that dropped, a scan in progress) must not reset every schedule and set off a
    /// burst of tracker searches. A run that lists no series at all forgets nothing.
    /// </summary>
    private void ForgetMissingSeries(HashSet<string> listedKeys, Guid? onlyItem, int listedCount, DateTime now)
    {
        if (onlyItem != null || listedCount == 0)
        {
            return;
        }

        lock (_stateLock)
        {
            var state = LoadState();
            foreach (var entry in state.Values.Where(e => !listedKeys.Contains(e.Key)).ToList())
            {
                if (entry.LastSeenUtc == null)
                {
                    // Saved by an older version: the grace period starts now.
                    entry.LastSeenUtc = now;
                }
                else if (now - entry.LastSeenUtc.Value >= ForgetAfter)
                {
                    state.Remove(entry.Key);
                }
            }
        }
    }

    private Dictionary<string, EpisodeWatchDto> LoadState()
    {
        if (_state != null)
        {
            return _state;
        }

        try
        {
            if (File.Exists(_statePath))
            {
                var list = JsonSerializer.Deserialize<List<EpisodeWatchDto>>(File.ReadAllText(_statePath)) ?? new List<EpisodeWatchDto>();
                _state = list.Where(e => !string.IsNullOrWhiteSpace(e.Key)).GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                return _state;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The new-episode state file could not be read ({Type}); starting empty", ex.GetType().Name);
        }

        _state = new Dictionary<string, EpisodeWatchDto>(StringComparer.OrdinalIgnoreCase);
        return _state;
    }

    private void SaveState()
    {
        lock (_stateLock)
        {
            try
            {
                var temp = _statePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(LoadState().Values.ToList()));
                File.Move(temp, _statePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The new-episode state file could not be written ({Type})", ex.GetType().Name);
            }
        }
    }
}
