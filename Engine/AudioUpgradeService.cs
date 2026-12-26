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

/// <summary>A movie, or the episodes of one season, known to lack the preferred audio language, and the search for a version that has it.</summary>
public sealed class AudioWaitDto
{
    /// <summary>Server path (the movie folder, or "series folder|S02"); blanked by the API.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The movie's or the series' item.</summary>
    public Guid? ItemId { get; set; }

    /// <summary>"movie" or "season".</summary>
    public string Kind { get; set; } = "movie";

    public string Name { get; set; } = string.Empty;
    public int? Season { get; set; }

    /// <summary>The episodes without the preferred audio language ("S02E03"), for a season.</summary>
    public List<string> Episodes { get; set; } = new();

    /// <summary>How the missing language is known: "nfo", "streams" or "release_name".</summary>
    public string Evidence { get; set; } = string.Empty;

    /// <summary>
    /// waiting | added | attention | error. "attention": a version in the language was added, but the item still lacks
    /// it (e.g. it came as a separate audio file); it is not searched again on its own.
    /// </summary>
    public string State { get; set; } = "waiting";

    /// <summary>The info-hash of the version in the language added last.</summary>
    public string? AddedHash { get; set; }

    /// <summary>Torrents that were added for the language and did not bring it: never taken again.</summary>
    public List<string> FailedHashes { get; set; } = new();

    /// <summary>The preferred audio language this entry is about (ISO 639-1).</summary>
    public string Language { get; set; } = string.Empty;

    public string? Message { get; set; }
    public string? ReleaseTitle { get; set; }
    public DateTime? SinceUtc { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime? NextCheckUtc { get; set; }
    public DateTime? AddedUtc { get; set; }
    public List<PickCandidateDto> Candidates { get; set; } = new();
    public Dictionary<string, int> RejectionCounts { get; set; } = new();
    public DateTime? LastCandidatesUtc { get; set; }
}

public sealed class AudioRunReport
{
    public int Waiting { get; set; }
    public int Searched { get; set; }
    public int Added { get; set; }
    public List<string> Changes { get; set; } = new();
}

/// <summary>
/// Gives movies and episodes that are known to lack the preferred audio language
/// (<see cref="PluginConfiguration.PreferredAudioLanguage"/>) a version in it as soon as a release with it appears; does
/// nothing while no language is preferred. "Known" means: their .nfo or Jellyfin's streams list audio tracks and none
/// is in the language, or the plugin itself took them from a release whose name did not name it (see
/// <see cref="NoteAddedWithoutPreferredAudio"/>).
/// A file nobody probed is never assumed to lack it.
///
/// The release in the language is added next to what is there, as one more version (Jellyfin groups versions under the
/// item); the old version is never removed. Identity is checked exactly like every automatic pick (ids, or the exact
/// title; the movie's single file; the season's episodes in the torrent's files), then the quality profile with
/// the language required. Files of items that were not in the library before (episodes a season pack brings along)
/// are registered with <see cref="WatchedStateGuard.MarkFresh"/>; a version of an item that is there keeps its
/// watched state, which is the user's own.
/// </summary>
public sealed class AudioUpgradeService
{
    private const int MaxCandidates = 5;
    private const int MaxNotes = 5000;
    private static readonly TimeSpan RetryWaiting = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryStale = TimeSpan.FromDays(7);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(14);
    private static readonly TimeSpan RetryError = TimeSpan.FromHours(6);
    private static readonly TimeSpan KeepAdded = TimeSpan.FromDays(7);
    private static readonly TimeSpan NoteLifetime = TimeSpan.FromDays(365);

    private readonly StrmEngine _engine;
    private readonly TorrentSearchService _search;
    private readonly TorrClientService _torr;
    private readonly TorrentLinkResolver _links;
    private readonly IHttpClientFactory _factory;
    private readonly ILibraryManager _library;
    private readonly ILogger<AudioUpgradeService> _logger;
    private readonly WatchedStateGuard? _guard;
    private readonly Notifier? _notifier;
    private readonly TorrentGrabMemory? _grabs;
    private readonly UserPlayState? _plays;
    private readonly string _statePath;

    // The state of releases up to 1.10, which only knew Ukrainian: read when there is no state of its own yet.
    private readonly string _legacyStatePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private StateFile? _state;

