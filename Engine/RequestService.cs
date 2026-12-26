using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>The caller of a request action.</summary>
public sealed record RequestUser(Guid Id, string Name, bool IsAdmin);

/// <summary>Something an administrator may want to hear about (the notifier sends it to Telegram).</summary>
/// <param name="Kind">new_request (waits for approval) | start_failed | not_found (the first search found no release).</param>
/// <param name="Code">For start_failed and not_found: why (category_unavailable, no_verified_release, ...).</param>
/// <param name="MediaKind">movie | series (for not_found).</param>
public sealed record RequestNotice(string Kind, string Title, int? Year, string UserName, string? Code = null, string? MediaKind = null);

/// <summary>The outcome of <see cref="RequestService.CreateAsync"/>: an error code, or the request.</summary>
public sealed record RequestCreateResult(string? Error, RequestViewDto? Request, Guid? ItemId = null);

/// <summary>
/// "I want to watch": any user asks for a movie or a series found on TMDb. An approved request becomes what an
/// administrator would do by hand: a movie goes through the verified "Trending now" Add (placeholder plus automatic
/// pick, see <see cref="DiscoveryJobs"/>); a series becomes a series placeholder that the new-episode check searches
/// for (see <see cref="RequestStore.IsRequestedSeries"/>). Nothing is ever removed from the library by a request:
/// withdrawing or rejecting one only changes the request.
/// </summary>
public sealed class RequestService
{
    private static readonly Regex PosterUrlPattern = new(@"^https://image\.tmdb\.org/t/p/[a-z0-9]+/[A-Za-z0-9._-]+$", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly TimeSpan SnapshotTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SeriesScanWait = TimeSpan.FromMinutes(3);

    // How long starting a fulfilment may take (TMDb lookups, writing the placeholder), whatever the HTTP request does.
    private static readonly TimeSpan StartBudget = TimeSpan.FromMinutes(2);

    private readonly RequestStore _store;
    private readonly StrmEngine _engine;
    private readonly TmdbClient _tmdb;
    private readonly DiscoveryJobs _jobs;
    private readonly NewEpisodesService _episodes;
    private readonly PlaceholderMoviesService _movies;
    private readonly ILibraryManager _library;
    private readonly ILogger<RequestService> _logger;
    private readonly RunJournal? _journal;
    private readonly ItemVisibility? _visibility;
    private readonly object _cacheLock = new();
    private readonly Dictionary<Guid, Guid> _jobOf = new();

    // Approved series whose one-off check (CheckWhenScannedAsync) is still ahead.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _scanPending = new();
    private (DateTime At, LibraryIdSnapshot Snapshot, Dictionary<string, Guid> Items)? _cache;

    public RequestService(
        RequestStore store,
        StrmEngine engine,
        TmdbClient tmdb,
        DiscoveryJobs jobs,
        NewEpisodesService episodes,
        PlaceholderMoviesService movies,
        ILibraryManager library,
        ILogger<RequestService> logger,
        RunJournal? journal = null,
        ItemVisibility? visibility = null,
        Notifications.Notifier? notifier = null)
    {
        _visibility = visibility;
        if (notifier != null)
        {
            Notice += notice => Announce(notifier, notice);
        }

        _store = store;
        _engine = engine;
        _tmdb = tmdb;
        _jobs = jobs;
        _episodes = episodes;
        _movies = movies;
        _library = library;
        _logger = logger;
        _journal = journal;
    }

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Raised for new requests and failed fulfilments. Handlers must return quickly and not throw.</summary>
    public event Action<RequestNotice>? Notice;

    /// <summary>Pause between two looks at a movie request's first search (tests shorten it).</summary>
    internal TimeSpan JobPoll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Pause between two looks for the series item a new placeholder becomes (tests shorten it).</summary>
    internal TimeSpan SeriesScanPoll { get; set; } = TimeSpan.FromSeconds(15);

    public static string? NormalizeKind(string? kind) => (kind ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "movie" => "movie",
        "series" or "tv" or "show" => "series",
        _ => null
    };

    public static string? SanitizePoster(string? url) =>
        !string.IsNullOrWhiteSpace(url) && url.Length <= 300 && PosterUrlPattern.IsMatch(url.Trim()) ? url.Trim() : null;

    // ------------------------------------------------------------------------------------------------------------
    // Quota and configuration
    // ------------------------------------------------------------------------------------------------------------

    public RequestConfigDto GetConfig(RequestUser user)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var days = Math.Max(1, config.RequestsPerUserDays);
        var mine = List(user, all: false);
        return new RequestConfigDto
        {
            Enabled = config.RequestsEnabled,
            AutoApprove = config.RequestsAutoApprove,
            IsAdmin = user.IsAdmin,
            Limit = user.IsAdmin ? 0 : Math.Max(0, config.RequestsPerUserLimit),
            Days = days,
            Used = _store.CountCreatedSince(user.Id, Clock() - TimeSpan.FromDays(days)),
            Open = mine.Count(r => r.State is not ("ready" or "rejected")),
            PendingForAdmin = user.IsAdmin ? _store.All().Count(r => r.Status == RequestStatus.Pending) : 0
        };
    }

