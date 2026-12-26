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
    // Series torrents: a release (e.g. a new season pack) whose episodes are written into the folder of an
    // EXISTING series, laid out by season, next to the seasons that are already there.
    // ------------------------------------------------------------------------------------------------------------

    private sealed class SeriesMaterialization
    {
        /// <summary>TorrServer has not loaded the file list yet: nothing was written.</summary>
        public bool Pending { get; set; }

        /// <summary>The torrent has files, but none of them is a video: nothing was written.</summary>
        public bool NoVideoFiles { get; set; }

        /// <summary>The torrent's season map does not fit its files (see LayoutPlanner.TryNormalizeSeasonMap): nothing was written.</summary>
        public string? SeasonMapError { get; set; }

        /// <summary>A .strm was created or changed, or an obsolete one removed.</summary>
        public bool Changed { get; set; }

        public int VideoFiles { get; set; }

        /// <summary>Every .strm of the torrent in place in the series folder after the run.</summary>
        public List<string> Written { get; } = new();
    }

    /// <summary>
    /// Checks that <paramref name="path"/> can hold a series torrent: an existing directory strictly inside a category
    /// root or Jellyfin library root. A root itself (or a directory that contains one) is refused: such a folder is
    /// not a series folder of its own, and it is never written to or pruned.
    /// </summary>
    private bool TryValidateSeriesDirectory(string? path, IReadOnlyList<CategoryRoot> managedRoots, out string dir, out string? error)
    {
        dir = string.Empty;
        error = null;

        var canonical = string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ? null : Canonicalize(path);
        if (canonical == null || !Directory.Exists(canonical))
        {
            error = "The series folder does not exist.";
            return false;
        }

        if (IsCategoryOrLibraryRoot(canonical, managedRoots) || managedRoots.Any(r => IsInsideOrEqual(canonical, r.Dir)))
        {
            error = "The series folder is a category or library root, not a folder of a series.";
            return false;
        }

        if (FindContainingRoot(managedRoots, canonical) == null)
        {
            error = "The series folder is outside the configured category folders and Jellyfin libraries.";
            return false;
        }

        dir = canonical;
        return true;
    }

    /// <summary>
    /// True when <paramref name="path"/> is a folder a torrent may be added to as a series torrent (see
    /// <see cref="AddTorrentToSeriesAsync"/>). <paramref name="error"/> says why not.
    /// </summary>
    public bool IsValidSeriesDirectory(string? path, out string? error)
    {
        return TryValidateSeriesDirectory(path, GetManagedRoots(), out _, out error);
    }

    /// <summary>
    /// Writes the episodes of <paramref name="torrent"/> into the existing series folder <paramref name="seriesDir"/>
    /// and records the torrent as a series release, so that later syncs keep them there instead of creating a
    /// standalone folder. The episodes get exactly the parsing and naming of a normal show sync (season and episode
    /// numbers, season folder / episode file templates, collision and foreign-file rules, write-if-changed), with the
    /// series folder fixed to <paramref name="seriesDir"/> and the title taken from that folder's name.
    /// <c>tvshow.nfo</c> and posters of the series are never written or replaced, and other torrents' files are never
    /// touched. While TorrServer has not loaded the file list yet the torrent is only recorded
    /// (<see cref="SeriesTorrentResultDto.Pending"/>): the next sync writes the episodes.
    /// A failure (or a cancellation) is reported through <see cref="SeriesTorrentResultDto.Failure"/> and takes back
    /// everything the run changed, files overwritten in place included.
    /// </summary>
    public async Task<SeriesTorrentResultDto> AddTorrentToSeriesAsync(
        string seriesDir,
        TorrTorrent torrent,
        CancellationToken ct = default,
        string? addedBy = null,
        IReadOnlyDictionary<int, int>? seasonMap = null)
    {
        ArgumentNullException.ThrowIfNull(torrent);

        var hash = TorrentHash.Normalize(torrent.Hash ?? string.Empty);
        var result = new SeriesTorrentResultDto { TorrentHash = hash };

        if (!TorrentHash.IsValid(hash))
        {
            _logger.LogWarning("Refusing to add a series torrent with an invalid hash: '{Hash}'", Truncate(torrent.Hash, 64));
            result.Failure = SeriesTorrentFailure.InvalidHash;
            result.Message = "invalid torrent hash";
            return result;
        }

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            if (!RecoverDiscoveryJournal(hash))
            {
                result.Message = "discovery recovery pending";
                return result;
            }
            _discoveryMarkers.ClearForManual(hash);
            EnsureAdopted();
            using var tx = BeginTransaction("add to series " + hash);
            var before = _manifest.TryGet(hash, out var saved) ? saved : null;
            result = await AddTorrentToSeriesCoreAsync(seriesDir, torrent, hash, result, tx, before, addedBy, seasonMap, ct);
            FinishSeriesTransaction(tx, result, hash, before, Array.Empty<(string, ManifestEntry?)>());
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// <see cref="AddTorrentToSeriesAsync"/> for a torrent that takes the place of others already in the series folder
    /// (a season pack the tracker re-released with more episodes). The episodes of the <paramref name="superseded"/>
    /// torrents are overwritten in place under their existing file names, what is left of those torrents in the folder
    /// is removed, and their placement is forgotten. The torrents themselves stay in TorrServer: the caller removes them
    /// once nothing else uses them. Refused while the new torrent's file list is not loaded, because a later sync would
    /// then write the episodes next to the old ones instead of over them. All of it is one transaction: a failure or a
    /// cancellation halfway puts every overwritten episode back as it was (audit F5).
    /// </summary>
    public async Task<SeriesTorrentResultDto> ReplaceSeriesTorrentsAsync(
        string seriesDir,
        TorrTorrent torrent,
        IReadOnlyCollection<string> superseded,
        CancellationToken ct = default,
        string? addedBy = null,
        IReadOnlyDictionary<int, int>? seasonMap = null)
    {
        ArgumentNullException.ThrowIfNull(torrent);
        ArgumentNullException.ThrowIfNull(superseded);

        var hash = TorrentHash.Normalize(torrent.Hash ?? string.Empty);
        var result = new SeriesTorrentResultDto { TorrentHash = hash };
        if (!TorrentHash.IsValid(hash))
        {
            result.Failure = SeriesTorrentFailure.InvalidHash;
            result.Message = "invalid torrent hash";
            return result;
        }

        var old = superseded.Select(TorrentHash.Normalize).Where(h => TorrentHash.IsValid(h) && !TorrentHash.Equal(h, hash)).Distinct().ToList();
        if (torrent.GetEffectiveFiles().Count == 0)
        {
            result.Pending = true;
            result.Message = "TorrServer has not loaded the torrent's file list yet.";
            return result;
        }

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            if (!RecoverDiscoveryJournal(hash))
            {
                result.Message = "discovery recovery pending";
                return result;
            }

            _discoveryMarkers.ClearForManual(hash);
            EnsureAdopted();
            using var tx = BeginTransaction("replace in series " + hash);
            var before = _manifest.TryGet(hash, out var saved) ? saved : null;
            var oldBefore = old.Select(h => (h, _manifest.TryGet(h, out var e) ? e : (ManifestEntry?)null)).ToList();

            // A new copy of the same release numbers its seasons as the copy it replaces: without a map of its own it takes
            // theirs (when they agree on one).
            if (LayoutPlanner.NormalizeSeasonMap(seasonMap) == null && before?.SeasonMap == null)
            {
                var dirOfSeries = Canonicalize(seriesDir) ?? seriesDir;
                var maps = oldBefore.Select(x => x.Item2).Where(e => e?.SeasonMap is { Count: > 0 } && PathEquals(Canonicalize(e.Dir) ?? e.Dir, dirOfSeries))
                    .Select(e => e!.SeasonMap!).ToList();

                // Only a copy numbered like the one it replaces: one already numbered by the series ("S02" for season 2)
                // would be shifted twice.
                var raw = LayoutPlanner.EpisodesOf(torrent.GetEffectiveFiles().Where(f => EpisodeMatcher.IsVideoFile(f.Path)).Select(f => f.Path))
                    .Select(e => e.Season).Where(s => s > 0).ToHashSet();
                if (maps.Count > 0 && maps.All(m => m.Count == maps[0].Count && !m.Except(maps[0]).Any()) && raw.Count > 0 && raw.All(maps[0].ContainsKey))
                {
                    seasonMap = maps[0];
                }
                else if (maps.Count > 0)
                {
                    _logger.LogInformation("Torrent {Hash} keeps the season numbers of its own files: it is not numbered like the torrents it replaces", hash);
                }
            }

            _superseded = old;
            try
            {
                result = await AddTorrentToSeriesCoreAsync(seriesDir, torrent, hash, result, tx, before, addedBy, seasonMap, ct);
                if (result.Success && !result.Pending)
                {
                    var managedRoots = GetManagedRoots();
                    var dir = Canonicalize(seriesDir) ?? seriesDir;
                    foreach (var oldHash in old)
                    {
                        DeleteObsoleteStrmInDirectory(dir, oldHash, Array.Empty<string>(), managedRoots, tx, ct);
                        if (_manifest.TryGet(oldHash, out var entry) && PathEquals(Canonicalize(entry.Dir) ?? entry.Dir, dir))
                        {
                            _manifest.Remove(oldHash);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                tx.Rollback();
                RestoreEntry(hash, before);
                foreach (var (h, e) in oldBefore)
                {
                    RestoreEntry(h, e);
                }

                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to replace the series torrents of {Dir} with {Hash}", seriesDir, hash);
                result = new SeriesTorrentResultDto
                {
                    TorrentHash = hash,
                    Failure = SeriesTorrentFailure.WriteFailed,
                    Message = "Failed to write the STRM files; see the Jellyfin log for details."
                };
            }

            FinishSeriesTransaction(tx, result, hash, before, oldBefore);
            return result;
        }
        finally
        {
            _superseded = null;
            _lock.Release();
        }
    }

    // Seals a series transaction when the add succeeded (or is pending), otherwise takes everything back.
    private void FinishSeriesTransaction(FileTransaction tx, SeriesTorrentResultDto result, string hash, ManifestEntry? before, IReadOnlyList<(string Hash, ManifestEntry? Entry)> others)
    {
        if (result.Success)
        {
            Complete(tx, GetManagedRoots());
            return;
        }

        tx.Rollback();
        RestoreEntry(hash, before);
        foreach (var (other, entry) in others)
        {
            RestoreEntry(other, entry);
        }
    }

    /// <summary>One episode .strm of a series folder: which torrent it plays (null for a placeholder or a foreign file).</summary>
    public sealed record SeriesEpisodeFile(string Path, int Season, int Episode, int LastEpisode, string? Hash, bool IsPlaceholder);

    /// <summary>
    /// The episode .strm files below <paramref name="seriesDir"/>, with the season and episode read from the file name
    /// the way a sync writes them, as the folder is now. Read-only; a missing folder gives an empty list. The files the
    /// library index knows are not read again: only when the folder holds other .strm files than the index says (files
    /// deleted, added or moved by hand since the last full sync) is it read from disk.
    /// </summary>
    public IReadOnlyList<SeriesEpisodeFile> ListSeriesEpisodes(string seriesDir)
    {
        var list = new List<SeriesEpisodeFile>();
        var dir = string.IsNullOrWhiteSpace(seriesDir) ? null : Canonicalize(seriesDir);
        if (dir == null || !Directory.Exists(dir))
        {
            return list;
        }

        var onDisk = Directory.EnumerateFiles(dir, "*.strm", StrmTreeEnumeration).ToHashSet(PathComparer);
        var snapshot = Index();
        IEnumerable<(string Path, string? Hash, bool Placeholder)> files;
        var indexed = snapshot.ScanRoots.Any(root => IsInsideOrEqual(root, dir)) ? snapshot.StrmsBelow(dir).ToList() : null;
        if (indexed is { Count: > 0 } && indexed.Count == onDisk.Count && indexed.All(s => onDisk.Contains(s.Path)))
        {
            files = indexed.Select(s => (s.Path, s.Hash, s.IsPlaceholder));
        }
        else
        {
            // Outside the indexed roots, or changed by hand since the index was read: read it from disk.
            files = onDisk
                .Select(f => LibraryIndex.ParseStrm(f, TryReadStrmText(f)))
                .Select(s => (s.Path, s.Hash, s.IsPlaceholder));
        }

        foreach (var (file, hash, placeholder) in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var info = EpisodeMatcher.ParseEpisodeInfo(System.IO.Path.GetRelativePath(dir, file).Replace('\\', '/'), 0);
            var lastEpisode = info.EndEpisodeNumber is { } end && end > info.EpisodeNumber ? end : info.EpisodeNumber;
            list.Add(new SeriesEpisodeFile(file, info.SeasonNumber, info.EpisodeNumber, lastEpisode, placeholder ? null : hash, placeholder));
        }

        return list;
    }

    // Callers hold the engine lock, pass a valid, normalised hash and seal or take back the transaction afterwards.
    private async Task<SeriesTorrentResultDto> AddTorrentToSeriesCoreAsync(
        string seriesDir,
        TorrTorrent torrent,
        string hash,
        SeriesTorrentResultDto result,
        FileTransaction tx,
        ManifestEntry? existing,
        string? addedBy,
        IReadOnlyDictionary<int, int>? seasonMap,
        CancellationToken ct)
    {
        try
        {
            var categoryRoots = GetCategoryRoots();
            var managedRoots = GetManagedRoots(categoryRoots);

            if (!TryValidateSeriesDirectory(seriesDir, managedRoots, out var dir, out var targetError))
            {
                result.Failure = SeriesTorrentFailure.InvalidTarget;
                result.Message = targetError;
                return result;
            }

            // A torrent lives in exactly one place. A registration whose folder is gone is stale and simply replaced.
            var registeredHere = false;
            if (existing != null && (existing.IsAlternate || existing.IsSeries) && Directory.Exists(existing.Dir))
            {
                var existingDir = Canonicalize(existing.Dir) ?? existing.Dir;
                if (!existing.IsSeries || !PathEquals(existingDir, dir))
                {
                    _logger.LogWarning(
                        "Not adding torrent {Hash} to series folder {Dir}: it is already registered ({Kind}) for {Existing}",
                        hash, dir, existing.Kind, existing.Dir);
                    result.Failure = SeriesTorrentFailure.Conflict;
                    result.Message = existing.IsSeries
                        ? "This torrent is already added to another series."
                        : "This torrent is already added as an alternate version of another item.";
                    return result;
                }

                registeredHere = true;
            }

            if (!registeredHere)
            {
                // Same torrent already in the library as an item of its own: adding it here too would show every
                // episode twice. The user removes it first.
                var snapshot = Index(managedRoots);
                if (snapshot.FilesOf(hash).Any(f => File.Exists(f.Path) && !IsInsideOrEqual(dir, Canonicalize(f.Path) ?? f.Path)))
                {
                    _logger.LogWarning("Not adding torrent {Hash} to series folder {Dir}: it already has .strm files elsewhere in the library", hash, dir);
                    result.Failure = SeriesTorrentFailure.Conflict;
                    result.Message = "This torrent is already in the library as a separate item. Remove it first, then add it to the series.";
                    return result;
                }
            }

            var files = torrent.GetEffectiveFiles();
            if (files.Count > 0 && !files.Any(f => EpisodeMatcher.IsVideoFile(f.Path)))
            {
                result.Failure = SeriesTorrentFailure.NoVideoFiles;
                result.Message = "The torrent contains no video files.";
                return result;
            }

            // A map is checked against the torrent's own seasons now if the file list is known, otherwise once it is.
            var rawSeasons = files.Count == 0 ? null : LayoutPlanner.EpisodesOf(files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).Select(f => f.Path)).Select(e => e.Season);
            if (!LayoutPlanner.TryNormalizeSeasonMap(seasonMap, rawSeasons, out var map, out var mapError))
            {
                _logger.LogWarning("Not adding torrent {Hash} to series folder {Dir} with its season map: {Reason}", hash, dir, mapError);
                result.Failure = SeriesTorrentFailure.InvalidSeasonMap;
                result.Message = mapError;
                return result;
            }

            var entry = registeredHere ? existing! : new ManifestEntry
            {
                Kind = ManifestEntry.KindSeries,
                Dir = dir,
                Category = GetCategoryNameForPath(dir, categoryRoots),
                Title = torrent.Title,
                AddedBy = existing?.AddedBy ?? addedBy ?? AddedByUser,
                AddedUtc = existing?.AddedUtc ?? DateTime.UtcNow
            };

            // Recorded with the registration, so that a release whose file list is not loaded yet is written by its map too.
            if (map != null)
            {
                entry.SeasonMap = map;
            }
            else if (!registeredHere && existing?.SeasonMap != null)
            {
                entry.SeasonMap = existing.SeasonMap;
            }

            _manifest.Set(hash, entry);

            var outcome = await MaterializeSeriesAsync(dir, hash, torrent, entry, managedRoots, tx, ct);
            if (outcome.Pending)
            {
                _logger.LogInformation("Torrent {Hash} is registered for series folder {Dir}; its file list is not ready yet", hash, dir);
                result.Success = true;
                result.Pending = true;
                result.Message = "TorrServer has not loaded the torrent's file list yet; the episodes will appear after the next sync.";
                return result;
            }

            if (outcome.NoVideoFiles)
            {
                result.Failure = SeriesTorrentFailure.NoVideoFiles;
                result.Message = "The torrent contains no video files.";
                return result;
            }

            if (outcome.SeasonMapError != null)
            {
                result.Failure = SeriesTorrentFailure.InvalidSeasonMap;
                result.Message = outcome.SeasonMapError;
                return result;
            }

            result.Success = true;
            result.EpisodesWritten = outcome.Written.Count;
            _logger.LogInformation("Added {Count} episode(s) of torrent {Hash} to series folder {Dir}", outcome.Written.Count, hash, dir);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add torrent {Hash} to series folder {Dir}", hash, seriesDir);
            result.Success = false;
            result.Pending = false;
            result.EpisodesWritten = 0;
            result.Failure = SeriesTorrentFailure.WriteFailed;
            result.Message = "Failed to write the STRM files; see the Jellyfin log for details.";
            return result;
        }
    }

    // Re-materialises a registered series torrent during a sync. Returns false when its folder can no longer be used,
    // so that the caller places it like a new torrent. A torrent whose file list is not ready yet comes back as
    // "metadata not ready" (counted as waiting, not as failed).
    private async Task<bool> TrySyncRegisteredSeriesAsync(
        TorrTorrent torrent,
        string hash,
        ManifestEntry entry,
        IReadOnlyList<CategoryRoot> categoryRoots,
        StrmSyncResult result,
        FileTransaction tx,
        CancellationToken ct)
    {
        var managedRoots = GetManagedRoots(categoryRoots);
        if (!TryValidateSeriesDirectory(entry.Dir, managedRoots, out var dir, out var reason))
        {
            // Never placed anew as an item of its own: the release belongs to that series.
            WarnRootOnce(
                $"series|{hash}|{entry.Dir}",
                "The series folder '{Dir}' of torrent {Hash} can no longer be used ({Reason}); nothing is written for it",
                entry.Dir, hash, reason ?? string.Empty);
            result.ErrorMessage = reason ?? "The series folder can no longer be used.";
            return false;
        }

        var root = FindContainingRoot(managedRoots, dir);
        if (root != null && !_roots.IsAvailable(root.Dir, out var unavailable))
        {
            result.FolderPath = dir;
            result.ErrorMessage = $"The folder '{root.Dir}' is unavailable: {unavailable}";
            return true;
        }

        var outcome = await MaterializeSeriesAsync(dir, hash, torrent, entry, managedRoots, tx, ct);

        result.FolderPath = dir;
        result.Category = GetCategoryNameForPath(dir, categoryRoots) ?? string.Empty;
        result.VideoFilesCount = outcome.VideoFiles;
        result.CreatedStrmFiles.AddRange(outcome.Written);

        if (outcome.Pending)
        {
            _logger.LogDebug("Metadata of series torrent {Hash} is not ready; nothing written to {Dir}", hash, dir);
            result.ErrorMessage = MetadataNotReadyMessage;
            return true;
        }

        if (outcome.SeasonMapError != null)
        {
            result.ErrorMessage = "The season map of this release does not fit its files: " + outcome.SeasonMapError;
            return true;
        }

        result.Success = true;
        _logger.LogDebug("Series torrent {Hash} is up to date in {Dir} ({Count} episode(s))", hash, dir, outcome.Written.Count);
        return true;
    }

    // Writes the episodes of a series torrent into the (validated, canonical) series folder: recorded episodes stay
    // where they are, new ones are named from the folder's title. Nothing is written while the file list is missing.
    // tvshow.nfo and posters are never touched.
    private async Task<SeriesMaterialization> MaterializeSeriesAsync(
        string seriesDir,
        string hash,
        TorrTorrent torrent,
        ManifestEntry entry,
        IReadOnlyList<CategoryRoot> managedRoots,
        FileTransaction tx,
        CancellationToken ct)
    {
        var outcome = new SeriesMaterialization();

        var files = torrent.GetEffectiveFiles();
        if (files.Count == 0)
        {
            outcome.Pending = true;
            return outcome;
        }

        var videoFiles = files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).ToList();
        outcome.VideoFiles = videoFiles.Count;
        if (videoFiles.Count == 0)
        {
            outcome.NoVideoFiles = true;
            return outcome;
        }

        // A map recorded before the file list was known is checked against it now: nothing is named by a map that would
        // give two episodes the same name.
        if (!LayoutPlanner.TryNormalizeSeasonMap(entry.SeasonMap, LayoutPlanner.EpisodesOf(videoFiles.Select(f => f.Path)).Select(e => e.Season), out _, out var mapError))
        {
            _logger.LogWarning("The season map of torrent {Hash} does not fit its files ({Reason}); nothing is written for it in {Dir}", hash, mapError, seriesDir);
            outcome.SeasonMapError = mapError;
            return outcome;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var streamBase = _daemonManager.GetStreamBaseUrl();
        var hadChanges = tx.HasChanges;
        var written = await KeepFilesInPlaceAsync(entry, hash, videoFiles, Index(managedRoots), streamBase, tx, ct, allFiles: files, plan: () =>
        {
            var warnings = new List<string>();
            var plan = LayoutPlanner.PlanShowEpisodes(config, seriesDir, LayoutPlanner.SeriesFolderTokens(seriesDir), videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash), warnings, entry.SeasonMap);
            foreach (var warning in warnings)
            {
                _logger.LogWarning("{Warning}", warning);
            }

            return FitIntoSeriesFolder(seriesDir, hash, plan);
        });

        outcome.Written.AddRange(written);
        _manifest.Set(hash, entry);
        outcome.Changed = tx.HasChanges && !hadChanges;

        // Real episodes took the place of a series placeholder in this folder (if there is one).
        if (outcome.Changed)
        {
            var containingRoot = FindContainingRoot(managedRoots, seriesDir);
            if (containingRoot != null)
            {
                RemoveSeriesPlaceholders(seriesDir, containingRoot.Dir, tx);
            }
        }

        return outcome;
    }

    /// <summary>
    /// Fits planned episodes into what the series folder already has (review): an episode of a torrent this one
    /// replaces takes over that episode's file (same item, same watched state), and a new episode of a season that
    /// already has a folder goes into that folder ("Season 2"), not into a second one named by the template ("Season 02").
    /// </summary>
    private List<PlannedStrm> FitIntoSeriesFolder(string seriesDir, string hash, List<PlannedStrm> plan)
    {
        var existing = ListSeriesEpisodes(seriesDir).Where(f => f.Hash != null && !TorrentHash.Equal(f.Hash, hash)).ToList();
        var superseded = _superseded ?? Array.Empty<string>();
        var replaced = existing
            .Where(f => superseded.Any(old => TorrentHash.Equal(old, f.Hash)))
            .GroupBy(f => (f.Season, f.Episode))
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Path, StringComparer.Ordinal).First().Path);
        var seasonFolders = existing
            .Select(f => (f.Season, Dir: Path.GetDirectoryName(f.Path)!))
            .Where(x => !PathEquals(x.Dir, seriesDir))
            .GroupBy(x => x.Season)
            .ToDictionary(g => g.Key, g => g.GroupBy(x => x.Dir, PathComparer).OrderByDescending(d => d.Count()).First().Key);

        var fitted = new List<PlannedStrm>(plan.Count);
        var taken = new HashSet<string>(PathComparer);
        foreach (var p in plan)
        {
            var path = p.Path;
            if (p.Season >= 0 && replaced.TryGetValue((p.Season, p.Episode), out var old) && taken.Add(old))
            {
                path = old;
            }
            else if (p.Season >= 0 && seasonFolders.TryGetValue(p.Season, out var folder) &&
                     !PathEquals(Path.GetDirectoryName(p.Path)!, folder) && PathEquals(Path.GetDirectoryName(Path.GetDirectoryName(p.Path)!)!, seriesDir))
            {
                var candidate = Path.Combine(folder, Path.GetFileName(p.Path));
                path = taken.Add(candidate) && !IsTakenByAnotherTorrent(candidate, hash) ? candidate : p.Path;
            }

            fitted.Add(p with { Path = path });
        }

        return fitted;
    }

    // Deletes the .strm files (with sidecar .nfo) of <hash> below <dir> that are not in <activePaths>. Files of other
    // torrents, and anything outside <dir>, are never touched.
    private int DeleteObsoleteStrmInDirectory(
        string dir,
        string hash,
        IReadOnlyCollection<string> activePaths,
        IReadOnlyList<CategoryRoot> roots,
        FileTransaction tx,
        CancellationToken ct)
    {
        var active = new HashSet<string>(activePaths.Select(p => Canonicalize(p) ?? p), PathComparer);
        var deleted = 0;
        var affectedDirs = new HashSet<string>(PathComparer);

        foreach (var file in Directory.EnumerateFiles(dir, "*.strm", StrmTreeEnumeration).ToList())
        {
            ct.ThrowIfCancellationRequested();

            var canonical = Canonicalize(file) ?? file;
            if (active.Contains(canonical) || !IsInsideOrEqual(dir, canonical) || !FileOwnedBy(file, hash))
            {
                continue;
            }

            _logger.LogInformation("Deleting obsolete .strm of series torrent {Hash}: {File}", hash, file);
            if (DeleteStrmWithSidecar(file, tx))
            {
                deleted++;
                var parentDir = Path.GetDirectoryName(file);
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    affectedDirs.Add(parentDir);
                }
            }
        }

        foreach (var affected in affectedDirs)
        {
            PruneEmptyDirectories(affected, tx, roots);
        }

        return deleted;
    }

}
