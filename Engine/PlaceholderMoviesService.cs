using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using Jellyfin.Plugin.Torr2Jelly.Search;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One movie placeholder as the placeholder check sees it. Shown on the settings page.</summary>
public sealed class MovieWatchDto
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int? TmdbId { get; set; }

    /// <summary>waiting | added | exists | no_id | error.</summary>
    public string State { get; set; } = string.Empty;
    public string? Message { get; set; }
    public string? ReleaseTitle { get; set; }
    public DateTime? AddedUtc { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime? NextCheckUtc { get; set; }

    /// <summary>When the movie was first found without a release: the longer ago, the rarer the search.</summary>
    public DateTime? WaitingSinceUtc { get; set; }

    /// <summary>The releases the last search looked at and what was made of them (see <see cref="PickCandidateDto"/>).</summary>
    public List<PickCandidateDto> Candidates { get; set; } = new();

    /// <summary>How many releases the last search refused for each reason.</summary>
    public Dictionary<string, int> RejectionCounts { get; set; } = new();

    public DateTime? LastCandidatesUtc { get; set; }
}

public sealed class MoviesRunReport
{
    public int Checked { get; set; }
    public int Added { get; set; }
    public List<string> Changes { get; set; } = new();
}

/// <summary>
/// Finds a release for movies that are only placeholders in the library. Each one goes through exactly the "Trending
/// now" Add (<see cref="MovieDiscoveryService.AddAsync"/>): the release must name the movie by id (or, with
/// <see cref="PluginConfiguration.AutoPickAllowTitleMatch"/>, by exact title and year), pass the tracker and freeleech
/// rules and hold exactly one movie file; then it takes the placeholder's place. Movies without a release are looked
/// at again after a day, and weekly once they have waited for two weeks.
/// </summary>
public sealed class PlaceholderMoviesService
{
    private static readonly TimeSpan RetryWaiting = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryStale = TimeSpan.FromDays(7);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(14);
    private static readonly TimeSpan RetryError = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryTransient = TimeSpan.FromHours(1);
    private static readonly TimeSpan RecheckExists = TimeSpan.FromDays(30);

    private static readonly HashSet<string> TransientReasons = new(StringComparer.Ordinal)
    {
        "search_failed", "torrserver_unavailable", "rollback_pending", "recovery_pending", "write_failed", "intake_superseded", "grab_limit"
    };

    private readonly WatchedStateGuard? _guard;
    private readonly ItemRefresher? _refresher;
    private readonly Notifier? _notifier;
    private readonly AudioUpgradeService? _audio;
    private readonly TmdbClient _tmdb;
    private readonly StrmEngine _engine;
    private readonly MovieDiscoveryService _discovery;
    private readonly ILogger<PlaceholderMoviesService> _logger;
    private readonly string _statePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private Dictionary<string, MovieWatchDto>? _state;

    /// <summary>Pause between two movies that were searched (indexer rate limits).</summary>
    internal TimeSpan SearchDelay { get; set; } = TimeSpan.FromSeconds(3);

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>.torrent files downloaded per run at most: every download is a grab on a private tracker.</summary>
    internal int MaxGrabsPerRun { get; set; } = 20;

    public PlaceholderMoviesService(TmdbClient tmdb, StrmEngine engine, MovieDiscoveryService discovery, IApplicationPaths paths, ILogger<PlaceholderMoviesService> logger, WatchedStateGuard? guard = null, Notifier? notifier = null, AudioUpgradeService? audio = null, ItemRefresher? refresher = null)
    {
        _guard = guard;
        _refresher = refresher;
        _notifier = notifier;
        _audio = audio;
        _tmdb = tmdb;
        _engine = engine;
        _discovery = discovery;
        _logger = logger;
        _statePath = Path.Combine(paths.DataPath, "torr2jelly-movies.json");
    }