    public AudioUpgradeService(
        StrmEngine engine,
        TorrentSearchService search,
        TorrClientService torr,
        TorrentLinkResolver links,
        IHttpClientFactory factory,
        ILibraryManager library,
        IApplicationPaths paths,
        ILogger<AudioUpgradeService> logger,
        WatchedStateGuard? guard = null,
        Notifier? notifier = null,
        TorrentGrabMemory? grabs = null,
        IUserManager? users = null,
        IUserDataManager? userData = null)
    {
        _engine = engine;
        _search = search;
        _torr = torr;
        _links = links;
        _factory = factory;
        _library = library;
        _logger = logger;
        _guard = guard;
        _notifier = notifier;
        _grabs = grabs;
        _plays = users != null && userData != null ? new UserPlayState(users, userData) : null;
        _statePath = Path.Combine(paths.DataPath, "torr2jelly-audio.json");
        _legacyStatePath = Path.Combine(paths.DataPath, "torr2jelly-ukr.json");
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Pause between two searches (indexer rate limits).</summary>
    internal TimeSpan SearchDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Wait between looks at TorrServer while it reads a just-added torrent's file list.</summary>
    internal TimeSpan PollDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The library's movies and series as this service needs them (tests replace it).</summary>
    internal Func<IReadOnlyList<LibraryEntry>>? ListLibrary { get; set; }

    /// <summary>The library item of a .strm file, when Jellyfin has one (tests replace it).</summary>
    internal Func<string, BaseItem?>? FindItem { get; set; }

    /// <summary>Whether every user has watched an item (tests replace it).</summary>
    internal Func<BaseItem, bool>? IsPlayedByAll { get; set; }

    /// <summary>.torrent files downloaded per run at most: every download is a grab on a private tracker.</summary>
    internal int MaxGrabsPerRun { get; set; } = 10;

    private IReadOnlyList<LibraryEntry> _lastLibrary = Array.Empty<LibraryEntry>();

    internal sealed record LibraryEntry(Guid ItemId, bool IsSeries, string Name, string? OriginalTitle, int? Year, string Path, string? Imdb, int? Tmdb, int? Tvdb);

    /// <summary>
    /// What was found for each language (ISO 639-1): a file lacking Ukrainian may well have English, so a language's
    /// items and notes are its own, and kept when another language is preferred for a while.
    /// </summary>
    private sealed class StateFile
    {
        public Dictionary<string, LanguageState> Languages { get; set; } = new(StringComparer.Ordinal);

        // The single list of releases up to 1.10 (Ukrainian), read once into Languages: under Language when the file names
        // one (a build that kept one language at a time), otherwise under "uk".
        public string? Language { get; set; }

        public List<AudioWaitDto>? Items { get; set; }

        public List<Note>? Notes { get; set; }
    }

    private sealed class LanguageState
    {
        public List<AudioWaitDto> Items { get; set; } = new();
        public List<Note> Notes { get; set; } = new();
    }

    /// <summary>A file the plugin took from a release whose name did not name the preferred audio language.</summary>
    private sealed class Note
    {
        public string Path { get; set; } = string.Empty;
        public string? ReleaseTitle { get; set; }
        public DateTime AtUtc { get; set; }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Public surface
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Remembers that the plugin took <paramref name="strmPaths"/> from a release whose name did not name the preferred audio language,
    /// so they count as lacking it until a probe tells otherwise. Called by the automatic picks.
    /// </summary>
    public void NoteAddedWithoutPreferredAudio(IEnumerable<string> strmPaths, string? releaseTitle)
    {
        var language = Language();
        if (language.Length == 0)
        {
            return;
        }

        try
        {
            lock (_stateLock)
            {
                var state = StateFor(language);
                var now = Clock();
                foreach (var path in strmPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(System.IO.Path.GetFullPath))
                {
                    state.Notes.RemoveAll(n => string.Equals(n.Path, path, StringComparison.Ordinal));
                    state.Notes.Add(new Note { Path = path, ReleaseTitle = releaseTitle, AtUtc = now });
                }

                if (state.Notes.Count > MaxNotes)
                {
                    state.Notes = state.Notes.OrderByDescending(n => n.AtUtc).Take(MaxNotes).ToList();
                }

                SaveState();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not note files added without the preferred audio language");
        }
    }

    /// <summary>
    /// Sends a movie (or the season <paramref name="season"/> of a series) that needs attention back to the search: it
    /// is due at the next run. The torrents that did not bring the language stay refused. Returns how many entries
    /// were reset (0: nothing of the kind for this item).
    /// </summary>
    public int Reset(Guid itemId, int? season)
    {
        lock (_stateLock)
        {
            var reset = 0;
            var language = Language();
            if (language.Length == 0)
            {
                return 0;
            }

            foreach (var entry in StateFor(language).Items.Where(i => i.ItemId == itemId && (season == null || i.Season == season) && i.State is "attention" or "error"))
            {
                entry.State = "waiting";
                entry.AddedHash = null;
                entry.NextCheckUtc = null;
                entry.Message = "скинуто вручну: шукаємо знову";
                reset++;
            }

            if (reset > 0)
            {
                SaveState();
            }

            return reset;
        }
    }

    /// <summary>
    /// What is waiting for a version in the preferred language (and what got one lately), the ones still waiting first.
    /// Empty while no language is preferred.
    /// </summary>
    public List<AudioWaitDto> Status()
    {
        lock (_stateLock)
        {
            var now = Clock();
            var language = Language();
            if (language.Length == 0)
            {
                return new List<AudioWaitDto>();
            }

            return StateFor(language).Items
                .Where(i => i.State != "added" || now - (i.AddedUtc ?? now) < KeepAdded)
                .Select(i => JsonSerializer.Deserialize<AudioWaitDto>(JsonSerializer.Serialize(i))!)
                .OrderByDescending(i => i.State == "waiting")
                .ThenByDescending(i => i.AddedUtc ?? DateTime.MinValue)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Finds what lacks the preferred audio language, then searches for the items that are due (at most
    /// <see cref="PluginConfiguration.AudioUpgradeMaxPerRun"/>); <paramref name="force"/> ignores the schedule. Nothing at all
    /// while no language is preferred.
    /// </summary>
    public async Task<AudioRunReport> RunAsync(bool force, CancellationToken ct, IProgress<double>? progress = null)
    {
        var report = new AudioRunReport();
        await _gate.WaitAsync(ct);
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var language = Language(config);
            if (language.Length == 0)
            {
                _logger.LogDebug("Preferred-audio check skipped: no audio language is preferred");
                return report;
            }

            using var budget = GrabBudget.Begin(MaxGrabsPerRun);
            var torrents = await _torr.ListTorrentsAsync(ct);
            if (torrents == null)
            {
                _logger.LogInformation("Preferred-audio check skipped: {Backend} is not reachable", BackendNames.En());
                return report;
            }

            var titles = torrents.Where(t => TorrentHash.IsValid(t.Hash))
                .GroupBy(t => TorrentHash.Normalize(t.Hash))
                .ToDictionary(g => g.Key, g => g.First().Title, StringComparer.OrdinalIgnoreCase);
            var found = Scan(titles, language);
            var now = Clock();
            List<(AudioWaitDto Entry, Target Target)> due;
            lock (_stateLock)
            {
                var state = StateFor(language);
                var byKey = found.GroupBy(t => t.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                // Gone (got the language, deleted): forgotten. An item a version was added to is kept: should it lack the
                // language again later (the version turned out not to have it), it must not get yet another one.
                state.Items.RemoveAll(i => !byKey.ContainsKey(i.Key) && (i.State is not ("added" or "attention") || !Directory.Exists(i.Key.Split('|')[0])));
                foreach (var target in found)
                {
                    var entry = state.Items.FirstOrDefault(i => i.Key == target.Key);
                    if (entry == null)
                    {
                        entry = new AudioWaitDto { Key = target.Key, SinceUtc = now };
                        state.Items.Add(entry);
                    }

                    if (entry.State == "added")
                    {
                        if (entry.AddedHash != null && target.LackingHashes.Contains(entry.AddedHash))
                        {
                            // The version added for the language turned out not to have it (a separate audio file, a
                            // name that promised more): adding yet another one on its own is not worth the guess.
                            entry.State = "attention";
                            entry.Message = $"додана версія не має доріжки мовою «{AudioLanguages.NameOf(language)}» (можливо, озвучка окремим файлом); потрібна ручна перевірка";
                            entry.NextCheckUtc = null;
                            if (!entry.FailedHashes.Contains(entry.AddedHash, StringComparer.OrdinalIgnoreCase))
                            {
                                entry.FailedHashes.Add(entry.AddedHash);
                            }
                        }
                        else
                        {
                            // Still without the language for episodes the added pack did not have.
                            entry.State = "waiting";
                        }
                    }

                    entry.ItemId = target.Library.ItemId;
                    entry.Kind = target.Season == null ? "movie" : "season";
                    entry.Name = target.Library.Name;
                    entry.Season = target.Season;
                    entry.Episodes = target.Episodes.Select(e => $"S{e.Season:D2}E{e.Episode:D2}").ToList();
                    entry.Evidence = target.Evidence;
                    entry.Language = language;
                }

                // Old notes of files that are gone are dropped.
                state.Notes.RemoveAll(n => now - n.AtUtc > NoteLifetime || !File.Exists(n.Path));
                due = state.Items
                    .Where(i => i.State is not ("added" or "attention") && byKey.ContainsKey(i.Key) && (force || i.NextCheckUtc == null || i.NextCheckUtc <= now))
                    .OrderBy(i => i.NextCheckUtc ?? DateTime.MinValue)
                    .Take(Math.Max(1, config.AudioUpgradeMaxPerRun))
                    .Select(i => (i, byKey[i.Key]))
                    .ToList();
                report.Waiting = state.Items.Count(i => i.State == "waiting");
                SaveState();
            }

            for (var i = 0; i < due.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (entry, target) = due[i];
                try
                {
                    await CheckAsync(entry, target, config, report, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Type names only: tracker links carry keys.
                    _logger.LogWarning("Preferred-audio search for '{Name}' failed ({Type})", entry.Name, ex.GetType().Name);
                    entry.State = "error";
                    entry.Message = "помилка пошуку, див. журнал Jellyfin";
                    entry.NextCheckUtc = Clock() + RetryError;
                }

                entry.LastCheckedUtc = Clock();
                report.Searched++;
                lock (_stateLock)
                {
                    SaveState();
                }

                progress?.Report(100.0 * (i + 1) / due.Count);
                if (i + 1 < due.Count && SearchDelay > TimeSpan.Zero)
                {
                    await Task.Delay(SearchDelay, ct);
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
    // Finding what lacks the preferred audio language
    // ------------------------------------------------------------------------------------------------------------

    /// <param name="LackingHashes">The torrents of the versions known to lack the language.</param>
    internal sealed record Target(string Key, LibraryEntry Library, string Folder, int? Season, IReadOnlyList<(int Season, int Episode)> Episodes, string Evidence, IReadOnlySet<string> LackingHashes);

    /// <summary>
    /// The movies (by folder) and seasons whose every version is known to lack <paramref name="language"/>. A version that
    /// is unknown (never probed, name says nothing) keeps its movie or episode out: it may well have it.
    /// </summary>
    internal List<Target> Scan(IReadOnlyDictionary<string, string> torrentTitles, string language)
    {
        var targets = new List<Target>();
        HashSet<string> noted;
        lock (_stateLock)
        {
            noted = StateFor(language).Notes.Select(n => n.Path).ToHashSet(StringComparer.Ordinal);
        }

        BaseItem? Item(string path)
        {
            try
            {
                return FindItem != null ? FindItem(path) : _library.FindByPath(path, false);
            }
            catch (Exception)
            {
                return null; // the item is an optional hint
            }
        }

        bool Watched(BaseItem? item)
        {
            try
            {
                return item != null && (IsPlayedByAll != null ? IsPlayedByAll(item) : _plays?.PlayedByAll(item) == true);
            }
            catch (Exception)
            {
                return false;
            }
        }

        (AudioEvidence.Result Result, string Hash) Judge(string path, string hash)
        {
            var title = torrentTitles.TryGetValue(hash, out var t) ? t : null;
            return (AudioEvidence.Judge(path, Item(path), title, noted.Contains(System.IO.Path.GetFullPath(path)), language), hash);
        }

        // Every version of one item lacks it, and at least one is known to: (lacks, evidence).
        static (bool Lacks, string Evidence) Combine(IReadOnlyList<(AudioEvidence.Result Result, string Hash)> versions)
        {
            if (versions.Count == 0 || versions.Any(v => v.Result.Verdict != AudioEvidence.Verdict.Lacks))
            {
                return (false, string.Empty);
            }

            var sources = versions.Select(v => v.Result.Source).ToList();
            return (true, sources.Contains("nfo") ? "nfo" : sources.Contains("streams") ? "streams" : "release_name");
        }

        var library = Library();
        _lastLibrary = library;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in library)
        {
            try
            {
                if (!entry.IsSeries)
                {
                    // A movie folder: "{folder}.strm" and its versions "{folder} - {label}.strm". The versions are items
                    // of their own in some releases: the folder counts once. A file of a folder that holds several
                    // movies is no such group, and a version added there would land in the wrong one: left alone.
                    var folder = System.IO.Path.GetDirectoryName(entry.Path);
                    var folderName = folder == null ? null : System.IO.Path.GetFileName(folder);
                    if (folder == null || string.IsNullOrEmpty(folderName) || !BelongsTo(entry.Path, folderName) ||
                        !visited.Add(folder) || !Directory.Exists(folder) || !_engine.IsPathInsideManagedRoots(folder))
                    {
                        continue;
                    }

                    // Watched by everyone: a version in the language would only be another grab.
                    if (Watched(Item(entry.Path)))
                    {
                        continue;
                    }

                    var versions = Directory.EnumerateFiles(folder, "*.strm", SearchOption.TopDirectoryOnly)
                        .Where(path => BelongsTo(path, folderName))
                        .Select(path => (Path: path, Hash: StrmHash(path)))
                        .Where(v => v.Hash != null)
                        .Select(v => Judge(v.Path, v.Hash!))
                        .ToList();
                    var (lacks, evidence) = Combine(versions);
                    if (lacks)
                    {
                        targets.Add(new Target(folder, entry, folder, null, Array.Empty<(int, int)>(), evidence, Hashes(versions)));
                    }

                    continue;
                }

                if (!visited.Add(entry.Path) || !_engine.IsValidSeriesDirectory(entry.Path, out _) || !_engine.IsPathInsideManagedRoots(entry.Path))
                {
                    continue;
                }

                var byEpisode = new Dictionary<(int Season, int Episode), List<(AudioEvidence.Result Result, string Hash)>>();
                var firstFile = new Dictionary<(int Season, int Episode), string>();
                foreach (var file in _engine.ListSeriesEpisodes(entry.Path).Where(f => f.Hash != null && !f.IsPlaceholder))
                {
                    var verdict = Judge(file.Path, TorrentHash.Normalize(file.Hash!));
                    for (var episode = file.Episode; episode <= Math.Max(file.Episode, file.LastEpisode); episode++)
                    {
                        if (!byEpisode.TryGetValue((file.Season, episode), out var list))
                        {
                            byEpisode[(file.Season, episode)] = list = new List<(AudioEvidence.Result, string)>();
                            firstFile[(file.Season, episode)] = file.Path;
                        }

                        list.Add(verdict);
                    }
                }

                foreach (var season in byEpisode.Where(e => e.Key.Season > 0).GroupBy(e => e.Key.Season))
                {
                    var lacking = new List<(int Season, int Episode)>();
                    var sources = new List<string>();
                    var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (episode, versions) in season)
                    {
                        var (lacks, evidence) = Combine(versions);
                        // Only the episodes somebody has yet to watch are worth a version in the language.
                        if (lacks && !Watched(Item(firstFile[episode])))
                        {
                            lacking.Add(episode);
                            sources.Add(evidence);
                            hashes.UnionWith(Hashes(versions));
                        }
                    }

                    if (lacking.Count > 0)
                    {
                        var evidence = sources.Contains("nfo") ? "nfo" : sources.Contains("streams") ? "streams" : "release_name";
                        targets.Add(new Target($"{entry.Path}|S{season.Key:D2}", entry, entry.Path, season.Key, lacking.OrderBy(e => e).ToList(), evidence, hashes));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read {Path}", entry.Path);
            }
        }

        return targets;
    }

    /// <summary>Whether a .strm file is the movie of folder <paramref name="folderName"/> or one of its versions.</summary>
    private static bool BelongsTo(string strmPath, string folderName)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(strmPath);
        return string.Equals(name, folderName, StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(folderName + " - ", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> Hashes(IEnumerable<(AudioEvidence.Result Result, string Hash)> versions) =>
        versions.Where(v => v.Result.Verdict == AudioEvidence.Verdict.Lacks).Select(v => v.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<LibraryEntry> Library() => ListLibrary != null ? ListLibrary() : QueryLibrary();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private List<LibraryEntry> QueryLibrary()
    {
        var list = new List<LibraryEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in LibraryItems.Query(_library, new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }, Recursive = true }))
        {
            if (string.IsNullOrWhiteSpace(item.Path) || item.IsVirtualItem || !seen.Add(item.Path))
            {
                continue;
            }

            var isSeries = item is MediaBrowser.Controller.Entities.TV.Series;
            if (!isSeries && !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            list.Add(new LibraryEntry(
                item.Id,
                isSeries,
                item.Name ?? System.IO.Path.GetFileName(item.Path),
                item.OriginalTitle,
                item.ProductionYear,
                item.Path,
                MediaSearchIds.NormalizeImdb(item.GetProviderId(MetadataProvider.Imdb)),
                ParseId(item.GetProviderId(MetadataProvider.Tmdb)),
                ParseId(item.GetProviderId(MetadataProvider.Tvdb))));
        }

        return list;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Searching for a version in the preferred language
    // ------------------------------------------------------------------------------------------------------------

    private const string GrabLimitReason = "вичерпано ліміт завантажень .torrent за прогін; продовжимо наступного разу";

    private async Task CheckAsync(AudioWaitDto entry, Target target, PluginConfiguration config, AudioRunReport report, CancellationToken ct)
    {
        var now = Clock();
        var recorder = new PickRecorder();
        var lib = target.Library;
        var ids = new MediaSearchIds(target.Season != null, lib.Imdb, lib.Tmdb, lib.Tvdb);
        var titles = new[] { lib.OriginalTitle, lib.Name }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        List<TorrentSearchResult> results;
        IReadOnlyList<TorrentSearchResult> notFree;
        using (var drops = SearchDropScope.Begin())
        {
            results = await _search.SearchForItemAsync(ids, titles!, lib.Year, true, ct);
            notFree = drops.NotFreeleech;
        }

        var outcome = target.Season == null
            ? await TryMovieAsync(entry, target, results, notFree, config, recorder, ct)
            : await TrySeasonAsync(entry, target, results, notFree, config, recorder, ct);

        (entry.Candidates, entry.RejectionCounts) = recorder.Build();
        entry.LastCandidatesUtc = Clock();
        if (outcome.Added)
        {
            entry.State = "added";
            entry.AddedUtc = Clock();
            entry.AddedHash = outcome.Hash;
            entry.ReleaseTitle = outcome.ReleaseTitle;
            entry.Message = $"додано версію мовою «{AudioLanguages.NameOf(entry.Language)}»: " + outcome.ReleaseTitle;
            entry.NextCheckUtc = null;
            report.Added++;
            report.Changes.Add(entry.Name + (entry.Season is { } s ? $" S{s:D2}" : string.Empty));
            _logger.LogInformation("Version in the preferred language of '{Name}' added: {Release}", entry.Name, outcome.ReleaseTitle);
            var what = entry.Season is { } season ? $"{entry.Name}, сезон {season}" : entry.Name;
            _notifier?.Publish(NotificationKind.AudioVersionAdded, $"🔊 Додано версію мовою «{AudioLanguages.NameOf(entry.Language)}»: {what}\n{ReleaseLabels.Summary(outcome.Picked?.Labels, entry.Language)}\n{outcome.ReleaseTitle}".Replace("\n\n", "\n"));
            return;
        }

        entry.State = "waiting";
        entry.Message = outcome.Reason ?? (recorder.Count == 0 ? "на трекерах не знайдено роздач" : $"роздачі з озвучкою мовою «{AudioLanguages.NameOf(entry.Language)}» ще немає");
        var waited = now - (entry.SinceUtc ?? now);
        entry.NextCheckUtc = now + (outcome.Transient ? TimeSpan.FromHours(1) : waited >= StaleAfter ? RetryStale : RetryWaiting);
    }

    private sealed class Outcome
    {
        public bool Added { get; set; }
        public bool Transient { get; set; }
        public string? Reason { get; set; }
        public string? ReleaseTitle { get; set; }
        public string? Hash { get; set; }
        public TorrentSearchResult? Picked { get; set; }
    }

    /// <summary>
    /// What is known about <paramref name="release"/> from a .torrent downloaded before: a refusal code to record
    /// without downloading it again, or null when it is still worth a look. <paramref name="checkSize"/> judges the
    /// remembered size with the current profile.
    /// </summary>
    private string? FromMemory(TorrentSearchResult release, AudioWaitDto entry, string? subject, Func<string, bool> held, Func<TorrentGrabMemory.GrabRecord, QualityProfile.Verdict?> checkSize, out string? detail)
    {
        detail = null;
        if (_grabs?.Recall(release) is not { } known)
        {
            return null;
        }

        detail = "перевірено раніше";
        if (held(known.Hash))
        {
            _grabs.Refresh(release); // held: its record must not grow old and send it back to the tracker
            return "already_held";
        }

        if (entry.FailedHashes.Contains(known.Hash, StringComparer.OrdinalIgnoreCase)) return "preferred_audio_not_delivered";
        if (known.RejectionFor(subject) is { } rejection) return rejection;
        if (known.ExternalFileFor(entry.Language) is { } externalFile)
        {
            detail = ExternalAudio.Detail(externalFile, entry.Language);
            return "preferred_audio_external_only";
        }

        if (checkSize(known) is { } size)
        {
            detail = size.Detail;
            return size.Rejection;
        }

        detail = null;
        return null;
    }

    private async Task<Outcome> TryMovieAsync(AudioWaitDto entry, Target target, List<TorrentSearchResult> results, IReadOnlyList<TorrentSearchResult> notFree, PluginConfiguration config, PickRecorder recorder, CancellationToken ct)
    {
        var outcome = new Outcome();
        var lib = target.Library;
        var movie = new DiscoveryMovieDto
        {
            TmdbId = lib.Tmdb ?? 0,
            ImdbId = lib.Imdb,
            Title = lib.Name,
            OriginalTitle = lib.OriginalTitle,
            Year = lib.Year,
            Titles = new[] { lib.Name, lib.OriginalTitle }.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList()
        };
        var profile = QualityProfile.Current;
        var subject = TorrentGrabMemory.SubjectOf(lib.Imdb, lib.Tmdb);
        var held = await HeldAsync(ct);
        if (held == null)
        {
            return new Outcome { Transient = true, Reason = $"{BackendNames.UkTitle()} недоступний" };
        }

        bool Failed(string? hash) => hash != null && entry.FailedHashes.Contains(hash, StringComparer.OrdinalIgnoreCase);

        var candidates = new List<(TorrentSearchResult Release, double Score)>();
        foreach (var release in results)
        {
            var rejection = MovieReleaseVerifier.CheckResult(movie, release, config.AutoPickAllowTitleMatch);
            if (rejection != null)
            {
                recorder.Reject(release, rejection);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(release.InfoHash) && (held(release.InfoHash) || Failed(release.InfoHash)))
            {
                recorder.Reject(release, held(release.InfoHash) ? "already_held" : "preferred_audio_not_delivered");
                continue;
            }

            var verdict = profile.Evaluate(release, episode: false, forceLanguage: true);
            if (!verdict.Accepted)
            {
                recorder.Reject(release, verdict.Rejection!, verdict.Detail);
                continue;
            }

            recorder.Accept(release, verdict.Score);
            candidates.Add((release, verdict.Score));
        }

        NoteNotFreeleech(notFree, recorder, release =>
            MovieReleaseVerifier.CheckResult(movie, new TorrentSearchResult { Title = release.Title, ImdbId = release.ImdbId, TmdbId = release.TmdbId, Seeders = release.Seeders, IsFreeleech = true }, config.AutoPickAllowTitleMatch)
            ?? (release.Labels?.HasAudio(entry.Language) == true ? null : "no_preferred_audio"));

        var ranked = candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Release.Seeders)
            .Select(c => c.Release).DistinctBy(r => TorrentGrabMemory.KeyOf(r) ?? r.DownloadUrl).Take(MaxCandidates).ToList();
        if (ranked.Count == 0)
        {
            outcome.Reason = Explain(recorder);
            return outcome;
        }

        var category = _engine.GetCategoryNameForPath(target.Folder) ?? string.Empty;
        foreach (var release in ranked)
        {
            ct.ThrowIfCancellationRequested();
            var remembered = FromMemory(release, entry, subject, held, known => known.MainBytes is { } bytes ? profile.CheckSize(bytes, episode: false) : null, out var rememberedDetail);
            if (remembered != null)
            {
                recorder.Reject(release, remembered, rememberedDetail);
                continue;
            }

            if (!GrabBudget.TryTake())
            {
                outcome.Transient = true;
                outcome.Reason = GrabLimitReason;
                break;
            }

            var (data, metadata) = await FetchAsync(release, recorder, outcome, ct);
            if (metadata == null)
            {
                continue;
            }

            var fileError = MovieReleaseVerifier.CheckFiles(movie, metadata, out var main);
            _grabs?.Remember(release, metadata, fileError, main?.Length, subject: subject);
            if (held(metadata.Hash) || Failed(metadata.Hash))
            {
                recorder.Reject(release, held(metadata.Hash) ? "already_held" : "preferred_audio_not_delivered");
                continue;
            }

            if (fileError != null)
            {
                recorder.Reject(release, fileError);
                continue;
            }

            // The language only as a separate audio file: the .strm would play the video without it.
            if (ExternalAudio.TrackFile(metadata, entry.Language) is { } external)
            {
                recorder.Reject(release, "preferred_audio_external_only", ExternalAudio.Detail(external, entry.Language));
                continue;
            }

            if (profile.CheckSize(main!.Length, episode: false) is { } size)
            {
                recorder.Reject(release, size.Rejection!, size.Detail);
                continue;
            }

            // From the add to the placement the automatic sync must not lay the new torrent out as an item of its own.
            using var reservation = _engine.ReservePlacement(metadata.Hash);
            var torrent = await UploadAsync(data!, metadata.Hash, release.Title, category, ct);
            if (torrent == null)
            {
                recorder.Reject(release, "torrserver_rejected");
                outcome.Transient = true;
                continue;
            }

            var actual = torrent.GetEffectiveFiles();
            var selected = actual.Where(f => f.Id > 0 && f.Length == main.Length && MovieDiscoveryService.SamePath(f.Path, main.Path, metadata.Name)).ToList();
            if (selected.Count != 1)
            {
                recorder.Reject(release, actual.Count == 0 ? "metadata_pending" : "file_metadata_mismatch");
                await RemoveIfUnreferencedAsync(metadata.Hash, ct);
                continue;
            }

            torrent.FileStats = selected;
            var quality = TitleCleaner.ExtractQualityTag(release.Title);
            var added = await _engine.AddAlternateStreamAsync(target.Folder, torrent, new AddAlternateStreamRequestDto
            {
                TargetItemId = lib.ItemId,
                TargetFolderPath = target.Folder,
                // The version's name says what it is for: "UKR 1080p WEB-DL (9.8 GB)".
                QualityTag = string.IsNullOrWhiteSpace(quality) ? AudioLanguages.LabelOf(entry.Language) : AudioLanguages.LabelOf(entry.Language) + " " + quality,
                LocalizedTitle = lib.Name,
                OriginalTitle = lib.OriginalTitle,
                Year = lib.Year,
                TmdbId = lib.Tmdb,
                ImdbId = lib.Imdb,
                TorrentTitle = release.Title,
                Seeders = release.Seeders,
                Tracker = release.Indexer
            }, ct, StrmEngine.AddedByAudioUpgrade);
            if (!added.Success)
            {
                recorder.Reject(release, "write_failed");
                await RemoveIfUnreferencedAsync(metadata.Hash, ct);
                outcome.Transient = true;
                continue;
            }

            // A version of a movie that is there: its watched state is the user's own and stays (no MarkFresh).
            recorder.Pick(release);
            outcome.Added = true;
            outcome.Picked = release;
            outcome.Hash = TorrentHash.Normalize(metadata.Hash);
            outcome.ReleaseTitle = release.Title;
            return outcome;
        }

        outcome.Reason ??= Explain(recorder);
        return outcome;
    }

    private async Task<Outcome> TrySeasonAsync(AudioWaitDto entry, Target target, List<TorrentSearchResult> results, IReadOnlyList<TorrentSearchResult> notFree, PluginConfiguration config, PickRecorder recorder, CancellationToken ct)
    {
        var outcome = new Outcome();
        var season = target.Season!.Value;
        var wanted = target.Episodes.ToHashSet();
        var lib = target.Library;
        var ids = new MediaSearchIds(true, lib.Imdb, lib.Tmdb, lib.Tvdb);
        var phrases = new[] { lib.OriginalTitle, lib.Name }.Select(t => SearchTitles.Tokenize(t)).Where(w => w.Length > 0).ToList();
        var profile = QualityProfile.Current;
        var held = await HeldAsync(ct);
        if (held == null)
        {
            return new Outcome { Transient = true, Reason = $"{BackendNames.UkTitle()} недоступний" };
        }

        bool Failed(string? hash) => hash != null && entry.FailedHashes.Contains(hash, StringComparer.OrdinalIgnoreCase);

        string? Screen(TorrentSearchResult release)
        {
            if (!Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "no_torrent_file";
            var idMatch = ids.Matches(release.ImdbId, release.TmdbId, release.TvdbId);
            if (idMatch == false) return "id_conflict";
            if (idMatch == null && SearchTitles.Match(release.Title, phrases) != TitleMatch.Exact) return "title_mismatch";
            var tag = SeasonTag.Parse(release.Title);
            if (tag.Seasons.Count > 0 && !tag.Seasons.Contains(season)) return "wrong_season";
            if (!string.IsNullOrWhiteSpace(release.InfoHash) && held(release.InfoHash)) return "already_held";
            if (Failed(release.InfoHash)) return "preferred_audio_not_delivered";
            return null;
        }

        var candidates = new List<(TorrentSearchResult Release, double Score)>();
        foreach (var release in results)
        {
            var rejection = Screen(release);
            if (rejection != null)
            {
                recorder.Reject(release, rejection);
                continue;
            }

            var verdict = profile.Evaluate(release, episode: true, forceLanguage: true);
            if (!verdict.Accepted)
            {
                recorder.Reject(release, verdict.Rejection!, verdict.Detail);
                continue;
            }

            recorder.Accept(release, verdict.Score);
            candidates.Add((release, verdict.Score));
        }

        NoteNotFreeleech(notFree, recorder, release => Screen(release) ?? (release.Labels?.HasAudio(entry.Language) == true ? null : "no_preferred_audio"));

        var ranked = candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Release.Seeders)
            .Select(c => c.Release).DistinctBy(r => TorrentGrabMemory.KeyOf(r) ?? r.DownloadUrl).Take(MaxCandidates).ToList();
        if (ranked.Count == 0)
        {
            outcome.Reason = Explain(recorder);
            return outcome;
        }

        // The torrent that brings the language to most of the season's episodes; at equal gain, one that holds only
        // this season (a multi-season pack would put other seasons' episodes into this folder as well).
        (TorrentSearchResult Release, byte[] Bytes, TorrentMetadata Metadata, HashSet<(int Season, int Episode)> Inside, int Gain, bool Single)? best = null;
        foreach (var release in ranked)
        {
            ct.ThrowIfCancellationRequested();
            var remembered = FromMemory(release, entry, null, held, known =>
            {
                if (!known.HasEpisodes) return null;
                var knownGain = known.EpisodeSet().Where(wanted.Contains).ToList();
                return knownGain.Count == 0
                    ? new QualityProfile.Verdict("no_wanted_episodes", "перевірено раніше", 0)
                    : profile.CheckSize(known.EpisodeBytes(knownGain), episode: true);
            }, out var rememberedDetail);
            if (remembered != null)
            {
                recorder.Reject(release, remembered, rememberedDetail);
                continue;
            }

            if (!GrabBudget.TryTake())
            {
                outcome.Transient = true;
                outcome.Reason = GrabLimitReason;
                break;
            }

            var (data, metadata) = await FetchAsync(release, recorder, outcome, ct);
            if (metadata == null)
            {
                continue;
            }

            _grabs?.Remember(release, metadata, null, episodes: true);
            if (held(metadata.Hash) || Failed(metadata.Hash))
            {
                recorder.Reject(release, held(metadata.Hash) ? "already_held" : "preferred_audio_not_delivered");
                continue;
            }

            if (ExternalAudio.TrackFile(metadata, entry.Language) is { } external)
            {
                recorder.Reject(release, "preferred_audio_external_only", ExternalAudio.Detail(external, entry.Language));
                continue;
            }

            var inside = NewEpisodesService.EpisodesInside(metadata);
            var gain = inside.Where(wanted.Contains).ToHashSet();
            if (gain.Count == 0)
            {
                recorder.Reject(release, "no_wanted_episodes");
                continue;
            }

            if (profile.CheckSize(NewEpisodesService.EpisodeBytes(metadata, gain), episode: true) is { } size)
            {
                recorder.Reject(release, size.Rejection!, size.Detail);
                continue;
            }

            var single = inside.All(e => e.Season == season);
            if (best == null || gain.Count > best.Value.Gain || (gain.Count == best.Value.Gain && single && !best.Value.Single))
            {
                best = (release, data!, metadata, inside, gain.Count, single);
            }

            if (gain.Count == wanted.Count && single)
            {
                break;
            }
        }

        if (best == null)
        {
            outcome.Reason ??= Explain(recorder);
            return outcome;
        }

        var (picked, bytes, meta, all, _, _) = best.Value;

        // What the series has, in every folder it lies in (a torrent added one by one can make one series of several).
        var folders = new List<string> { target.Folder };
        folders.AddRange(_lastLibrary.Where(e => e.IsSeries && !string.Equals(e.Path, target.Folder, StringComparison.Ordinal) && SameSeries(e, lib)).Select(e => e.Path));
        var before = folders.Distinct(StringComparer.Ordinal).Where(Directory.Exists)
            .SelectMany(dir => _engine.ListSeriesEpisodes(dir))
            .Where(f => f.Hash != null)
            .SelectMany(f => Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Select(e => (f.Season, e)))
            .ToHashSet();

        var category = _engine.GetCategoryNameForPath(target.Folder) ?? string.Empty;
        // From the add to the placement the automatic sync must not lay the new torrent out as a series of its own.
        using var reservation = _engine.ReservePlacement(meta.Hash);
        var torrent = await UploadAsync(bytes, meta.Hash, picked.Title, category, ct);
        if (torrent == null)
        {
            recorder.Reject(picked, "torrserver_rejected");
            return new Outcome { Transient = true, Reason = "TorrServer не прийняв торент" };
        }

        if (torrent.GetEffectiveFiles().Count == 0)
        {
            recorder.Reject(picked, "metadata_pending");
            await RemoveIfUnreferencedAsync(meta.Hash, ct);
            return new Outcome { Transient = true, Reason = "TorrServer ще не прочитав список файлів торента" };
        }

        var added = await _engine.AddTorrentToSeriesAsync(target.Folder, torrent, ct, StrmEngine.AddedByAudioUpgrade);
        if (!added.Success || added.Pending)
        {
            recorder.Reject(picked, added.Pending ? "metadata_pending" : "write_failed");
            // A failed add was taken back by the engine, overwritten episodes included: only a pending registration is
            // left to forget. Deleting the hash's files blindly could remove files of it the library already had.
            if (added.Pending)
            {
                await _engine.DeleteTorrentFilesAsync(meta.Hash, ct);
            }

            await RemoveIfUnreferencedAsync(meta.Hash, ct);
            return new Outcome { Transient = true, Reason = "не вдалося записати серії, див. журнал Jellyfin" };
        }

        // Episodes of this season the pack brings that the series did not have anywhere: new items, which must not
        // arrive marked watched. Every other file of the pack is a version of an episode that is there (its watched
        // state is the user's own) or an episode of another season, which is left as Jellyfin finds it.
        var fresh = all.Where(e => e.Season == season && !before.Contains(e)).ToHashSet();
        if (fresh.Count > 0)
        {
            _guard?.MarkFresh(_engine.ListSeriesEpisodes(target.Folder)
                .Where(f => TorrentHash.Equal(f.Hash, meta.Hash) && Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Any(e => fresh.Contains((f.Season, e))))
                .Select(f => f.Path));
        }

        recorder.Pick(picked);
        return new Outcome { Added = true, Picked = picked, Hash = TorrentHash.Normalize(meta.Hash), ReleaseTitle = picked.Title };
    }

    private static bool SameSeries(LibraryEntry a, LibraryEntry b) =>
        (a.Tmdb != null && a.Tmdb == b.Tmdb) || (a.Tvdb != null && a.Tvdb == b.Tvdb) || (a.Imdb != null && a.Imdb == b.Imdb);

    // ------------------------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>The releases dropped as not freeleech: "not_freeleech" when they would have been taken, else why not.</summary>
    private static void NoteNotFreeleech(IReadOnlyList<TorrentSearchResult> dropped, PickRecorder recorder, Func<TorrentSearchResult, string?> screen)
    {
        foreach (var release in dropped)
        {
            if (recorder.Find(release) == null)
            {
                recorder.Reject(release, screen(release) ?? "not_freeleech");
            }
        }
    }

    private static string? Explain(PickRecorder recorder)
    {
        var (_, counts) = recorder.Build(0);
        if (counts.Count == 0)
        {
            return null;
        }

        if (counts.ContainsKey("no_preferred_audio") && counts.Keys.All(k => k is "no_preferred_audio" or "id_conflict" or "title_mismatch" or "title_or_year_mismatch" or "wrong_season" or "no_torrent_file" or "already_held" or "id_missing" or "not_single_movie"))
        {
            return "роздачі є, але жодна з озвучкою бажаною мовою";
        }

        if (counts.Keys.Any(k => k is "resolution_too_high" or "too_large" or "too_small" or "dv_without_hdr"))
        {
            return "є роздачі з озвучкою бажаною мовою, але не під профіль якості";
        }

        if (counts.ContainsKey("not_freeleech"))
        {
            return "є роздача з озвучкою бажаною мовою, але не freeleech";
        }

        return null;
    }

    /// <summary>Whether a torrent is in TorrServer or the library already (never taken, never cleaned up after); null when TorrServer cannot be asked.</summary>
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

    private async Task<(byte[]? Bytes, TorrentMetadata? Metadata)> FetchAsync(TorrentSearchResult release, PickRecorder recorder, Outcome outcome, CancellationToken ct)
    {
        byte[]? bytes;
        try
        {
            (bytes, var failed) = await DownloadAsync(release.DownloadUrl, ct);
            if (failed)
            {
                // The tracker or indexer did not answer properly (not "a magnet only"): try again soon.
                outcome.Transient = true;
                recorder.Reject(release, "metadata_unavailable");
                return (null, null);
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
            return (null, null);
        }

        var metadata = bytes == null ? null : TorrentMetadata.Read(bytes);
        if (metadata == null)
        {
            recorder.Reject(release, bytes == null ? "no_torrent_file" : "metadata_unavailable");
            return (null, null);
        }

        if (!string.IsNullOrWhiteSpace(release.InfoHash) && !TorrentHash.Equal(metadata.Hash, release.InfoHash))
        {
            _grabs?.Remember(release, metadata, "hash_mismatch");
            recorder.Reject(release, "hash_mismatch");
            return (null, null);
        }

        return (bytes, metadata);
    }

    private async Task<TorrTorrent?> UploadAsync(byte[] bytes, string hash, string title, string category, CancellationToken ct)
    {
        var torrent = await _torr.AddTorrentFileAsync(bytes, title.Length > 200 ? title[..200] : title, null, category, true, ct);
        if (torrent == null || !TorrentHash.Equal(torrent.Hash, hash))
        {
            return null;
        }

        for (var poll = 0; torrent.GetEffectiveFiles().Count == 0 && poll < 5; poll++)
        {
            await Task.Delay(PollDelay, ct);
            // "get" only for the torrent just added: it is in the swarm anyway.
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
            _logger.LogWarning("TorrServer did not remove the unused torrent {Hash}", hash);
        }
    }

    // The resolver downloads the link once and keeps the .torrent file: a second request would count as a second
    // download on a private tracker. A magnet (or a link that gave no file) has no file list to check before adding.
    private async Task<(byte[]? Bytes, bool Failed)> DownloadAsync(string link, CancellationToken ct)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return (null, false);
        }

        var resolved = await _links.ResolveAsync(link, ct);
        return resolved.Success ? (resolved.TorrentFile, resolved.FetchFailed) : (null, false);
    }

    private static string? StrmHash(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return TorrentHash.TryExtractFromStrm(text, out var hash) ? TorrentHash.Normalize(hash) : null;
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

    /// <summary>The preferred audio language (ISO 639-1), or empty when none is.</summary>
    private static string Language(PluginConfiguration? config = null) =>
        AudioLanguages.Normalize((config ?? Plugin.Instance?.Configuration ?? new PluginConfiguration()).PreferredAudioLanguage);

    // Callers hold _stateLock. The state of one language (created when it has none yet).
    private LanguageState StateFor(string language)
    {
        var file = LoadState();
        if (!file.Languages.TryGetValue(language, out var state))
        {
            state = new LanguageState();
            file.Languages[language] = state;
        }

        return state;
    }

    private StateFile LoadState()
    {
        if (_state != null)
        {
            return _state;
        }

        try
        {
            var legacy = !File.Exists(_statePath) && File.Exists(_legacyStatePath);
            if (legacy || File.Exists(_statePath))
            {
                _state = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(legacy ? _legacyStatePath : _statePath)) ?? new StateFile();
                _state.Languages ??= new Dictionary<string, LanguageState>(StringComparer.Ordinal);
                if (_state.Items != null || _state.Notes != null)
                {
                    // Written by a release that kept one list: of Ukrainian (up to 1.10), or of the language it names.
                    var single = AudioLanguages.Normalize(_state.Language) is { Length: > 0 } named ? named : "uk";
                    var target = _state.Languages.TryGetValue(single, out var known) ? known : _state.Languages[single] = new LanguageState();
                    target.Items.AddRange(_state.Items ?? new List<AudioWaitDto>());
                    target.Notes.AddRange(_state.Notes ?? new List<Note>());
                    _state.Items = null;
                    _state.Notes = null;
                    _state.Language = null;
                }

                foreach (var (language, state) in _state.Languages.ToList())
                {
                    state.Items ??= new List<AudioWaitDto>();
                    state.Notes ??= new List<Note>();
                    state.Items.RemoveAll(i => i == null || string.IsNullOrWhiteSpace(i.Key));
                    state.Notes.RemoveAll(n => n == null || string.IsNullOrWhiteSpace(n.Path));
                    foreach (var item in state.Items.Where(i => string.IsNullOrEmpty(i.Language)))
                    {
                        item.Language = language;
                    }
                }

                return _state;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The preferred-audio state file could not be read ({Type}); starting empty", ex.GetType().Name);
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
            _logger.LogWarning("The preferred-audio state file could not be written ({Type})", ex.GetType().Name);
        }
    }
}
