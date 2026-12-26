using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public sealed class MovieDiscoveryService(TmdbClient tmdb, ImdbRatings ratings, StrmEngine engine,
    TorrentSearchService search, TorrClientService torr, TorrentLinkResolver links,
    ILibraryManager library, ILogger<MovieDiscoveryService> logger,
    Notifier? notifier = null, AudioUpgradeService? audio = null, TorrentGrabMemory? grabs = null)
{
    private readonly SemaphoreSlim _addLock = new(1, 1);
    private int _lookupWarningLogged;

    public async Task<List<DiscoveryMovieDto>> TrendingAsync(string window, CancellationToken ct)
    {
        var movies = await tmdb.GetTrendingMoviesAsync(window, ct);
        var snapshot = await Task.Run(engine.BuildLibraryIdSnapshot, ct);
        foreach (var movie in movies) movie.InLibraryAs = snapshot.Lookup("movie", movie.TmdbId, null);
        return movies;
    }

    public async Task<DiscoveryMovieDto> DetailsAsync(int id, CancellationToken ct)
    {
        var movie = await tmdb.GetMovieDetailsAsync(id, ct);
        var rating = await ratings.GetAsync(movie.ImdbId, ct);
        movie.ImdbRating = rating?.Score;
        movie.ImdbVotes = rating?.Votes;
        movie.InLibraryAs = (await Task.Run(engine.BuildLibraryIdSnapshot, ct)).Lookup("movie", id, movie.ImdbId);
        movie.ItemId = FindItem(id, movie.ImdbId);
        return movie;
    }

    public async Task<DiscoveryAddResultDto> AddAsync(int id, CancellationToken ct)
    {
        await _addLock.WaitAsync(ct);
        try
        {
            // Repair local journals before reading library state, even when TorrServer is unavailable.
            await RecoverCoreAsync(ct);
            var movie = await tmdb.GetMovieDetailsAsync(id, ct);
            if (engine.BuildLibraryIdSnapshot().Lookup("movie", id, movie.ImdbId) == LibraryIdSnapshot.AsStream)
                return new() { Status = "exists", Reason = "in_library", ItemId = FindItem(id, movie.ImdbId) };
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var categories = config.Categories.Count > 0 ? config.Categories : PluginConfiguration.GetDefaultCategories();
            var movieCategories = categories.Where(c => string.Equals(c.Type, "movie", StringComparison.OrdinalIgnoreCase)).ToList();
            var category = (movie.IsAnimation ? movieCategories.FirstOrDefault(c => c.Name.Equals("Cartoons", StringComparison.OrdinalIgnoreCase) || c.Name.Contains("мульт", StringComparison.OrdinalIgnoreCase)) : null)
                ?? movieCategories.FirstOrDefault(c => c.IsDefault) ?? movieCategories.FirstOrDefault();
            if (category == null) throw new DiscoveryException("category_unavailable");
            // IDs and names come from TMDB, never from the request body. Use the existing Latin folder naming.
            var folderTitle = movie.OriginalTitle ?? movie.Title;
            if (folderTitle.Any(c => c > 127)) folderTitle = await tmdb.GetEnglishTitleAsync("movie", id, ct) ?? folderTitle;
            var knownPlaceholder = engine.FindMoviePlaceholderDirectory(id, movie.ImdbId);
            var placeholder = knownPlaceholder != null
                ? new PlaceholderResult { Status = PlaceholderResult.StatusExists, Reason = PlaceholderResult.ReasonPlaceholderExists, Folder = knownPlaceholder }
                : await engine.CreateMoviePlaceholderAsync(category.Name, folderTitle, movie.Year, movie.ImdbId ?? "", id, ct);
            if (placeholder.Status == PlaceholderResult.StatusError || placeholder.Folder == null)
                throw new DiscoveryException(placeholder.Reason ?? "write_failed");
            if (placeholder.Reason == PlaceholderResult.ReasonFolderHasStream)
                return new() { Status = "exists", Reason = "in_library", ItemId = FindItem(id, movie.ImdbId) };

            var result = new DiscoveryAddResultDto { ItemId = FindItem(id, movie.ImdbId) };
            var releases = new List<TorrentSearchResult>();
            var searchFailed = false;
            // Every release looked at, with its verdict: the "why is it not there" panel shows them.
            var recorder = new PickRecorder();
            var profile = QualityProfile.Current;
            DiscoveryAddResultDto Finish(DiscoveryAddResultDto done)
            {
                (done.Candidates, done.RejectionCounts) = recorder.Build();
                return done;
            }

            using var drops = SearchDropScope.Begin();
            // By id first: indexers that support it return every release of this movie, each carrying the ids the
            // verifier requires. Then by name, for the indexers that only search release names.
            var ids = new MediaSearchIds(false, movie.ImdbId, id);
            var searches = new List<Func<Task<CheckedSearchResult>>> { () => search.SearchCheckedByIdAsync(ids, category.Name, ct) };
            foreach (var query in SearchTitles.BuildQueries(new[] { folderTitle, movie.OriginalTitle, movie.Title }, movie.Year))
                searches.Add(() => search.SearchCheckedAsync(query, category.Name, ct));
            foreach (var run in searches)
            {
                try
                {
                    var found = await run();
                    releases.AddRange(found.Results);
                    searchFailed |= found.HadFailures;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    searchFailed = true;
                    logger.LogWarning("Discovery search failed ({Type})", ex.GetType().Name);
                }
            }
            // No hash dedup before identity checks: one indexer may omit IDs that another supplies.
            // Identity first, then the quality profile: a better picture never makes another title acceptable.
            var verified = new List<(TorrentSearchResult Release, double Score)>();
            foreach (var release in releases)
            {
                var rejection = MovieReleaseVerifier.CheckResult(movie, release, config.AutoPickAllowTitleMatch);
                if (rejection != null)
                {
                    Reject(result, rejection);
                    recorder.Reject(release, rejection, RejectionDetail(movie, release, rejection));
                    continue;
                }

                var verdict = profile.Evaluate(release, episode: false);
                if (!verdict.Accepted)
                {
                    Reject(result, verdict.Rejection!);
                    recorder.Reject(release, verdict.Rejection!, verdict.Detail);
                    continue;
                }

                verified.Add((release, verdict.Score));
                recorder.Accept(release, verdict.Score);
            }

            // What the search dropped as not freeleech: said as such only when it is this movie otherwise.
            foreach (var release in drops.NotFreeleech)
            {
                var probe = new TorrentSearchResult { Title = release.Title, ImdbId = release.ImdbId, TmdbId = release.TmdbId, Seeders = release.Seeders, IsFreeleech = true };
                var rejection = MovieReleaseVerifier.CheckResult(movie, probe, config.AutoPickAllowTitleMatch) ?? "not_freeleech";
                if (rejection == "not_freeleech") Reject(result, rejection);
                if (recorder.Find(release) == null) recorder.Reject(release, rejection, RejectionDetail(movie, release, rejection));
            }

            var candidates = verified.OrderByDescending(c => c.Score).ThenByDescending(c => c.Release.Seeders)
                .ThenBy(c => c.Release.Title, StringComparer.Ordinal).Select(c => c.Release).DistinctBy(r => TorrentGrabMemory.KeyOf(r) ?? r.DownloadUrl).Take(8).ToList();
            var metadataFailed = false;
            List<TorrTorrent>? serverList = null;
            foreach (var release in candidates)
            {
                ct.ThrowIfCancellationRequested();
                // A .torrent downloaded before (the same release, the same size) is judged on what it showed then: a download is a grab.
                if (grabs?.Recall(release) is { } known)
                {
                    serverList ??= await torr.ListTorrentsAsync(ct);
                    if ((serverList?.Any(t => TorrentHash.Equal(t.Hash, known.Hash)) ?? false) ||
                        (engine.BuildStrmIndex().TryGetValue(known.Hash, out var used) && used.Any(File.Exists)))
                    { grabs.Refresh(release); Reject(result, "torrent_already_present"); recorder.Reject(release, "torrent_already_present"); continue; }
                    if (known.RejectionFor(TorrentGrabMemory.SubjectOf(movie.ImdbId, movie.TmdbId)) is { } knownRejection)
                    { Reject(result, knownRejection); recorder.Reject(release, knownRejection, "перевірено раніше"); continue; }
                    if (profile.RequiresLanguage && known.ExternalFileFor(profile.AudioLanguage) is { } knownExternal)
                    { Reject(result, "preferred_audio_external_only"); recorder.Reject(release, "preferred_audio_external_only", ExternalAudio.Detail(knownExternal, profile.AudioLanguage)); continue; }
                    if (known.MainBytes is { } knownBytes && profile.CheckSize(knownBytes, episode: false) is { } knownSize)
                    { Reject(result, knownSize.Rejection!); recorder.Reject(release, knownSize.Rejection!, knownSize.Detail); continue; }
                }

                // A scheduled run downloads a bounded number of .torrent files (a manual add is not bounded).
                if (!GrabBudget.TryTake()) { result.Reason = "grab_limit"; return Finish(result); }
                byte[]? bytes;
                bool fetchFailed;
                try { (bytes, fetchFailed) = await DownloadMetadataAsync(release.DownloadUrl, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { metadataFailed = true; Reject(result, "metadata_unavailable"); recorder.Reject(release, "metadata_unavailable"); continue; }
                // The download failed (not "no torrent in the answer"): the movie is retried as metadata_unavailable.
                if (fetchFailed) { metadataFailed = true; Reject(result, "metadata_unavailable"); recorder.Reject(release, "metadata_unavailable"); continue; }
                var metadata = bytes == null ? null : TorrentMetadata.Read(bytes);
                if (metadata == null) { Reject(result, "metadata_unavailable"); recorder.Reject(release, "metadata_unavailable"); continue; }
                if (!string.IsNullOrWhiteSpace(release.InfoHash) && !TorrentHash.Equal(metadata.Hash, release.InfoHash))
                { grabs?.Remember(release, metadata, "hash_mismatch"); Reject(result, "hash_mismatch"); recorder.Reject(release, "hash_mismatch"); continue; }
                var fileError = MovieReleaseVerifier.CheckFiles(movie, metadata, out var main);
                grabs?.Remember(release, metadata, fileError, main?.Length, subject: TorrentGrabMemory.SubjectOf(movie.ImdbId, movie.TmdbId));
                if (fileError != null) { Reject(result, fileError); recorder.Reject(release, fileError, FileDetail(metadata, fileError)); continue; }
                // The required language only as a separate audio file: a .strm plays the video alone.
                if (profile.RequiresLanguage && ExternalAudio.TrackFile(metadata, profile.AudioLanguage) is { } externalAudio)
                { Reject(result, "preferred_audio_external_only"); recorder.Reject(release, "preferred_audio_external_only", ExternalAudio.Detail(externalAudio, profile.AudioLanguage)); continue; }
                // The name may not say the size of the movie itself: the file does.
                if (profile.CheckSize(main!.Length, episode: false) is { } sizeVerdict)
                { Reject(result, sizeVerdict.Rejection!); recorder.Reject(release, sizeVerdict.Rejection!, sizeVerdict.Detail); continue; }
                var commitReason = await CommitAsync(movie, release, bytes!, metadata, main!, placeholder.Folder, category.Name, ct);
                if (commitReason == "stream")
                {
                    result.Status = "stream";
                    result.Reason = "verified_id_and_files";
                    result.ReleaseTitle = release.Title;
                    result.Seeders = release.Seeders;
                    result.Size = main!.Length;
                    result.ItemId = FindItem(id, movie.ImdbId);
                    recorder.Pick(release);
                    Announce(movie, release, placeholder.Folder);
                    return Finish(result);
                }
                if (commitReason == "in_library") return new() { Status = "exists", Reason = "in_library", ItemId = FindItem(id, movie.ImdbId) };
                Reject(result, commitReason);
                recorder.Reject(release, commitReason);
                if (commitReason is "torrserver_unavailable" or "rollback_pending" or "write_failed") { result.Reason = commitReason; return Finish(result); }
            }
            result.Reason = searchFailed ? "search_failed" : metadataFailed ? "metadata_unavailable" : candidates.Count > 0 ? "no_verified_files" : "no_verified_release";
            return Finish(result);
        }
        finally { grabs?.Flush(); _addLock.Release(); }
    }

    private async Task<string> CommitAsync(DiscoveryMovieDto movie, TorrentSearchResult release, byte[] bytes, TorrentMetadata metadata,
        TorrTorrentFile main, string folder, string category, CancellationToken ct)
    {
        if (!await engine.WithDiscoveryCommitLockAsync(() => Task.FromResult(engine.RecoverDiscoveryFolder(folder)), ct)) return "recovery_pending";
        if (engine.BuildLibraryIdSnapshot().Lookup("movie", movie.TmdbId, movie.ImdbId) == LibraryIdSnapshot.AsStream) return "in_library";
        var current = await torr.ListTorrentsAsync(ct);
        if (current == null) return "torrserver_unavailable";
        if (engine.BuildStrmIndex().TryGetValue(metadata.Hash, out var referenced) && referenced.Any(File.Exists)) return "torrent_already_present";
        // Existing torrents are never taken over, even when an old rejection marker exists.
        if (current.Any(t => TorrentHash.Equal(t.Hash, metadata.Hash)))
            return "torrent_already_present";
        var attempt = engine.BeginDiscoveryAttempt(metadata.Hash);
        var committed = false;
        try
        {
            // The unique temporary server category is an ownership token, not a user library category.
            var torrent = await torr.UploadDiscoveryAsync(bytes, metadata.Hash, attempt, release.Title, movie.PosterUrl, ct);
            if (torrent == null) return "torrserver_unavailable";
            if (!TorrentHash.Equal(torrent.Hash, metadata.Hash)) return "hash_mismatch";
            for (var poll = 0; torrent.GetEffectiveFiles().Count == 0 && poll < 3; poll++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                torrent = await torr.GetTorrentAsync(metadata.Hash, ct) ?? torrent;
            }
            var actual = torrent.GetEffectiveFiles();
            var selected = actual.Where(f => f.Id > 0 && f.Length == main.Length && SamePath(f.Path, main.Path, metadata.Name)).ToList();
            if (!TorrentHash.Equal(torrent.Hash, metadata.Hash) || selected.Count != 1 || actual.Select(f => f.Id).Distinct().Count() != actual.Count) return "file_metadata_mismatch";
            if (actual.Count != metadata.Files.Count || metadata.Files.Any(f => actual.Count(a => a.Length == f.Length && SamePath(a.Path, f.Path, metadata.Name)) != 1)) return "file_metadata_mismatch";
            // The only stream written is the verified movie, with its actual TorrServer file index.
            torrent.FileStats = selected;
            var added = await engine.WithDiscoveryCommitLockAsync(async () =>
            {
                if (!engine.IsCurrentDiscoveryAttempt(metadata.Hash, attempt.Nonce))
                    return new AlternateStreamResultDto { ErrorMessage = "intake_superseded" };
                if (engine.BuildLibraryIdSnapshot().Lookup("movie", movie.TmdbId, movie.ImdbId) == LibraryIdSnapshot.AsStream)
                    return new AlternateStreamResultDto { ErrorMessage = "in_library" };
                return await engine.CommitDiscoveryStreamAsync(folder, torrent, new AddAlternateStreamRequestDto
                {
                    LocalizedTitle = movie.Title, OriginalTitle = movie.OriginalTitle, Year = movie.Year,
                    TmdbId = movie.TmdbId, ImdbId = movie.ImdbId, TorrentTitle = release.Title,
                    Seeders = release.Seeders, Tracker = release.Indexer
                }, ct);
            }, ct);
            if (added.ErrorMessage == "in_library") return "in_library";
            if (added.ErrorMessage == "intake_superseded") return "intake_superseded";
            if (!added.Success) return "write_failed";
            committed = true;
            // A category update cannot turn a completed stream into a failed job. Recovery
            // retries finalization when the server is offline or the request was cancelled.
            using var finalize = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await torr.FinalizeDiscoveryAsync(metadata.Hash, attempt, category, finalize.Token); }
            catch (OperationCanceledException) { logger.LogWarning("Discovery category finalization deferred for {Hash}", metadata.Hash); }
            return "stream";
        }
        finally
        {
            if (!committed)
            {
                // Independent cleanup token: a disconnect must not leave a failed candidate for scheduled sync.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try { await CleanupAttemptAsync(metadata.Hash, attempt, cleanup.Token); }
                catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
                {
                    logger.LogWarning("Discovery cleanup deferred for {Hash}; the pending marker remains for recovery", metadata.Hash);
                }
            }
        }
    }

    internal async Task RecoverAsync(CancellationToken ct)
    {
        await _addLock.WaitAsync(ct);
        try
        {
            await RecoverCoreAsync(ct);
        }
        finally { _addLock.Release(); }
    }

    private async Task RecoverCoreAsync(CancellationToken ct)
    {
        // Disk repair does not depend on network availability. Only pending leases can grant removal rights.
        var pending = new List<(string Hash, DiscoveryMarker Marker)>();
        foreach (var hash in engine.GetDiscoveryPendingHashes())
        {
            var mayClean = await engine.WithDiscoveryCommitLockAsync(() =>
            {
                if (engine.HasCommittedDiscoveryStream(hash))
                {
                    engine.DiscardDiscoveryJournal(hash);
                    return Task.FromResult(false);
                }
                return Task.FromResult(engine.RecoverDiscoveryJournal(hash));
            }, ct);
            if (engine.GetDiscoveryMarker(hash) is { State: "pending" } marker)
            {
                if (engine.GetCommittedDiscoveryCategory(hash) is { } category)
                    await torr.FinalizeDiscoveryAsync(hash, marker, category, ct);
                else if (mayClean) pending.Add((hash, marker));
            }
            else if (engine.HasCommittedDiscoveryStream(hash)) engine.ClearDiscoveryMarker(hash);
        }
        foreach (var (hash, marker) in pending.Take(32)) await CleanupAttemptAsync(hash, marker, ct);
    }

    private async Task CleanupAttemptAsync(string hash, DiscoveryMarker attempt, CancellationToken ct)
    {
        await torr.CleanupDiscoveryAsync(hash, attempt,
            () => engine.BuildStrmIndex().TryGetValue(hash, out var paths) && paths.Any(File.Exists), ct);
    }

    internal static bool SamePath(string actual, string expected, string root)
    {
        actual = actual.Replace('\\', '/');
        expected = expected.Replace('\\', '/');
        if (actual == expected) return true;
        return expected.StartsWith(root + "/", StringComparison.Ordinal) && actual == expected[(root.Length + 1)..];
    }

    // One download per candidate: the resolver keeps the .torrent file it fetched (a second request would count as a
    // second download on a private tracker).
    private async Task<(byte[]? Bytes, bool Failed)> DownloadMetadataAsync(string link, CancellationToken ct)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return (null, false);
        var resolved = await links.ResolveAsync(link, ct);
        return resolved.Success ? (resolved.TorrentFile, resolved.FetchFailed) : (null, false);
    }

    private Guid? FindItem(int tmdbId, string? imdbId)
    {
        try
        {
            return FindItemCore(tmdbId, imdbId);
        }
        catch (Exception ex)
        {
            // Linking to an existing library item is optional; TMDB details and Add remain usable.
            if (Interlocked.Exchange(ref _lookupWarningLogged, 1) == 0)
                logger.LogWarning(ex, "Discovery library item lookup is unavailable");
            return null;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private Guid? FindItemCore(int tmdbId, string? imdbId) => LibraryItems.Query(library, new InternalItemsQuery
    {
        IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie }, Recursive = true
    }).FirstOrDefault(item => item.GetProviderId(MetadataProvider.Tmdb) == tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
        (imdbId != null && item.GetProviderId(MetadataProvider.Imdb) == imdbId))?.Id;

    /// <summary>
    /// After a movie got its release (a placeholder filled, or "Trending now" Add): a release whose name does not name the
    /// preferred audio language is noted for the switch to a version in it, and the user is told.
    /// </summary>
    private void Announce(DiscoveryMovieDto movie, TorrentSearchResult release, string folder)
    {
        try
        {
            var labels = release.Labels ??= ReleaseLabels.Parse(release);
            var profile = QualityProfile.Current;
            if (profile.AudioLanguage.Length > 0 && !profile.HasPreferredAudio(labels) && audio != null)
            {
                audio.NoteAddedWithoutPreferredAudio(Directory.EnumerateFiles(folder, "*.strm")
                    .Where(path => TorrentHash.TryExtractFromStrm(File.ReadAllText(path), out _)).ToList(), release.Title);
            }

            var year = movie.Year is { } y ? $" ({y})" : string.Empty;
            notifier?.Publish(NotificationKind.PlaceholderFilled, $"🎬 Фільм додано: {movie.Title}{year}\n{ReleaseLabels.Summary(labels, profile.AudioLanguage)}\n{release.Title}".Replace("\n\n", "\n"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not note the new movie's streams");
        }
    }

    // A few words for the "why is it not there" panel where the code alone does not tell enough.
    private static string? RejectionDetail(DiscoveryMovieDto movie, TorrentSearchResult release, string code) => code switch
    {
        "id_conflict" => !string.IsNullOrWhiteSpace(release.ImdbId) && !string.Equals(release.ImdbId, movie.ImdbId, StringComparison.OrdinalIgnoreCase)
            ? $"IMDb {release.ImdbId} ≠ {movie.ImdbId}" : $"TMDb {release.TmdbId} ≠ {movie.TmdbId}",
        "title_or_year_mismatch" when movie.Year != null => $"потрібно «{movie.OriginalTitle ?? movie.Title}» ({movie.Year})",
        "no_seeders" => "0 сідів",
        _ => null
    };

    private static string? FileDetail(TorrentMetadata metadata, string code) => code switch
    {
        "ambiguous_files" => $"відеофайлів: {metadata.Files.Count(f => EpisodeMatcher.IsVideoFile(f.Path))}",
        _ => null
    };

    private static void Reject(DiscoveryAddResultDto result, string reason)
    {
        if (result.Rejections.Count < 20 && !result.Rejections.Contains(reason)) result.Rejections.Add(reason);
    }
}

public sealed class DiscoveryException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