    /// <summary>The movie placeholders seen by the last runs, the ones still waiting first.</summary>
    public List<MovieWatchDto> Status()
    {
        lock (_stateLock)
        {
            // Copies: callers (the API) blank the server paths, which must not reach the saved state.
            return LoadState().Values
                .Select(m => JsonSerializer.Deserialize<MovieWatchDto>(JsonSerializer.Serialize(m))!)
                .OrderByDescending(m => m.State == "added")
                .ThenByDescending(m => m.AddedUtc ?? DateTime.MinValue)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// One pass over the movie placeholders; <paramref name="force"/> ignores the per-movie schedule.
    /// <paramref name="onlyFolder"/> limits the pass to the placeholder in that folder (the item page's "check now").
    /// </summary>
    public async Task<MoviesRunReport> RunAsync(bool force, CancellationToken ct, string? onlyFolder = null)
    {
        var report = new MoviesRunReport();
        await _gate.WaitAsync(ct);
        using var budget = GrabBudget.Begin(MaxGrabsPerRun);
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var placeholders = _engine.ListMoviePlaceholders();
            if (onlyFolder == null)
            {
                Forget(placeholders);
            }

            var now = Clock();
            var only = onlyFolder == null ? null : Path.GetFullPath(onlyFolder);
            var due = placeholders
                .Where(p => only == null || string.Equals(Path.GetFullPath(p.Folder), only, StringComparison.Ordinal))
                .Select(p => (Placeholder: p, State: StateOf(p)))
                .Where(x => force || x.State.NextCheckUtc == null || x.State.NextCheckUtc <= now)
                .OrderBy(x => x.State.NextCheckUtc ?? DateTime.MinValue)
                .Take(only != null ? 1 : Math.Max(1, config.AutoMoviesMaxPerRun))
                .ToList();

            for (var i = 0; i < due.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (placeholder, state) = due[i];
                string? overview = null;
                try
                {
                    overview = await CheckAsync(placeholder, state, report, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Codes and type names only: tracker links and TMDb URLs carry keys.
                    _logger.LogWarning("Placeholder check of '{Name}' failed ({Type})", state.Name, ex.GetType().Name);
                    state.State = "error";
                    state.Message = ex is TmdbException or DiscoveryException ? "помилка: " + ex.Message : "помилка перевірки, див. журнал Jellyfin";
                    state.LastCheckedUtc = Clock();
                    state.NextCheckUtc = Clock() + RetryError;
                }

                // What the placeholder waits for, in its .nfo: the TV apps show it on the item.
                await WriteStatusAsync(placeholder, state, overview, ct);
                report.Checked++;
                SaveState();
                if (i + 1 < due.Count && SearchDelay > TimeSpan.Zero)
                {
                    await Task.Delay(SearchDelay, ct);
                }
            }

            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> CheckAsync(StrmEngine.MoviePlaceholder placeholder, MovieWatchDto state, MoviesRunReport report, CancellationToken ct)
    {
        var now = Clock();
        string? overview = null;
        state.LastCheckedUtc = now;
        var tmdbId = placeholder.TmdbId ?? (placeholder.ImdbId != null ? await _tmdb.FindMovieIdAsync(placeholder.ImdbId, ct) : null);
        state.TmdbId = tmdbId;
        if (tmdbId == null)
        {
            Set(state, "no_id", "TMDb не знає цього фільму за id із заглушки", now + RetryStale);
            return overview;
        }

        // The Add fills the placeholder it finds for these ids: it must be this one, never a second folder.
        var details = await _tmdb.GetMovieDetailsAsync(tmdbId.Value, ct);
        overview = details.Overview;
        var folder = _engine.FindMoviePlaceholderDirectory(tmdbId.Value, details.ImdbId ?? placeholder.ImdbId);
        if (folder == null || !string.Equals(Path.GetFullPath(folder), Path.GetFullPath(placeholder.Folder), StringComparison.Ordinal))
        {
            Set(state, "error", "id фільму на TMDb не збігаються з заглушкою", now + RetryStale);
            return overview;
        }

        var result = await _discovery.AddAsync(tmdbId.Value, ct);
        now = Clock();
        state.Candidates = result.Candidates;
        state.RejectionCounts = result.RejectionCounts;
        state.LastCandidatesUtc = result.Status == "exists" ? null : now;
        if (result.Status == "stream")
        {
            // The movie was only a placeholder until now: it must not arrive marked watched (see WatchedStateGuard).
            var streams = Directory.EnumerateFiles(placeholder.Folder, "*.strm")
                .Where(path => TorrentHash.TryExtractFromStrm(File.ReadAllText(path), out _))
                .ToList();
            // The note for the switch to the preferred audio language and the message come from the add itself (MovieDiscoveryService),
            // which "Trending now" Add shares.
            _guard?.MarkFresh(streams);
            state.State = "added";
            state.ReleaseTitle = result.ReleaseTitle;
            state.AddedUtc = now;
            state.WaitingSinceUtc = null;
            state.Message = "додано: " + result.ReleaseTitle;
            state.NextCheckUtc = null;
            report.Added++;
            report.Changes.Add(state.Name);
            _logger.LogInformation("Placeholder movie '{Name}' got a release: {Release}", state.Name, result.ReleaseTitle);
            return overview;
        }

        if (result.Status == "exists")
        {
            Set(state, "exists", "фільм уже є в бібліотеці з роздачею", now + RecheckExists);
            return overview;
        }

        if (TransientReasons.Contains(result.Reason))
        {
            Set(state, "waiting", Explain(result.Reason, result.Rejections), now + RetryTransient);
            return overview;
        }

        state.WaitingSinceUtc ??= now;
        var next = now - state.WaitingSinceUtc.Value >= StaleAfter ? RetryStale : RetryWaiting;
        Set(state, "waiting", Explain(result.Reason, result.Rejections), now + next);
        return overview;
    }

    /// <summary>
    /// Puts the state of a placeholder that is still waiting into its movie.nfo (see <see cref="PlaceholderStatusNfo"/>),
    /// or takes it out once the movie has its release. Written only when the line changes.
    /// </summary>
    private async Task WriteStatusAsync(StrmEngine.MoviePlaceholder placeholder, MovieWatchDto state, string? overview, CancellationToken ct)
    {
        var nfo = Path.Combine(placeholder.Folder, "movie.nfo");
        try
        {
            var filled = state.State is "added" or "exists";
            var status = filled ? null : StatusLine(state);
            if (!filled && (status == null || !_engine.IsPlaceholderOnlyFolder(placeholder.Folder)))
            {
                // A state goes only into a folder that is nothing but the placeholder, never into a real item's.
                return;
            }

            await _engine.UpdateNfoAsync(nfo, current => filled ? PlaceholderStatusNfo.Clear(current) : PlaceholderStatusNfo.Apply(current, status!, overview), ct);

            // The .nfo does not reach the item in every Jellyfin release (see ItemRefresher): the item is set as well. A
            // filled placeholder keeps its file name and so its item: the line and the tag come off it again (nothing
            // changes on an item that carries neither).
            if (_refresher != null)
            {
                foreach (var strm in Directory.EnumerateFiles(placeholder.Folder, "*.strm")
                    .Where(p => filled || StrmEngine.IsPlaceholderStrmText(File.ReadAllText(p))))
                {
                    await _refresher.ApplyStatusAsync(strm, isFolder: false, status, overview, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write the state of placeholder {Folder}", placeholder.Folder);
        }
    }

    /// <summary>The state line of a waiting placeholder: no time of day or next check in it, so it changes only with the state.</summary>
    internal static string? StatusLine(MovieWatchDto state) => state.State switch
    {
        "waiting" => (state.WaitingSinceUtc is { } since ? $"шукаємо роздачу з {since.ToLocalTime():dd.MM.yyyy}" : "шукаємо роздачу") +
                     (string.IsNullOrWhiteSpace(state.Message) ? "." : $": {state.Message}."),
        "error" or "no_id" => "автопошук не вдається" + (string.IsNullOrWhiteSpace(state.Message) ? "." : $": {state.Message}."),
        _ => null
    };

    private static string Explain(string reason, IReadOnlyCollection<string> rejections) => reason switch
    {
        // The closest refusals first: a release of this movie that only the quality profile turned down.
        "no_verified_release" or "no_verified_files" when rejections.Contains("no_preferred_audio") =>
            "роздачі цього фільму є, але без озвучки бажаною мовою; чекаємо на такий реліз",
        "no_verified_release" or "no_verified_files" when rejections.Any(r => r is "resolution_too_high" or "too_large" or "too_small" or "dv_without_hdr") =>
            "роздачі цього фільму є, але жодна не підходить під профіль якості",
        "no_verified_release" when rejections.Contains("id_missing") && rejections.Contains("not_freeleech") =>
            "є роздачі цього фільму не freeleech, а також роздачі без id, які бере лише перемикач «дозволити без id»",
        "no_verified_release" when rejections.Contains("id_missing") =>
            "є лише роздачі без id (Toloka, Mazepa); їх бере перемикач «дозволити без id» в «Популярне зараз»",
        "no_verified_release" when rejections.Contains("not_freeleech") => "є лише роздачі не freeleech",
        "no_verified_release" => "на трекерах немає роздачі, що точно є цим фільмом",
        "no_verified_files" => "роздачі знайдено, але жодна не містить рівно один файл фільму",
        "metadata_unavailable" => "не вдалося завантажити .torrent роздачі",
        "search_failed" => "пошук не вдався, повтор за годину",
        "torrserver_unavailable" => $"{BackendNames.UkTitle()} недоступний, повтор за годину",
        "grab_limit" => "вичерпано ліміт завантажень .torrent за прогін, повтор за годину",
        _ => "роздачу не додано (" + reason + ")"
    };

    private static void Set(MovieWatchDto state, string code, string message, DateTime next)
    {
        state.State = code;
        state.Message = message;
        state.NextCheckUtc = next;
    }

    // ------------------------------------------------------------------------------------------------------------
    // State (small JSON file in the plugin data folder)
    // ------------------------------------------------------------------------------------------------------------

    private MovieWatchDto StateOf(StrmEngine.MoviePlaceholder placeholder)
    {
        lock (_stateLock)
        {
            var state = LoadState();
            if (!state.TryGetValue(placeholder.Folder, out var entry))
            {
                entry = new MovieWatchDto { Key = placeholder.Folder };
                state[placeholder.Folder] = entry;
            }

            entry.Name = Path.GetFileName(placeholder.Folder);
            return entry;
        }
    }

    // A placeholder that is gone (filled by hand, deleted) is forgotten; an added one stays listed for a week.
    private void Forget(IReadOnlyList<StrmEngine.MoviePlaceholder> placeholders)
    {
        lock (_stateLock)
        {
            var known = placeholders.Select(p => p.Folder).ToHashSet(StringComparer.Ordinal);
            var state = LoadState();
            var cutoff = Clock() - TimeSpan.FromDays(7);
            foreach (var (key, entry) in state.ToList())
            {
                if (!known.Contains(key) && !(entry.State == "added" && entry.AddedUtc > cutoff))
                {
                    state.Remove(key);
                }
            }
        }
    }

    private Dictionary<string, MovieWatchDto> LoadState()
    {
        if (_state != null)
        {
            return _state;
        }

        try
        {
            if (File.Exists(_statePath))
            {
                var list = JsonSerializer.Deserialize<List<MovieWatchDto>>(File.ReadAllText(_statePath)) ?? new List<MovieWatchDto>();
                _state = list.Where(e => !string.IsNullOrWhiteSpace(e.Key)).GroupBy(e => e.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                return _state;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The placeholder-movie state file could not be read ({Type}); starting empty", ex.GetType().Name);
        }

        _state = new Dictionary<string, MovieWatchDto>(StringComparer.Ordinal);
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
                _logger.LogWarning("The placeholder-movie state file could not be written ({Type})", ex.GetType().Name);
            }
        }
    }
}
