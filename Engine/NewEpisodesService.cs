using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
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
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);
    private static readonly TimeSpan RecheckEnded = TimeSpan.FromDays(14);
    private static readonly TimeSpan RetryError = TimeSpan.FromHours(1);

    private readonly WatchedStateGuard? _guard;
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
        WatchedStateGuard? guard = null)
    {
        _guard = guard;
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

    private sealed record Candidate(TorrentSearchResult Release, bool SameRelease, bool Ukrainian);

    // ------------------------------------------------------------------------------------------------------------
    // Public surface
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>The state of every series seen by the last runs, most recently added first.</summary>
    public List<EpisodeWatchDto> Status()
    {
        lock (_stateLock)
        {
            // Copies: callers (the API) blank the server paths, which must not reach the saved state.
            return LoadState().Values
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
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var all = ListSeries();
            var series = all.Where(s => onlyItem == null || s.ItemId == onlyItem).ToList();
            ForgetMissingSeries(series, onlyItem);
            var now = Clock();
            var due = series
                .Select(s => (Series: s, State: StateOf(s)))
                .Where(x => force || x.State.NextCheckUtc == null || x.State.NextCheckUtc <= now)
                .OrderBy(x => x.State.NextCheckUtc ?? DateTime.MinValue)
                .ToList();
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

        if (real.Count == 0 && !config.AutoEpisodesFillPlaceholders)
        {
            return Rest(state, "placeholder", "серіал лише заглушкою; автоприв'язку заглушок вимкнено", now + RetryStale);
        }

        var airing = await _tmdb.GetSeriesStateAsync(tmdbId.Value, ct);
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
        for (var pass = 0; pass < MaxPassesPerSeries && missing.Count > 0; pass++)
        {
            var target = missing.Min.Season;
            var wanted = missing.Where(m => m.Season == target).ToHashSet();
            var step = await FindAndAddAsync(item, airing, real, elsewhere, wanted, target, config, ct);
            outcome.Reason = step.Reason;
            outcome.Transient = step.Transient;
            if (step.Added.Count == 0)
            {
                break;
            }

            outcome.Added.UnionWith(step.Added);
            outcome.Replaced += step.Replaced;
            outcome.ReleaseTitle = step.ReleaseTitle;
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
            state.Missing = missing.Select(Tag).ToList();
            state.MissingSinceUtc = state.Missing.Count > 0 ? Clock() : null;
            state.NextCheckUtc = Clock() + (state.Missing.Count > 0 ? RetryMissing : Interval(config));
            report.Added += outcome.Added.Count;
            report.Changes.Add($"{item.Name}: {added}");
            _logger.LogInformation("New episodes of '{Name}': {Episodes} ({Release})", item.Name, added, outcome.ReleaseTitle);
            return true;
        }

        state.Message = outcome.Reason;
        var waited = now - (state.MissingSinceUtc ?? now);
        state.NextCheckUtc = now + (outcome.Transient ? RetryError : waited >= StaleAfter ? RetryStale : RetryMissing);
        return true;
    }

    private sealed class AddOutcome
    {
        public HashSet<(int Season, int Episode)> Added { get; } = new();
        public int Replaced { get; set; }
        public string? ReleaseTitle { get; set; }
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
        CancellationToken ct)
    {
        var outcome = new AddOutcome();
        var ids = new MediaSearchIds(true, item.Imdb, airing.TmdbId, item.Tvdb);
        var titles = new[] { item.OriginalTitle, airing.OriginalName, item.Name, airing.Name }
            .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var results = await _search.SearchForItemAsync(ids, titles!, item.Year ?? airing.FirstAirYear, true, ct);

        // The releases the season's episodes come from now, by name: a release with the same name and other counters
        // is the tracker's updated copy of it.
        // A torrent that TorrServer or the library already holds belongs to something else (another folder, a movie
        // version, a manual add): it is never taken, and above all never cleaned up after.
        var before = await _torr.ListTorrentsAsync(ct);
        if (before == null)
        {
            outcome.Transient = true;
            outcome.Reason = "TorrServer недоступний";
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

        var candidates = new List<Candidate>();
        foreach (var release in results)
        {
            if (!Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                continue;
            }

            // The right series: its id on the release, or (trackers that file no ids) its exact title in the name.
            var idMatch = ids.Matches(release.ImdbId, release.TmdbId, release.TvdbId);
            if (idMatch == false || (idMatch == null && SearchTitles.Match(release.Title, phrases) != TitleMatch.Exact))
            {
                continue;
            }

            var tag = SeasonTag.Parse(release.Title);
            if (tag.Seasons.Count > 0 && !tag.Seasons.Contains(season))
            {
                continue;
            }

            if (tag.Seasons.Count == 1 && tag.LastEpisode is { } last && last <= haveLast)
            {
                continue; // says itself it has nothing we lack
            }

            if (!string.IsNullOrWhiteSpace(release.InfoHash) && Held(release.InfoHash))
            {
                continue; // a torrent we already have, here or elsewhere
            }

            var same = ownerKeys.Contains(SeasonTag.ReleaseKey(release.Title));
            if (!same && owners.Count > 0 && !config.AutoEpisodesAllowOtherRelease)
            {
                continue;
            }

            candidates.Add(new Candidate(release, same, MovieReleaseVerifier.HasUkrainianAudioHint(release)));
        }

        var ranked = candidates
            .OrderByDescending(c => c.SameRelease)
            .ThenByDescending(c => c.Ukrainian)
            .ThenByDescending(c => c.Release.Seeders)
            .ThenBy(c => c.Release.Title, StringComparer.Ordinal)
            .DistinctBy(c => c.Release.DownloadUrl)
            .Take(MaxCandidates)
            .ToList();
        if (ranked.Count == 0)
        {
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
            byte[]? bytes;
            try
            {
                bytes = await DownloadAsync(release.DownloadUrl, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                outcome.Transient = true;
                continue;
            }

            var metadata = bytes == null ? null : TorrentMetadata.Read(bytes);
            if (metadata == null ||
                (!string.IsNullOrWhiteSpace(release.InfoHash) && !TorrentHash.Equal(metadata.Hash, release.InfoHash)) ||
                Held(metadata.Hash))
            {
                continue;
            }

            var inside = EpisodesInside(metadata);
            var gain = inside.Where(wanted.Contains).ToHashSet();
            if (gain.Count == 0)
            {
                sawNothingNew = true;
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
            var torrent = await _torr.AddTorrentFileAsync(bytes!, Truncate(release.Title, 200), null, category, true, ct);
            if (torrent == null || !TorrentHash.Equal(torrent.Hash, metadata.Hash))
            {
                outcome.Transient = true;
                outcome.Reason = "TorrServer не прийняв торент";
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
                added = await _engine.ReplaceSeriesTorrentsAsync(item.Dir, torrent, superseded, ct);
            }
            else
            {
                added = await _engine.AddTorrentToSeriesAsync(item.Dir, torrent, ct);
            }

            if (!added.Success || added.Pending)
            {
                // Nothing may be left half-done: a registered torrent without files would be written by a later
                // sync next to the old episodes instead of over them.
                // The torrent is ours alone (Held() ruled out anything that was there before), so taking it back
                // touches nobody else's files.
                await _engine.DeleteTorrentFilesAsync(metadata.Hash, ct);
                await RemoveIfUnreferencedAsync(metadata.Hash, ct);

                outcome.Transient = true;
                outcome.Reason = added.Pending ? "TorrServer ще не прочитав список файлів торента" : "не вдалося записати серії, див. журнал Jellyfin";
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
            _guard?.MarkFresh(_engine.ListSeriesEpisodes(item.Dir)
                .Where(f => TorrentHash.Equal(f.Hash, metadata.Hash) && Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Any(e => outcome.Added.Contains((f.Season, e))))
                .Select(f => f.Path));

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
        if (code != "complete")
        {
            state.Missing = new List<string>();
        }

        return false;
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

    /// <summary>The episodes a torrent holds, numbered the way a sync would name them.</summary>
    internal static HashSet<(int Season, int Episode)> EpisodesInside(TorrentMetadata metadata)
    {
        var videos = metadata.Files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        var infos = videos.Select(f => EpisodeMatcher.ParseEpisodeInfo(f.Path, 0)).ToList();
        EpisodeMatcher.AssignFallbackEpisodeNumbers(infos);
        var set = new HashSet<(int, int)>();
        foreach (var info in infos)
        {
            var last = info.EndEpisodeNumber is { } end && end > info.EpisodeNumber ? end : info.EpisodeNumber;
            for (var episode = info.EpisodeNumber; episode <= last; episode++)
            {
                set.Add((info.SeasonNumber, episode));
            }
        }

        return set;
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

    private async Task<byte[]?> DownloadAsync(string link, CancellationToken ct)
    {
        var resolved = await _links.ResolveAsync(link, ct);
        if (!resolved.Success || !Uri.TryCreate(resolved.Link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return null; // a magnet has no file list to check before adding
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = _factory.CreateClient("DiscoveryMetadata");
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > TorrentFile.MaxBytes)
        {
            return null;
        }

        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        int read;
        while ((read = await input.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + read > TorrentFile.MaxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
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

    private EpisodeWatchDto StateOf(SeriesRef item)
    {
        lock (_stateLock)
        {
            var state = LoadState();
            if (!state.TryGetValue(item.Dir, out var entry))
            {
                entry = new EpisodeWatchDto { Key = item.Dir };
                state[item.Dir] = entry;
            }

            entry.ItemId = item.ItemId;
            entry.Name = item.Name;
            return entry;
        }
    }

    private void ForgetMissingSeries(List<SeriesRef> series, Guid? onlyItem)
    {
        if (onlyItem != null)
        {
            return;
        }

        lock (_stateLock)
        {
            var known = series.Select(s => s.Dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var state = LoadState();
            foreach (var gone in state.Keys.Where(k => !known.Contains(k)).ToList())
            {
                state.Remove(gone);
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