    // ------------------------------------------------------------------------------------------------------------
    // Actions
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Creates a request (or joins the open one for the same title). Error codes: requests_disabled, invalid_kind,
    /// invalid_id, in_library, quota_exceeded, and the TMDb codes.
    /// </summary>
    public async Task<RequestCreateResult> CreateAsync(RequestUser user, string? kind, int tmdbId, string? posterUrl, CancellationToken ct)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.RequestsEnabled)
        {
            return new RequestCreateResult("requests_disabled", null);
        }

        var normalized = NormalizeKind(kind);
        if (normalized == null)
        {
            return new RequestCreateResult("invalid_kind", null);
        }

        if (tmdbId <= 0)
        {
            return new RequestCreateResult("invalid_id", null);
        }

        var (snapshot, items) = Library(refresh: true);
        var inLibrary = snapshot.Lookup(normalized, tmdbId, null);
        var inLibraryItem = ItemOf(items, normalized, tmdbId);
        var visible = Visible(user, inLibraryItem);
        if (inLibrary == LibraryIdSnapshot.AsStream && visible)
        {
            return new RequestCreateResult("in_library", null, inLibraryItem);
        }

        // In the library (with a stream or only as a placeholder) but in a library this user may not open. They are
        // never told: the request is their own (never joined to somebody else's, which would cost no quota and
        // show its state). A title that is there with a stream waits for an administrator, who sees it is there.
        var ownOnly = inLibrary != null && !visible;
        var inHiddenLibrary = ownOnly && inLibrary == LibraryIdSnapshot.AsStream;

        if (ownOnly)
        {
            // Never joined to somebody else's request: that would cost no quota and show its state. The user's own
            // open request for the title is returned as it is.
            var own = _store.All().FirstOrDefault(r => r.Kind == normalized && r.TmdbId == tmdbId && r.Status != RequestStatus.Rejected && IsMine(r, user));
            if (own != null)
            {
                return new RequestCreateResult(null, View(own, user));
            }
        }
        else
        {
            var open = _store.FindOpen(normalized, tmdbId);
            if (open != null)
            {
                return new RequestCreateResult(null, await JoinAsync(open, user, ct));
            }
        }

        // Checked here before TMDb is asked, and again atomically when the request is stored (TryAdd).
        var limit = user.IsAdmin ? 0 : Math.Max(0, config.RequestsPerUserLimit);
        var since = Clock() - TimeSpan.FromDays(Math.Max(1, config.RequestsPerUserDays));
        if (limit > 0 && _store.CountCreatedSince(user.Id, since) >= limit)
        {
            return new RequestCreateResult("quota_exceeded", null);
        }

        // Names, years and posters come from TMDb, never from the client (the poster only after a strict check).
        string title;
        string? original;
        int? year;
        var poster = SanitizePoster(posterUrl);
        try
        {
            if (normalized == "movie")
            {
                var movie = await _tmdb.GetMovieDetailsAsync(tmdbId, ct);
                title = movie.Title;
                original = movie.OriginalTitle;
                year = movie.Year;
                poster = SanitizePoster(movie.PosterUrl) ?? poster;
            }
            else
            {
                var series = await _tmdb.GetSeriesStateAsync(tmdbId, ct);
                title = series.Name ?? series.OriginalName ?? string.Empty;
                original = series.OriginalName;
                year = series.FirstAirYear;
            }
        }
        catch (TmdbException ex)
        {
            return new RequestCreateResult(ex.Code, null);
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return new RequestCreateResult(TmdbClient.CodeFailed, null);
        }

        var (outcome, stored) = _store.TryAdd(
            new WatchRequest
            {
                Kind = normalized,
                TmdbId = tmdbId,
                Title = Truncate(title, 200)!,
                OriginalTitle = Truncate(original, 200),
                Year = year,
                PosterUrl = poster,
                UserId = user.Id,
                CreatedBy = user.Id,
                UserName = Truncate(user.Name, 100) ?? string.Empty,
                CreatedUtc = Clock(),
                InHiddenLibrary = inHiddenLibrary
            },
            limit,
            since,
            ownOnly);
        if (outcome == RequestAddOutcome.QuotaExceeded)
        {
            return new RequestCreateResult("quota_exceeded", null);
        }

        if (outcome == RequestAddOutcome.Exists)
        {
            // Somebody (or, for a hidden title, the user themself) asked for the same title at the same moment.
            return new RequestCreateResult(null, ownOnly ? View(stored!, user) : await JoinAsync(stored!, user, ct));
        }

        var request = stored!;
        _logger.LogInformation("Request from {User}: {Kind} {Title} ({Year})", request.UserName, request.Kind, request.Title, request.Year);

        // Never automatically for a title in a hidden library: starting it could put a second copy of a series into
        // another category. An administrator decides.
        if (user.IsAdmin || (config.RequestsAutoApprove && !inHiddenLibrary))
        {
            await ApproveAsync(request.Id, user.IsAdmin ? user : new RequestUser(Guid.Empty, "auto", true), ct);

            // Answered as the caller sees it (not as the approving "auto" administrator: no DecidedBy, no hidden ids).
            return new RequestCreateResult(null, View(_store.Get(request.Id) ?? request, user));
        }

        Raise(new RequestNotice("new_request", request.Title, request.Year, request.UserName));
        return new RequestCreateResult(null, View(request, user));
    }

    // Adds the user to an open request (no quota is used); an administrator asking for a pending title approves it.
    private async Task<RequestViewDto?> JoinAsync(WatchRequest open, RequestUser user, CancellationToken ct)
    {
        if (open.UserId != user.Id && !open.AlsoRequestedBy.Contains(user.Id))
        {
            open = _store.Update(open.Id, r =>
            {
                r.AlsoRequestedBy.Add(user.Id);
                r.UserNames[user.Id] = Truncate(user.Name, 100) ?? string.Empty;
            }) ?? open;
        }

        if (user.IsAdmin && open.Status == RequestStatus.Pending)
        {
            return await ApproveAsync(open.Id, user, ct);
        }

        return View(open, user);
    }

    /// <summary>
    /// Approves a request and starts its fulfilment; on an approved request it retries the fulfilment (after a
    /// failure). Null when there is no such request. Once the approval is stored the fulfilment no longer depends on
    /// <paramref name="ct"/> (the HTTP request may end first); a start that cannot finish leaves "start_failed".
    /// </summary>
    public async Task<RequestViewDto?> ApproveAsync(Guid id, RequestUser admin, CancellationToken ct)
    {
        var request = _store.Update(id, r =>
        {
            if (r.Status != RequestStatus.Approved)
            {
                r.Status = RequestStatus.Approved;
                r.DecidedUtc = Clock();
                r.DecidedBy = Truncate(admin.Name, 100);
                r.Note = null;
            }

            r.Problem = null;
        });
        if (request == null)
        {
            return null;
        }

        using var run = _journal?.Begin("request", "manual");
        using var budget = new CancellationTokenSource(StartBudget);
        try
        {
            if (Library(refresh: true).Snapshot.Lookup(request.Kind, request.TmdbId, null) == LibraryIdSnapshot.AsStream)
            {
                // Already in the library (a hidden library, or it arrived meanwhile): nothing to fetch.
            }
            else if (request.Kind == "movie")
            {
                StartMovie(request);
            }
            else
            {
                await StartSeriesAsync(request, budget.Token);
            }

            var after = _store.Get(id) ?? request;
            run?.Succeed(new RunSummary(new Dictionary<string, int>(), after.Title + (after.Problem != null ? " — " + after.Problem : string.Empty)));
            Invalidate();
            return View(after, admin);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Fulfilling the request for '{Title}' failed ({Type})", request.Title, ex.GetType().Name);
            var code = ex is TmdbException tmdb ? tmdb.Code : ex is DiscoveryException discovery ? discovery.Code : "start_failed";
            var failed = _store.Update(id, r => r.Problem = code) ?? request;
            run?.Fail(ex);
            Raise(new RequestNotice("start_failed", failed.Title, failed.Year, failed.UserName, code));
            return View(failed, admin);
        }
    }

    public RequestViewDto? Reject(Guid id, RequestUser admin, string? note)
    {
        var request = _store.Update(id, r =>
        {
            r.Status = RequestStatus.Rejected;
            r.DecidedUtc = Clock();
            r.DecidedBy = Truncate(admin.Name, 100);
            r.Note = Truncate(string.IsNullOrWhiteSpace(note) ? null : note.Trim(), 300);
        });
        return request == null ? null : View(request, admin);
    }

    /// <summary>
    /// Withdraws the caller's request (an administrator may remove any). Another user who joined the request takes it
    /// over instead. Returns "not_found", "forbidden" or null on success. Never touches the library.
    /// </summary>
    public string? Withdraw(Guid id, RequestUser user)
    {
        var request = _store.Get(id);
        if (request == null)
        {
            return "not_found";
        }

        var owner = request.UserId == user.Id;
        var joined = request.AlsoRequestedBy.Contains(user.Id);
        if (!owner && !joined && !user.IsAdmin)
        {
            return "forbidden";
        }

        if (joined && !owner)
        {
            _store.Update(id, r => r.AlsoRequestedBy.Remove(user.Id));
            return null;
        }

        if (owner && request.AlsoRequestedBy.Count > 0 && !user.IsAdmin)
        {
            // The first user who joined takes it over. The request keeps counting toward its creator's quota.
            _store.Update(id, r =>
            {
                var next = r.AlsoRequestedBy[0];
                r.UserId = next;
                r.AlsoRequestedBy.RemoveAt(0);
                r.UserName = r.UserNames.TryGetValue(next, out var name) ? name : string.Empty;
                r.UserNames.Remove(next);
            });
            return null;
        }

        // Not deleted: a withdrawn request still counts toward the quota until its window has passed.
        _store.MarkWithdrawn(id);
        return null;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Views
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>The caller's requests (<paramref name="all"/> and an administrator: everybody's), newest first.</summary>
    public List<RequestViewDto> List(RequestUser user, bool all)
    {
        var requests = _store.All()
            .Where(r => (all && user.IsAdmin) || r.UserId == user.Id || r.AlsoRequestedBy.Contains(user.Id))
            .OrderByDescending(r => r.CreatedUtc)
            .ToList();
        if (requests.Count == 0)
        {
            return new List<RequestViewDto>();
        }

        var context = new ViewContext(this);
        return requests.Select(r => View(r, user, context)).ToList();
    }

    /// <summary>
    /// The open request for a title as <paramref name="user"/> sees it (their own first: a title in a hidden library may
    /// have one per user), or null.
    /// </summary>
    public RequestViewDto? FindForTitle(string kind, int tmdbId, RequestUser user)
    {
        var open = _store.All().Where(r => r.Kind == kind && r.TmdbId == tmdbId && r.Status != RequestStatus.Rejected).ToList();
        var chosen = open.FirstOrDefault(r => IsMine(r, user)) ?? open.FirstOrDefault();
        return chosen == null ? null : View(chosen, user);
    }

    /// <summary>Annotates TMDb search results with library and request state.</summary>
    public List<RequestSearchResultDto> Annotate(IEnumerable<TmdbResultDto> results, RequestUser user)
    {
        var (snapshot, items) = Library(refresh: false);
        var open = _store.All().Where(r => r.Status != RequestStatus.Rejected).ToList();
        var context = new ViewContext(this);
        var list = new List<RequestSearchResultDto>();
        foreach (var m in results)
        {
            var kind = m.Kind == "series" ? "series" : "movie";
            var request = open.FirstOrDefault(r => r.Kind == kind && r.TmdbId == m.TmdbId && IsMine(r, user))
                ?? open.FirstOrDefault(r => r.Kind == kind && r.TmdbId == m.TmdbId);

            // A regular user only learns that a title is in the library when they may see its item: not from the
            // library state, and not from the state of somebody else's request for it either.
            var itemId = ItemOf(items, kind, m.TmdbId);
            var inLibrary = snapshot.Lookup(kind, m.TmdbId, null);
            if (!Visible(user, itemId))
            {
                if (inLibrary != null && request != null && !IsMine(request, user))
                {
                    request = null;
                }

                itemId = null;
                inLibrary = null;
            }

            var view = request == null ? null : View(request, user, context);

            list.Add(new RequestSearchResultDto
            {
                TmdbId = m.TmdbId,
                Kind = kind,
                Title = m.Title,
                OriginalTitle = m.OriginalTitle,
                Year = m.Year,
                Overview = m.Overview,
                PosterUrl = SanitizePoster(m.PosterUrl),
                InLibraryAs = inLibrary,
                ItemId = itemId,
                RequestId = request?.Id,
                RequestState = view?.State,
                RequestedByMe = request != null && IsMine(request, user)
            });
        }

        return list;
    }

    private RequestViewDto View(WatchRequest r, RequestUser user) => View(r, user, new ViewContext(this));

    /// <summary>Everything a batch of views shares: one library snapshot, one read of each state file.</summary>
    private sealed class ViewContext
    {
        private readonly RequestService _owner;
        private List<MovieWatchDto>? _movies;
        private List<EpisodeWatchDto>? _series;
        private (LibraryIdSnapshot Snapshot, Dictionary<string, Guid> Items)? _library;

        public ViewContext(RequestService owner) => _owner = owner;

        public (LibraryIdSnapshot Snapshot, Dictionary<string, Guid> Items) Library => _library ??= _owner.Library(refresh: false);

        public List<MovieWatchDto> Movies => _movies ??= _owner._movies.Status();

        public List<EpisodeWatchDto> Series => _series ??= _owner._episodes.Status();
    }

    private RequestViewDto View(WatchRequest r, RequestUser user, ViewContext context)
    {
        var mine = r.UserId == user.Id || r.AlsoRequestedBy.Contains(user.Id);
        var view = new RequestViewDto
        {
            Id = r.Id,
            Kind = r.Kind,
            TmdbId = r.TmdbId,
            Title = r.Title,
            OriginalTitle = r.OriginalTitle,
            Year = r.Year,
            PosterUrl = r.PosterUrl,
            UserName = user.IsAdmin || r.UserId == user.Id ? r.UserName : string.Empty,
            Mine = mine,
            Requesters = 1 + r.AlsoRequestedBy.Count,
            CreatedUtc = r.CreatedUtc,
            DecidedUtc = r.DecidedUtc,
            DecidedBy = user.IsAdmin ? r.DecidedBy : null,
            Status = r.Status,
            Note = r.Note
        };

        view.InHiddenLibrary = user.IsAdmin && r.InHiddenLibrary;
        if (r.Status == RequestStatus.Rejected)
        {
            view.State = "rejected";
            return view;
        }

        if (r.Status == RequestStatus.Pending)
        {
            view.State = "pending";
            return view;
        }

        var (snapshot, items) = context.Library;
        var inLibrary = snapshot.Lookup(r.Kind, r.TmdbId, null);
        var itemId = ItemOf(items, r.Kind, r.TmdbId);
        // A user who joined before the title landed in a library they may not open sees it like its creator does
        // ("in a library you have no access to"): nobody joins a request for a hidden title any more (see CreateAsync).
        var visible = Visible(user, itemId);
        view.ItemId = visible ? itemId : null;

        if (inLibrary == LibraryIdSnapshot.AsStream)
        {
            view.State = "ready";
            view.ReadyElsewhere = !visible;
            view.ReadyUtc = r.ReadyUtc;
            if (r.ReadyUtc == null)
            {
                view.ReadyUtc = _store.Update(r.Id, x => x.ReadyUtc ??= Clock())?.ReadyUtc ?? Clock();
            }

            return view;
        }

        if (r.Kind == "movie")
        {
            DeriveMovie(r, view, inLibrary, context);
        }
        else
        {
            DeriveSeries(r, view, inLibrary, context);
        }

        // Nothing will look again by itself while the automatic check is off: say so instead of a next check that
        // never comes.
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var autoOn = r.Kind == "movie" ? config.AutoMoviesFillPlaceholders : config.AutoEpisodesEnabled;
        var oneCheckAhead = r.Kind == "movie" ? _jobs.ActiveFor(r.TmdbId) != null : _scanPending.ContainsKey(r.Id);
        if (!autoOn && !oneCheckAhead && view.State is "not_found" or "searching" or "error")
        {
            view.NextCheckUtc = null;
            if (view.State != "error")
            {
                view.Reason = "auto_off";
            }
        }

        return view;
    }

    private void DeriveMovie(WatchRequest r, RequestViewDto view, string? inLibrary, ViewContext context)
    {
        if (_jobs.ActiveFor(r.TmdbId) != null)
        {
            view.State = "searching";
            return;
        }

        DiscoveryJobDto? job = null;
        lock (_cacheLock)
        {
            if (_jobOf.TryGetValue(r.Id, out var jobId))
            {
                job = _jobs.Get(jobId);
            }
        }

        var watch = context.Movies.FirstOrDefault(m => m.TmdbId == r.TmdbId);
        if (watch != null)
        {
            view.LastCheckedUtc = watch.LastCheckedUtc;
            view.NextCheckUtc = watch.NextCheckUtc;
            view.Message = watch.Message;
            view.State = watch.State switch
            {
                "added" or "exists" => "ready",
                "waiting" => "not_found",
                "error" or "no_id" => "error",
                _ => "searching"
            };
            view.Reason = watch.State == "waiting" ? "no_verified_release" : watch.State;
            return;
        }

        if (job?.Status == "failed")
        {
            view.State = "error";
            view.Reason = job.Code;
            return;
        }

        if (job?.Result is { } result && result.Status == "placeholder")
        {
            view.State = "not_found";
            view.Reason = result.Reason;
            return;
        }

        if (r.Problem != null)
        {
            view.State = "error";
            view.Reason = r.Problem;
            return;
        }

        // Approved, the placeholder is (or will shortly be) there and the scheduled check has not looked at it yet.
        view.State = inLibrary == null && job == null ? "error" : "searching";
        if (view.State == "error")
        {
            view.Reason = "not_started";
        }
    }

    private static void DeriveSeries(WatchRequest r, RequestViewDto view, string? inLibrary, ViewContext context)
    {
        if (r.Problem != null && inLibrary == null)
        {
            view.State = "error";
            view.Reason = r.Problem;
            return;
        }

        var watch = context.Series.FirstOrDefault(s => s.TmdbId == r.TmdbId);
        if (watch == null)
        {
            view.State = "searching";
            return;
        }

        view.LastCheckedUtc = watch.LastCheckedUtc;
        view.NextCheckUtc = watch.NextCheckUtc;
        view.Message = watch.Message;
        view.Reason = watch.State;
        view.State = watch.State switch
        {
            "added" or "complete" => "ready",
            "missing" or "placeholder" or "duplicate" => "not_found",
            "error" or "no_id" or "disabled" => "error",
            _ => "searching"
        };
    }

    // ------------------------------------------------------------------------------------------------------------
    // Fulfilment
    // ------------------------------------------------------------------------------------------------------------

    private void StartMovie(WatchRequest request)
    {
        // The same verified intake as "Trending now" Add: placeholder first, then a release that names the movie by id.
        var job = _jobs.Start(request.TmdbId);
        lock (_cacheLock)
        {
            _jobOf[request.Id] = job.JobId;
        }

        _ = Task.Run(() => WatchMovieJobAsync(request, job.JobId));
    }

    // Says when the first search for an approved movie found no release (a found one is announced by the intake).
    private async Task WatchMovieJobAsync(WatchRequest request, Guid jobId)
    {
        try
        {
            for (var i = 0; i < 90; i++)
            {
                await Task.Delay(JobPoll);
                var job = _jobs.Get(jobId);
                if (job == null || job.Status is "queued" or "running")
                {
                    if (job == null)
                    {
                        return;
                    }

                    continue;
                }

                if (job.Status == "completed" && job.Result is { Status: "placeholder" } result)
                {
                    Raise(new RequestNotice("not_found", request.Title, request.Year, request.UserName, result.Reason, "movie"));
                }

                Invalidate();
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Following the request's search failed");
        }
    }

    private async Task StartSeriesAsync(WatchRequest request, CancellationToken ct)
    {
        var category = _engine.GetDefaultCategoryName("show");
        if (string.IsNullOrEmpty(category))
        {
            // Thrown so that the run is recorded as failed and the failure is announced like any other.
            throw new DiscoveryException(PlaceholderResult.ReasonCategoryUnavailable);
        }

        var series = await _tmdb.GetSeriesStateAsync(request.TmdbId, ct);
        var ids = await _tmdb.GetExternalIdsAsync("series", request.TmdbId, ct);

        // The folder keeps the library's Latin naming: the original title when it is Latin, else the English one.
        var folderTitle = IsLatin(series.OriginalName) ? series.OriginalName! : null;
        if (folderTitle == null)
        {
            try
            {
                var english = await _tmdb.GetEnglishTitleAsync("series", request.TmdbId, ct);
                folderTitle = IsLatin(english) ? english : null;
            }
            catch (TmdbException ex) when (ex.Code == TmdbClient.CodeFailed)
            {
                // fall back to the names already known
            }
        }

        folderTitle ??= series.OriginalName ?? series.Name ?? request.Title;
        var result = await _engine.CreateSeriesPlaceholderAsync(category, folderTitle, series.FirstAirYear, ids.ImdbId, ids.TvdbId, request.TmdbId, ct);
        if (result.Status == PlaceholderResult.StatusError)
        {
            throw new DiscoveryException(result.Reason ?? PlaceholderResult.ReasonWriteFailed);
        }

        var folder = result.Folder;
        _store.Update(request.Id, r => r.Folder = folder);
        if (!string.IsNullOrEmpty(folder))
        {
            _engine.NotifyPathChanged(folder);
            _scanPending[request.Id] = 0;
            _ = Task.Run(() => CheckWhenScannedAsync(request.Id, request.TmdbId, folder));
        }
    }

    // Jellyfin needs a moment to turn a new placeholder folder into a series item; the new-episode check only works on
    // items. Once it is there, that one series is checked right away instead of at the next scheduled run.
    private async Task CheckWhenScannedAsync(Guid requestId, int tmdbId, string folder)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        try
        {
            var deadline = Clock() + SeriesScanWait;
            Guid? itemId = null;
            while (itemId == null && Clock() < deadline)
            {
                itemId = FindSeriesItem(tmdbId, folder);
                if (itemId == null)
                {
                    await Task.Delay(SeriesScanPoll, cts.Token);
                }
            }

            if (itemId == null)
            {
                _logger.LogInformation("The series of request {Request} is not in the library yet; the scheduled check will pick it up", requestId);
                return;
            }

            var report = await _episodes.RunAsync(force: true, onlyItem: itemId, cts.Token);
            _logger.LogInformation("Requested series checked: {Added} episode(s) added", report.Added);
            if (report.Added == 0 && _store.Get(requestId) is { } request)
            {
                Raise(new RequestNotice("not_found", request.Title, request.Year, request.UserName, _episodes.Status().FirstOrDefault(s => s.ItemId == itemId)?.State, "series"));
            }
            Invalidate();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Checking the requested series failed ({Type})", ex.GetType().Name);
        }
        finally
        {
            _scanPending.TryRemove(requestId, out _);
            Invalidate();
        }
    }

    // A new request (for the administrator to decide) and a request whose fulfilment could not start. That a requested
    // title arrived is told by the notices of the jobs that bring it (placeholder filled, episodes added).
    private static void Announce(Notifications.Notifier notifier, RequestNotice notice)
    {
        var what = notice.Title + (notice.Year is { } year ? $" ({year.ToString(CultureInfo.InvariantCulture)})" : string.Empty);
        var who = string.IsNullOrEmpty(notice.UserName) ? string.Empty : $" від {notice.UserName}";
        if (notice.Kind == "new_request")
        {
            notifier.Publish(Notifications.NotificationKind.NewRequest, $"🙋 Новий запит{who}: {what}. Чекає схвалення на вкладці «Запити».");
        }
        else if (notice.Kind == "not_found")
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var autoOn = notice.MediaKind == "series" ? config.AutoEpisodesEnabled : config.AutoMoviesFillPlaceholders;
            var later = autoOn ? "Перевірка триватиме за розкладом." : "Автоматичний пошук вимкнено: перевірте вручну.";
            notifier.Publish(Notifications.NotificationKind.RequestNotFound, $"🔎 Запит{who} на «{what}»: перевіреної роздачі поки немає{(notice.Code == null ? "" : " (" + notice.Code + ")")}. {later}");
        }
        else if (notice.Kind == "start_failed")
        {
            notifier.Publish(Notifications.NotificationKind.Failure, $"⚠️ Запит{who} на «{what}» не вдалося почати виконувати{(notice.Code == null ? "." : ": " + notice.Code)}");
        }
    }

    private void Raise(RequestNotice notice)
    {
        try
        {
            Notice?.Invoke(notice);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A request notice listener failed");
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Library lookups (cached briefly: one snapshot serves a list of views and the searches typed in a row)
    // ------------------------------------------------------------------------------------------------------------

    private void Invalidate()
    {
        lock (_cacheLock)
        {
            _cache = null;
        }
    }

    private (LibraryIdSnapshot Snapshot, Dictionary<string, Guid> Items) Library(bool refresh)
    {
        lock (_cacheLock)
        {
            if (!refresh && _cache is { } cached && Clock() - cached.At < SnapshotTtl)
            {
                return (cached.Snapshot, cached.Items);
            }
        }

        var snapshot = _engine.BuildLibraryIdSnapshot();
        var items = new Dictionary<string, Guid>(StringComparer.Ordinal);
        try
        {
            IndexItems(items);
        }
        catch (Exception ex)
        {
            // Linking to the item is optional; the states stay correct without it.
            _logger.LogDebug(ex, "The library items could not be listed for the requests");
        }

        lock (_cacheLock)
        {
            _cache = (Clock(), snapshot, items);
        }

        return (snapshot, items);
    }

    private static bool IsMine(WatchRequest r, RequestUser user) => r.UserId == user.Id || r.AlsoRequestedBy.Contains(user.Id);

    // Administrators see every item; a regular user only the items Jellyfin shows them (library access, ratings).
    private bool Visible(RequestUser user, Guid? itemId) =>
        user.IsAdmin || (itemId != null && _visibility != null && _visibility.CanSee(user.Id, itemId.Value));

    private static Guid? ItemOf(Dictionary<string, Guid> items, string kind, int tmdbId) =>
        items.TryGetValue(kind + ":" + tmdbId.ToString(CultureInfo.InvariantCulture), out var id) ? id : null;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void IndexItems(Dictionary<string, Guid> items)
    {
        foreach (var item in LibraryItems.Query(_library, new InternalItemsQuery
                 {
                     IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Series },
                     Recursive = true
                 }))
        {
            var tmdb = item.GetProviderId(MetadataProvider.Tmdb);
            if (string.IsNullOrEmpty(tmdb))
            {
                continue;
            }

            var kind = item is MediaBrowser.Controller.Entities.TV.Series ? "series" : "movie";
            items.TryAdd(kind + ":" + tmdb, item.Id);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private Guid? FindSeriesItem(int tmdbId, string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        var tmdb = tmdbId.ToString(CultureInfo.InvariantCulture);
        foreach (var item in LibraryItems.Query(_library, new InternalItemsQuery
                 {
                     IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Series },
                     Recursive = true
                 }))
        {
            var path = string.IsNullOrEmpty(item.Path) ? null : Path.GetFullPath(item.Path).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(path, full, StringComparison.Ordinal) || item.GetProviderId(MetadataProvider.Tmdb) == tmdb)
            {
                return item.Id;
            }
        }

        return null;
    }

    private static bool IsLatin(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Any(char.IsLetter) && text.Where(char.IsLetter).All(c => c <= '\u024F');

    private static string? Truncate(string? text, int max) =>
        text == null ? null : text.Length <= max ? text : text[..max];
}
