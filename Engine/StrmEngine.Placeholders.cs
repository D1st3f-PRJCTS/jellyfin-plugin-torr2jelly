using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public partial class StrmEngine
{
    // ------------------------------------------------------------------------------------------------------------
    // Movie placeholders: a library item (poster / metadata from its IMDb id) without a real stream yet. The movie's
    // folder gets "{name}.strm" (one line: {streamBase}/t2j-placeholder?imdb={ttid}) and movie.nfo; a real stream added
    // later takes the placeholder's place (AddAlternateStreamAsync, SyncMovieAsync). A placeholder carries no
    // link=hash, so none of the hash-based routines lists, syncs, migrates or deletes it.
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Creates the placeholder files of one movie in <paramref name="categoryName"/> (see
    /// <see cref="CreateMoviePlaceholdersAsync"/>, which this wraps).
    /// </summary>
    public async Task<PlaceholderResult> CreateMoviePlaceholderAsync(
        string categoryName,
        string title,
        int? year,
        string imdbId,
        int? tmdbId,
        CancellationToken ct = default)
    {
        var results = await CreateMoviePlaceholdersAsync(
            new[] { new PlaceholderRequest(categoryName, title, year, imdbId, tmdbId) }, ct);
        return results[0];
    }

    /// <summary>
    /// Creates the placeholder files for each movie, in order, under one hold of the engine lock (and with one scan of
    /// the category folders for existing placeholders). One result per request; a failing request never stops the
    /// others. Idempotent and non-destructive: a movie folder that already holds a .strm or video file, or a
    /// placeholder of the same IMDb id anywhere in the category folders, yields <see cref="PlaceholderResult.StatusExists"/>
    /// and nothing is written; nothing is ever overwritten or deleted. The folder and file names come from the same
    /// templates and sanitising as a real movie stream, so a stream added later lands in the same folder.
    /// </summary>
    public async Task<IReadOnlyList<PlaceholderResult>> CreateMoviePlaceholdersAsync(
        IReadOnlyList<PlaceholderRequest> items,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);

        var results = new List<PlaceholderResult>(items.Count);
        if (items.Count == 0)
        {
            return results;
        }

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var categories = GetEffectiveCategories(config);
            var roots = GetCategoryRoots();
            Dictionary<string, string>? known = null;

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    results.Add(await CreateMoviePlaceholderCoreAsync(
                        item, config, categories, roots, () => known ??= BuildPlaceholderIndex(roots), ct));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to create a movie placeholder");
                    results.Add(new PlaceholderResult { Status = PlaceholderResult.StatusError, Reason = PlaceholderResult.ReasonWriteFailed });
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        return results;
    }

    private static PlaceholderResult PlaceholderError(string reason) =>
        new() { Status = PlaceholderResult.StatusError, Reason = reason };

    /// <summary>A movie placeholder: its folder and the ids its .strm names.</summary>
    public sealed record MoviePlaceholder(string Folder, string? ImdbId, int? TmdbId);

    /// <summary>
    /// Every movie placeholder in the category folders (series placeholders are left out), one per folder. A folder
    /// that already holds a real stream next to its placeholder is left out too: it is no longer waiting.
    /// </summary>
    public IReadOnlyList<MoviePlaceholder> ListMoviePlaceholders()
    {
        var list = new List<MoviePlaceholder>();
        var seen = new HashSet<string>(PathComparer);
        var scanRoots = GetScanRoots(GetCategoryRoots());
        foreach (var strm in Index().AllStrms.Where(s => s.IsPlaceholder).OrderBy(s => s.Path, StringComparer.Ordinal))
        {
            try
            {
                var root = scanRoots.FirstOrDefault(r => IsInsideOrEqual(r, strm.Path));
                if (root == null || strm.PlaceholderQuery!.Contains("kind=tv", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var dir = Path.GetDirectoryName(strm.Path);
                if (string.IsNullOrEmpty(dir) || File.Exists(Path.Combine(dir, "tvshow.nfo")) ||
                    FindSeriesFolderOfPlaceholder(dir, root) != null || !seen.Add(dir))
                {
                    continue;
                }

                if (Directory.EnumerateFiles(dir, "*.strm").Any(other => TryReadStrmHash(other) != null))
                {
                    continue;
                }

                var keys = LibraryIndex.PlaceholderKeys(strm.PlaceholderQuery);
                if (keys.Any(k => k.StartsWith(KeyTmdbSeries, StringComparison.Ordinal) || k.StartsWith(KeyTvdb, StringComparison.Ordinal)))
                {
                    continue;
                }

                var imdb = keys.FirstOrDefault(k => k.StartsWith("tt", StringComparison.OrdinalIgnoreCase));
                int? tmdb = null;
                var tmdbKey = keys.FirstOrDefault(k => k.StartsWith(KeyTmdbMovie, StringComparison.Ordinal));
                if (tmdbKey != null && int.TryParse(tmdbKey.AsSpan(KeyTmdbMovie.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                {
                    tmdb = id;
                }

                if (imdb != null || tmdb != null)
                {
                    list.Add(new MoviePlaceholder(dir, imdb?.ToLowerInvariant(), tmdb));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read the placeholder {File}", strm.Path);
            }
        }

        return list;
    }

    // Maps the ids (see LibraryIndex.PlaceholderKeys) of every placeholder .strm in the given roots to the folder it sits in
    // (first one in path order wins). Read from the library index.
    private Dictionary<string, string> BuildPlaceholderIndex(IReadOnlyList<CategoryRoot> roots)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scanRoots = GetScanRoots(roots);
        foreach (var strm in Index().AllStrms.Where(s => s.IsPlaceholder).OrderBy(s => s.Path, StringComparer.Ordinal))
        {
            var root = scanRoots.FirstOrDefault(r => IsInsideOrEqual(r, strm.Path));
            var dir = Path.GetDirectoryName(strm.Path);
            if (root == null || string.IsNullOrEmpty(dir))
            {
                continue;
            }

            // A series placeholder's episode sits in "Season 01" below the series folder: the series folder is the one
            // that holds the tvshow.nfo.
            var folder = FindSeriesFolderOfPlaceholder(dir, root) ?? dir;
            foreach (var key in LibraryIndex.PlaceholderKeys(strm.PlaceholderQuery))
            {
                index.TryAdd(key, folder);
            }
        }

        return index;
    }

    // For a placeholder episode in <series>/<season>: the series folder (the parent of the season folder when that
    // holds a tvshow.nfo and the season folder lies below the scan root), otherwise null.
    private static string? FindSeriesFolderOfPlaceholder(string strmDir, string scanRoot)
    {
        try
        {
            if (File.Exists(Path.Combine(strmDir, "tvshow.nfo")))
            {
                return strmDir;
            }

            var parent = Path.GetDirectoryName(strmDir);
            if (!string.IsNullOrEmpty(parent) && !PathEquals(parent, scanRoot) && IsInsideOrEqual(scanRoot, parent) &&
                File.Exists(Path.Combine(parent, "tvshow.nfo")))
            {
                return parent;
            }
        }
        catch (Exception)
        {
            // unreadable: treat as a plain folder
        }

        return null;
    }

    // True when the folder (or anything below it) holds a .strm or a video file.
    private static bool HoldsStreamOrVideo(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", StrmTreeEnumeration)
                .Any(f => string.Equals(Path.GetExtension(f), ".strm", StringComparison.OrdinalIgnoreCase) || EpisodeMatcher.IsVideoFile(f));
        }
        catch (Exception)
        {
            // Unreadable: do not write into it.
            return true;
        }
    }

    // Callers hold the engine lock.
    private async Task<PlaceholderResult> CreateMoviePlaceholderCoreAsync(
        PlaceholderRequest? request,
        PluginConfiguration config,
        IReadOnlyList<CategoryMapping> categories,
        IReadOnlyList<CategoryRoot> roots,
        Func<Dictionary<string, string>> getKnownPlaceholders,
        CancellationToken ct)
    {
        var imdb = request?.ImdbId?.Trim() ?? string.Empty;
        var tmdbId = request?.TmdbId is > 0 ? request.TmdbId : null;

        // An IMDb id is optional when a TMDb id is given; one that is given must be well-formed.
        if (request == null || (imdb.Length > 0 ? !PlaceholderRequestImdbRegex.IsMatch(imdb) : !tmdbId.HasValue))
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidImdb);
        }

        // The ids the placeholder is known by: the IMDb id when there is one (as before), otherwise the TMDb id.
        var keyId = imdb.Length > 0 ? imdb : KeyTmdbMovie + tmdbId!.Value.ToString(CultureInfo.InvariantCulture);
        var folderSeed = imdb.Length > 0 ? imdb : tmdbId!.Value.ToString(CultureInfo.InvariantCulture);

        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length == 0 || title.Length > MaxPlaceholderTitleLength)
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidTitle);
        }

        var year = request.Year;
        if (year.HasValue && (year.Value < MinPlaceholderYear || year.Value > MaxPlaceholderYear))
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidYear);
        }

        var category = categories.FirstOrDefault(c => c.Name.Equals(request.Category?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (category == null)
        {
            return PlaceholderError(PlaceholderResult.ReasonUnknownCategory);
        }

        if (!string.Equals(category.Type, "movie", StringComparison.OrdinalIgnoreCase))
        {
            return PlaceholderError(PlaceholderResult.ReasonNotMovieCategory);
        }

        // The category folder must be one of the (safe) managed roots; otherwise nothing is written.
        if (!TryResolveCategoryRoot(category, out var categoryDir) || !roots.Any(r => PathEquals(r.Dir, categoryDir)))
        {
            _logger.LogWarning("Category '{Category}' has no permitted root folder; not creating a placeholder for {Id}", category.Name, keyId);
            return PlaceholderError(PlaceholderResult.ReasonCategoryUnavailable);
        }

        // Same names as a real movie stream of this title / year.
        var rawTitle = TitleCleaner.FormatFolderTitle(title, year);
        var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(title, null);
        if (TitleCleaner.SanitizeFilenameOrEmpty(fileTitle).Length == 0)
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidTitle);
        }

        var tokens = LayoutPlanner.MovieTokens(fileTitle, null, year, rawTitle);
        var folderName = LayoutPlanner.MovieFolderName(config, tokens, rawTitle, fileTitle, year, folderSeed);
        var strmName = LayoutPlanner.SingleMovieStrmName(config, tokens, rawTitle, null, folderName, folderSeed);

        var movieDir = Path.Combine(categoryDir, folderName);
        var canonicalMovieDir = Canonicalize(movieDir);
        if (canonicalMovieDir == null || PathEquals(canonicalMovieDir, categoryDir) || !IsInsideOrEqual(categoryDir, canonicalMovieDir))
        {
            return PlaceholderError(PlaceholderResult.ReasonCategoryUnavailable);
        }

        var folderExisted = Directory.Exists(canonicalMovieDir);
        if (folderExisted && HoldsStreamOrVideo(canonicalMovieDir))
        {
            return new PlaceholderResult { Status = PlaceholderResult.StatusExists, Folder = canonicalMovieDir, Reason = PlaceholderResult.ReasonFolderHasStream };
        }

        var known = getKnownPlaceholders();
        if (known.TryGetValue(keyId, out var knownFolder) && Directory.Exists(knownFolder))
        {
            return new PlaceholderResult { Status = PlaceholderResult.StatusExists, Folder = knownFolder, Reason = PlaceholderResult.ReasonPlaceholderExists };
        }

        if (!_roots.EnsureWritable(new CategoryRoot(category.Name, categoryDir), out _))
        {
            return PlaceholderError(PlaceholderResult.ReasonCategoryUnavailable);
        }

        var strmPath = Path.Combine(canonicalMovieDir, strmName);
        using (var tx = BeginTransaction("movie placeholder " + keyId))
        {
            try
            {
                tx.EnsureDirectory(canonicalMovieDir);

                var idQuery = imdb.Length > 0 ? $"imdb={imdb}" : $"tmdb={tmdbId!.Value.ToString(CultureInfo.InvariantCulture)}";
                var url = $"{_daemonManager.GetStreamBaseUrl()}/{PlaceholderMarker}?{idQuery}\n";
                await tx.WriteTextIfChangedAsync(strmPath, url, ct);

                // Jellyfin fetches poster and metadata from the ids; an NFO that already exists is never replaced.
                await WriteMovieNfoAsync(tx, canonicalMovieDir, folderName, title, null, year, request.TmdbId, imdb.Length > 0 ? imdb : null, createOnly: true, ct);
                Complete(tx, roots);
            }
            catch (Exception ex)
            {
                // Take back what this call added; whatever was there before is left alone.
                tx.Rollback();

                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    throw;
                }

                _logger.LogError(ex, "Failed to write the placeholder for {Id} in {Dir}", keyId, canonicalMovieDir);
                return PlaceholderError(PlaceholderResult.ReasonWriteFailed);
            }
        }

        known[keyId] = canonicalMovieDir;
        _logger.LogInformation("Created a movie placeholder for {Id} in {Dir}", keyId, canonicalMovieDir);
        return new PlaceholderResult { Status = PlaceholderResult.StatusCreated, Folder = canonicalMovieDir };
    }

    // ------------------------------------------------------------------------------------------------------------
    // Series placeholders: a library series (poster / metadata from its ids) without a real stream yet. The series
    // folder gets tvshow.nfo (create-only) and one placeholder episode "Season 01/{episode template for S01E01}.strm"
    // (one line: {streamBase}/t2j-placeholder?imdb=... / ?tmdb=...&kind=tv / ?tvdb=...). Real episodes written into the
    // folder later (AddTorrentToSeriesAsync, SyncShowAsync) take the placeholder's place (RemoveSeriesPlaceholders).
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Creates the placeholder of one series in <paramref name="categoryName"/> (see
    /// <see cref="CreateSeriesPlaceholdersAsync"/>, which this wraps).
    /// </summary>
    public async Task<PlaceholderResult> CreateSeriesPlaceholderAsync(
        string categoryName,
        string title,
        int? year,
        string? imdbId,
        int? tvdbId,
        int? tmdbId,
        CancellationToken ct = default)
    {
        var results = await CreateSeriesPlaceholdersAsync(
            new[] { new SeriesPlaceholderRequest(categoryName, title, year, imdbId, tvdbId, tmdbId) }, ct);
        return results[0];
    }

    /// <summary>
    /// Creates the placeholder files for each series, in order, under one hold of the engine lock. Same rules as
    /// <see cref="CreateMoviePlaceholdersAsync"/>: one result per request, a failing request never stops the others,
    /// idempotent and non-destructive. A series folder that already holds a .strm or video file, or a placeholder or
    /// show NFO with one of the same ids anywhere in the category folders, yields
    /// <see cref="PlaceholderResult.StatusExists"/> and nothing is written. The folder name comes from the same
    /// template and sanitising as a real series, so a real sync lands in the same folder.
    /// </summary>
    public async Task<IReadOnlyList<PlaceholderResult>> CreateSeriesPlaceholdersAsync(
        IReadOnlyList<SeriesPlaceholderRequest> items,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);

        var results = new List<PlaceholderResult>(items.Count);
        if (items.Count == 0)
        {
            return results;
        }

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var categories = GetEffectiveCategories(config);
            var roots = GetCategoryRoots();
            Dictionary<string, string>? known = null;

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    results.Add(await CreateSeriesPlaceholderCoreAsync(
                        item, config, categories, roots, () => known ??= BuildSeriesKnownIndex(roots, categories), ct));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to create a series placeholder");
                    results.Add(new PlaceholderResult { Status = PlaceholderResult.StatusError, Reason = PlaceholderResult.ReasonWriteFailed });
                }
            }
        }
        finally
        {
            _lock.Release();
        }

        return results;
    }

    // Placeholders (by their .strm) plus the ids of every show NFO directly below a show category folder, mapped to
    // the series folder (first one wins).
    private Dictionary<string, string> BuildSeriesKnownIndex(IReadOnlyList<CategoryRoot> roots, IReadOnlyList<CategoryMapping> categories)
    {
        var index = BuildPlaceholderIndex(roots);
        foreach (var category in categories.Where(c => string.Equals(c.Type, "show", StringComparison.OrdinalIgnoreCase)))
        {
            if (!TryResolveCategoryRoot(category, out var categoryDir) || !Directory.Exists(categoryDir))
            {
                continue;
            }

            try
            {
                foreach (var nfo in Directory.EnumerateFiles(categoryDir, "tvshow.nfo", SeriesNfoEnumeration))
                {
                    var dir = Path.GetDirectoryName(nfo);
                    if (string.IsNullOrEmpty(dir))
                    {
                        continue;
                    }

                    foreach (var key in NfoIdKeys(TryReadSmallText(nfo), isSeries: true))
                    {
                        index.TryAdd(key, dir);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not enumerate show NFO files in {Dir}", categoryDir);
            }
        }

        return index;
    }

    // Callers hold the engine lock.
    private async Task<PlaceholderResult> CreateSeriesPlaceholderCoreAsync(
        SeriesPlaceholderRequest? request,
        PluginConfiguration config,
        IReadOnlyList<CategoryMapping> categories,
        IReadOnlyList<CategoryRoot> roots,
        Func<Dictionary<string, string>> getKnownIds,
        CancellationToken ct)
    {
        if (request == null)
        {
            return PlaceholderError(PlaceholderResult.ReasonNoId);
        }

        var imdb = request.ImdbId?.Trim() ?? string.Empty;
        var tmdb = request.TmdbId is > 0 ? request.TmdbId : null;
        var tvdb = request.TvdbId is > 0 ? request.TvdbId : null;
        if (imdb.Length > 0 && !PlaceholderRequestImdbRegex.IsMatch(imdb))
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidImdb);
        }

        if (imdb.Length == 0 && !tmdb.HasValue && !tvdb.HasValue)
        {
            return PlaceholderError(PlaceholderResult.ReasonNoId);
        }

        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length == 0 || title.Length > MaxPlaceholderTitleLength)
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidTitle);
        }

        var year = request.Year;
        if (year.HasValue && (year.Value < MinPlaceholderYear || year.Value > MaxPlaceholderYear))
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidYear);
        }

        var category = categories.FirstOrDefault(c => c.Name.Equals(request.Category?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (category == null)
        {
            return PlaceholderError(PlaceholderResult.ReasonUnknownCategory);
        }

        if (!string.Equals(category.Type, "show", StringComparison.OrdinalIgnoreCase))
        {
            return PlaceholderError(PlaceholderResult.ReasonNotShowCategory);
        }

        // The category folder must be one of the (safe) managed roots; otherwise nothing is written.
        var keys = new List<string>();
        if (imdb.Length > 0) keys.Add(imdb);
        if (tmdb.HasValue) keys.Add(KeyTmdbSeries + tmdb.Value.ToString(CultureInfo.InvariantCulture));
        if (tvdb.HasValue) keys.Add(KeyTvdb + tvdb.Value.ToString(CultureInfo.InvariantCulture));

        if (!TryResolveCategoryRoot(category, out var categoryDir) || !roots.Any(r => PathEquals(r.Dir, categoryDir)))
        {
            _logger.LogWarning("Category '{Category}' has no permitted root folder; not creating a series placeholder for {Id}", category.Name, keys[0]);
            return PlaceholderError(PlaceholderResult.ReasonCategoryUnavailable);
        }

        // Same names as a real series of this title / year.
        var rawTitle = TitleCleaner.FormatFolderTitle(title, year);
        var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(title, null);
        if (TitleCleaner.SanitizeFilenameOrEmpty(fileTitle).Length == 0)
        {
            return PlaceholderError(PlaceholderResult.ReasonInvalidTitle);
        }

        var folderSeed = imdb.Length > 0 ? imdb : (tmdb ?? tvdb)!.Value.ToString(CultureInfo.InvariantCulture);
        var showTokens = LayoutPlanner.ShowTokens(fileTitle, null, year, rawTitle);
        var folderName = LayoutPlanner.ShowFolderName(config, showTokens, rawTitle, fileTitle, year, folderSeed);

        var seriesDir = Path.Combine(categoryDir, folderName);
        var canonicalSeriesDir = Canonicalize(seriesDir);
        if (canonicalSeriesDir == null || PathEquals(canonicalSeriesDir, categoryDir) || !IsInsideOrEqual(categoryDir, canonicalSeriesDir))
        {
            return PlaceholderError(PlaceholderResult.ReasonCategoryUnavailable);
        }

        var folderExisted = Directory.Exists(canonicalSeriesDir);
        if (folderExisted && HoldsStreamOrVideo(canonicalSeriesDir))
        {
            return new PlaceholderResult { Status = PlaceholderResult.StatusExists, Folder = canonicalSeriesDir, Reason = PlaceholderResult.ReasonFolderHasStream };
        }

        var known = getKnownIds();
        foreach (var key in keys)
        {
            if (known.TryGetValue(key, out var knownFolder) && Directory.Exists(knownFolder))
            {
                return new PlaceholderResult { Status = PlaceholderResult.StatusExists, Folder = knownFolder, Reason = PlaceholderResult.ReasonPlaceholderExists };
            }
        }

        // The placeholder episode: S01E01, named by the same templates as a real episode.
        var (seasonFolderName, strmName) = LayoutPlanner.PlaceholderEpisode(config, showTokens, folderSeed);
        var seasonDir = Path.Combine(canonicalSeriesDir, seasonFolderName);
        var strmPath = Path.Combine(seasonDir, strmName);
        var canonicalStrm = Canonicalize(strmPath);
        if (canonicalStrm == null || !IsInsideOrEqual(canonicalSeriesDir, canonicalStrm))
        {
            return PlaceholderError(PlaceholderResult.ReasonCategoryUnavailable);
        }

        if (!_roots.EnsureWritable(new CategoryRoot(category.Name, categoryDir), out _))
        {
            return PlaceholderError(PlaceholderResult.ReasonCategoryUnavailable);
        }

        // A failure takes back exactly what this call created and nothing else.
        using (var tx = BeginTransaction("series placeholder " + keys[0]))
        {
            try
            {
                tx.EnsureDirectory(seasonDir);
                var idQuery = BuildSeriesPlaceholderQuery(imdb, tmdb, tvdb);
                await tx.WriteTextIfChangedAsync(strmPath, $"{_daemonManager.GetStreamBaseUrl()}/{PlaceholderMarker}?{idQuery}\n", ct);

                // Jellyfin fetches poster and metadata from the ids; an NFO that already exists is never replaced.
                await WriteShowNfoAsync(tx, canonicalSeriesDir, title, null, year, tmdb, imdb.Length > 0 ? imdb : null, ct, tvdb, createOnly: true);
                Complete(tx, roots);
            }
            catch (Exception ex)
            {
                tx.Rollback();

                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    throw;
                }

                _logger.LogError(ex, "Failed to write the series placeholder for {Id} in {Dir}", keys[0], canonicalSeriesDir);
                return PlaceholderError(PlaceholderResult.ReasonWriteFailed);
            }
        }

        foreach (var key in keys)
        {
            known[key] = canonicalSeriesDir;
        }

        _logger.LogInformation("Created a series placeholder for {Id} in {Dir}", keys[0], canonicalSeriesDir);
        return new PlaceholderResult { Status = PlaceholderResult.StatusCreated, Folder = canonicalSeriesDir };
    }

    // "imdb=tt1&tmdb=2&tvdb=3&kind=tv": every id that is known; "kind=tv" only where a TMDb id needs it.
    private static string BuildSeriesPlaceholderQuery(string imdb, int? tmdb, int? tvdb)
    {
        var parts = new List<string>();
        if (imdb.Length > 0) parts.Add("imdb=" + imdb);
        if (tmdb.HasValue) parts.Add("tmdb=" + tmdb.Value.ToString(CultureInfo.InvariantCulture));
        if (tvdb.HasValue) parts.Add("tvdb=" + tvdb.Value.ToString(CultureInfo.InvariantCulture));
        if (tmdb.HasValue) parts.Add("kind=tv");
        return string.Join('&', parts);
    }

    // Enumeration used by every delete below: reparse points (symlinks, junctions) are never entered or followed.
    private static readonly EnumerationOptions SafeTreeEnumeration = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    // show NFOs directly below a category folder or one level deeper (<category>/<series>/tvshow.nfo)
    private static readonly EnumerationOptions SeriesNfoEnumeration = new()
    {
        RecurseSubdirectories = true,
        MaxRecursionDepth = 2,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    /// <summary>
    /// Once real episodes of the series exist in <paramref name="seriesDir"/>, removes the series placeholder: the
    /// .strm files there that carry the placeholder marker and no torrent hash, nothing else (no NFO, no poster, no
    /// real stream). Does nothing unless at least one real (hash-bearing) .strm is present. Then prunes season folders
    /// that this left empty, only when they lie strictly inside the series folder. The series folder must lie
    /// strictly inside <paramref name="rootDir"/> (a managed root), reparse points are never entered, and the engine
    /// lock is held by the caller. Returns true when a file was deleted.
    /// </summary>
    private bool RemoveSeriesPlaceholders(string seriesDir, string rootDir, FileTransaction tx)
    {
        var dir = Canonicalize(seriesDir);
        var root = Canonicalize(rootDir);
        if (dir == null || root == null || PathEquals(dir, root) || !IsInsideOrEqual(root, dir) || !Directory.Exists(dir))
        {
            return false;
        }

        var placeholders = new List<string>();
        var hasRealEpisode = false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.strm", SafeTreeEnumeration))
            {
                var canonical = Canonicalize(file);
                if (canonical == null || !IsInsideOrEqual(dir, canonical))
                {
                    continue;
                }

                var text = TryReadStrmText(file);
                if (IsPlaceholderText(text))
                {
                    placeholders.Add(canonical);
                }
                else if (TorrentHash.TryExtractFromStrm(text, out _))
                {
                    hasRealEpisode = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not look for series placeholders in {Dir}", dir);
            return false;
        }

        if (!hasRealEpisode || placeholders.Count == 0)
        {
            return false;
        }

        var deleted = false;
        var parents = new HashSet<string>(PathComparer);
        foreach (var file in placeholders)
        {
            if (tx.DeleteFile(file))
            {
                deleted = true;
                _logger.LogInformation("Removed series placeholder {File}: real episodes took its place", file);
                var parent = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(parent))
                {
                    parents.Add(parent);
                }
            }
        }

        // Emptied folders only (a sidecar or anything else keeps its folder), deepest first, never the series folder.
        foreach (var parent in parents.OrderByDescending(p => p.Length))
        {
            if (!PathEquals(parent, dir) && IsInsideOrEqual(dir, parent))
            {
                tx.DeleteEmptyDirectory(parent);
            }
        }

        return deleted;
    }

}
