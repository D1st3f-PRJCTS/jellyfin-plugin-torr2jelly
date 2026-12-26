using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public partial class StrmEngine
{
    // ------------------------------------------------------------------------------------------------------------
    // Sync
    //
    // Placement is decided once. A torrent that is in the library manifest keeps its folder and file names: a sync
    // only rewrites the stream line of a file in place (when the stream address changed), puts back a file that is
    // missing, and follows a file the user moved. Only a torrent that is not in the library yet is laid out from its
    // name (LayoutPlanner), and only an explicit "change category" lays an existing torrent out again (relayout).
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the .strm files of one torrent. A torrent already in the library stays where it is (only an explicit
    /// <paramref name="relayout"/>, the "change category" action, moves it). <paramref name="addedBy"/> is recorded in
    /// the library manifest for a torrent that is new to the library.
    /// </summary>
    public async Task<StrmSyncResult> SyncTorrentAsync(
        TorrTorrent torrent,
        string? category = null,
        string? customTitle = null,
        string? posterUrl = null,
        int? tmdbId = null,
        string? imdbId = null,
        bool forceCategory = false,
        CancellationToken cancellationToken = default,
        bool manualIntake = false,
        bool relayout = false,
        string? addedBy = null)
    {
        ArgumentNullException.ThrowIfNull(torrent);

        if (!TorrentHash.IsValid(TorrentHash.Normalize(torrent.Hash ?? string.Empty)))
        {
            return RejectInvalidHash(torrent);
        }

        // The poster is fetched before the engine lock is taken: a slow image host must not hold up every other write.
        var poster = string.IsNullOrWhiteSpace(posterUrl) ? null : await DownloadPosterToTemporaryAsync(posterUrl, cancellationToken);
        try
        {
            await _lock.WaitAsync(cancellationToken);
            try
            {
                if (manualIntake)
                {
                    if (!RecoverDiscoveryJournal(TorrentHash.Normalize(torrent.Hash ?? string.Empty)))
                        return new StrmSyncResult { ErrorMessage = "discovery recovery pending" };
                    _discoveryMarkers.ClearForManual(torrent.Hash ?? string.Empty);
                }

                EnsureAdopted();
                var roots = GetCategoryRoots();
                var managedRoots = GetManagedRoots(roots);
                var snapshot = Index(managedRoots);
                return await SyncTorrentCoreAsync(
                    torrent, category, customTitle, poster, tmdbId, imdbId, forceCategory, roots, managedRoots, snapshot,
                    relayout, addedBy ?? (manualIntake ? AddedByUser : AddedBySync), cancellationToken);
            }
            finally
            {
                _lock.Release();
            }
        }
        finally
        {
            if (poster != null)
            {
                try { File.Delete(poster); } catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// Syncs every torrent of a list that TorrServer returned successfully, using each torrent's stored category.
    /// Nothing is ever deleted here: orphans go only through <see cref="SyncAndPlanOrphansAsync"/> and a confirmed
    /// <see cref="PurgeConfirmedOrphansAsync"/>. Holds the engine lock for the whole run.
    /// </summary>
    public async Task<FullSyncReport> FullSyncAsync(
        IReadOnlyList<TorrTorrent> torrents,
        CancellationToken ct = default,
        IProgress<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(torrents);

        await _lock.WaitAsync(ct);
        try
        {
            return await FullSyncCoreAsync(torrents, progress, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Fetch inside the engine gate: a caller's stale list must not create or purge files after an intake.</summary>
    public async Task<FullSyncReport> FullSyncFromServerAsync(TorrClientService client,
        CancellationToken ct = default, IProgress<double>? progress = null)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var torrents = await client.ListTorrentsAsync(ct)
                ?? throw new InvalidOperationException("TorrServer did not return its torrent list; nothing was changed.");
            return await FullSyncCoreAsync(torrents, progress, ct);
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// Syncs every torrent of a fresh TorrServer list (nothing is deleted), then builds the dry run of the orphan
    /// clean-up on the library as it is after the sync. Throws <see cref="InvalidOperationException"/> when
    /// TorrServer did not return its list.
    /// </summary>
    public async Task<(FullSyncReport Report, OrphanPlan Plan)> SyncAndPlanOrphansAsync(TorrClientService client,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var torrents = await client.ListTorrentsAsync(ct)
                ?? throw new InvalidOperationException("TorrServer did not return its torrent list; nothing was changed.");
            var report = await FullSyncCoreAsync(torrents, null, ct);
            var roots = GetCategoryRoots();
            var plan = PlanOrphansCore(Index(GetManagedRoots(roots)), torrents, roots);
            return (report, plan);
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// Deletes the confirmed orphans: only files that were in the dry run the user saw (<paramref name="approvedPaths"/>)
    /// AND are still orphans by a fresh TorrServer list. Nothing is deleted when the fresh list is refused, or when
    /// the files are over the threshold and <paramref name="force"/> is not set (then
    /// <see cref="OrphanPlan.Refused"/> is <see cref="OrphanPlan.RefusedNeedsForce"/>). Throws
    /// <see cref="InvalidOperationException"/> when TorrServer did not return its list. The placement of a purged torrent
    /// is kept in the manifest for <see cref="GoneEntryRetention"/>: should it come back, it lands where it was.
    /// </summary>
    public async Task<(OrphanPlan Plan, int Deleted)> PurgeConfirmedOrphansAsync(TorrClientService client,
        IReadOnlyCollection<string> approvedPaths, bool force, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(approvedPaths);

        await _lock.WaitAsync(ct);
        try
        {
            var torrents = await client.ListTorrentsAsync(ct)
                ?? throw new InvalidOperationException("TorrServer did not return its torrent list; nothing was changed.");
            var roots = GetCategoryRoots();
            var plan = PlanOrphansCore(RebuildIndex(GetManagedRoots(roots)), torrents, roots);
            if (plan.Refused != null)
            {
                return (plan, 0);
            }

            var approved = new HashSet<string>(approvedPaths, PathComparer);
            plan.Files = plan.Files.Where(f => approved.Contains(f.Path)).ToList();
            plan.OverThreshold = IsOverThreshold(plan.Files.Count, plan.LibraryFiles);
            if (plan.OverThreshold && !force)
            {
                plan.Refused = OrphanPlan.RefusedNeedsForce;
                return (plan, 0);
            }

            var deleted = DeleteOrphanFiles(plan.Files, roots, ct);
            var active = torrents.Select(t => TorrentHash.Normalize(t?.Hash ?? string.Empty)).Where(TorrentHash.IsValid).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _manifest.MarkGone(h => !active.Contains(h), DateTime.UtcNow, GoneEntryRetention);
            FlushManifest();
            return (plan, deleted);
        }
        finally { _lock.Release(); }
    }

    private async Task<FullSyncReport> FullSyncCoreAsync(
        IReadOnlyList<TorrTorrent> torrents,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var report = new FullSyncReport();

        if (torrents.Count == 0)
        {
            _logger.LogWarning("Full sync was given an empty torrent list; nothing to sync");
            progress?.Report(100);
            return report;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var categories = GetEffectiveCategories(config);
        var roots = GetCategoryRoots();
        var managedRoots = GetManagedRoots(roots);

        // Once per full sync the folders are read in full: changes made by hand are seen here.
        var snapshot = RebuildIndex(managedRoots);
        EnsureAdopted();

        var activeHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = 0;

        foreach (var torrent in torrents)
        {
            ct.ThrowIfCancellationRequested();
            done++;

            var hash = TorrentHash.Normalize(torrent?.Hash ?? string.Empty);
            if (torrent == null || !TorrentHash.IsValid(hash))
            {
                report.Failed++;
                AddReportError(report, $"{Truncate(torrent?.Hash, 64)}: invalid torrent hash");
                progress?.Report(done * 100.0 / torrents.Count);
                continue;
            }

            if (!activeHashes.Add(hash))
            {
                continue;
            }

            string? category = null;
            var force = false;
            if (!string.IsNullOrWhiteSpace(torrent.Category))
            {
                var configured = categories.FirstOrDefault(c => c.Name.Equals(torrent.Category, StringComparison.OrdinalIgnoreCase));
                if (configured != null)
                {
                    category = configured.Name;
                    force = true;
                }
            }

            snapshot = _index.Current ?? snapshot;
            var result = await SyncTorrentCoreAsync(torrent, category, null, null, null, null, force, roots, managedRoots, snapshot, false, AddedBySync, ct);
            if (result.Success)
            {
                report.Synced++;
            }
            else if (string.Equals(result.ErrorMessage, MetadataNotReadyMessage, StringComparison.Ordinal))
            {
                report.SkippedNotReady++;
            }
            else
            {
                report.Failed++;
                AddReportError(report, $"{hash}: {result.ErrorMessage}");
            }

            progress?.Report(done * 100.0 / torrents.Count);
        }

        // The placement of a torrent TorrServer no longer lists is kept for a while: when it comes back (a restored
        // TorrServer, a re-added torrent) it lands where it was, series releases included.
        var forgotten = _manifest.MarkGone(h => !activeHashes.Contains(h), DateTime.UtcNow, GoneEntryRetention);
        if (forgotten > 0)
        {
            _logger.LogInformation("Forgot the placement of {Count} torrent(s) TorrServer has not listed for {Days} days", forgotten, (int)GoneEntryRetention.TotalDays);
        }

        FlushManifest();

        _logger.LogInformation(
            "Full sync finished: {Synced} synced, {Failed} failed, {NotReady} waiting for metadata",
            report.Synced, report.Failed, report.SkippedNotReady);

        progress?.Report(100);
        return report;
    }

    private static void AddReportError(FullSyncReport report, string message)
    {
        if (report.Errors.Count < MaxReportedErrors)
        {
            report.Errors.Add(message);
        }
    }

    private StrmSyncResult RejectInvalidHash(TorrTorrent torrent)
    {
        _logger.LogWarning("Refusing to sync a torrent with an invalid hash: '{Hash}'", Truncate(torrent.Hash, 64));
        return new StrmSyncResult
        {
            TorrentHash = torrent.Hash ?? string.Empty,
            TorrentTitle = torrent.Title ?? string.Empty,
            Success = false,
            ErrorMessage = "invalid torrent hash"
        };
    }

    // Callers hold the engine lock.
    private async Task<StrmSyncResult> SyncTorrentCoreAsync(
        TorrTorrent torrent,
        string? category,
        string? customTitle,
        string? posterFile,
        int? tmdbId,
        string? imdbId,
        bool forceCategory,
        IReadOnlyList<CategoryRoot> roots,
        IReadOnlyList<CategoryRoot> managedRoots,
        LibraryIndexSnapshot snapshot,
        bool relayout,
        string addedBy,
        CancellationToken ct)
    {
        var hash = TorrentHash.Normalize(torrent.Hash ?? string.Empty);
        if (!TorrentHash.IsValid(hash))
        {
            return RejectInvalidHash(torrent);
        }

        if (IsDiscoveryPending(hash))
            return new StrmSyncResult { TorrentHash = hash, ErrorMessage = "discovery verification pending; automatic sync suppressed" };

        var result = new StrmSyncResult
        {
            TorrentHash = hash,
            TorrentTitle = torrent.Title ?? string.Empty
        };

        using var tx = BeginTransaction("sync " + hash);
        var before = _manifest.TryGet(hash, out var saved) ? saved : null;
        try
        {
            // A torrent whose files are on disk but that the manifest does not know (yet) is recorded where it is.
            if (!_manifest.Contains(hash) && snapshot.HasFiles(hash))
            {
                AdoptHash(hash, snapshot, roots, managedRoots);
            }

            var entry = _manifest.TryGet(hash, out var known) ? known : null;
            if (entry != null)
            {
                if (entry.GoneSinceUtc != null)
                {
                    entry.GoneSinceUtc = null;
                    _manifest.Set(hash, entry);
                }

                var outcome = await SyncKnownAsync(entry, torrent, hash, customTitle, posterFile, tmdbId, imdbId, roots, managedRoots, snapshot, relayout, result, tx, ct);
                if (outcome != null)
                {
                    Complete(tx, managedRoots);
                    return outcome;
                }
            }

            var placed = await PlaceNewAsync(entry, torrent, hash, category, customTitle, posterFile, tmdbId, imdbId, forceCategory, roots, managedRoots, snapshot, addedBy, result, tx, ct);
            Complete(tx, managedRoots);
            return placed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            tx.Rollback();
            RestoreEntry(hash, before);
            throw;
        }
        catch (Exception ex)
        {
            tx.Rollback();
            RestoreEntry(hash, before);
            _logger.LogError(ex, "Failed to sync STRM files for torrent {Hash}", hash);
            result.Success = false;
            result.ErrorMessage = "Failed to write STRM files; see the Jellyfin log for details.";
            return result;
        }
    }

    /// <summary>
    /// Syncs a torrent the manifest knows. Returns null when it has to be placed anew instead: a stand-in written
    /// before the file list was known, an explicit relayout, or a registration whose folder is gone.
    /// </summary>
    private async Task<StrmSyncResult?> SyncKnownAsync(
        ManifestEntry entry,
        TorrTorrent torrent,
        string hash,
        string? customTitle,
        string? posterFile,
        int? tmdbId,
        string? imdbId,
        IReadOnlyList<CategoryRoot> roots,
        IReadOnlyList<CategoryRoot> managedRoots,
        LibraryIndexSnapshot snapshot,
        bool relayout,
        StrmSyncResult result,
        FileTransaction tx,
        CancellationToken ct)
    {
        var dirExists = Directory.Exists(entry.Dir);
        if (!dirExists && IsUnderUnavailableRoot(entry.Dir, managedRoots, out var unavailable))
        {
            // The folder is gone because its disk or share is: never re-placed elsewhere (audit F8).
            result.FolderPath = entry.Dir;
            result.ErrorMessage = unavailable;
            return result;
        }

        if (entry.IsSeries)
        {
            // A release merged into an existing series: keep its episodes in that series folder instead of creating a
            // standalone folder. When the folder can no longer be used, it is placed like a new torrent.
            if (dirExists && await TrySyncRegisteredSeriesAsync(torrent, hash, entry, roots, result, tx, ct))
            {
                return result;
            }

            return null;
        }

        if (entry.IsAlternate)
        {
            if (!dirExists)
            {
                return null;
            }

            // An alternate version lives inside its item's folder; syncing it would create a standalone folder and
            // then delete the alternate from the item it belongs to.
            result.Success = true;
            result.FolderPath = entry.Dir;
            result.Category = GetCategoryNameForPath(entry.Dir, roots) ?? string.Empty;
            _logger.LogDebug("Torrent {Hash} is an alternate stream of {Dir}; skipping standalone sync", hash, entry.Dir);
            return result;
        }

        if (entry.Stub || relayout)
        {
            return null;
        }

        return await SyncStandaloneAsync(entry, torrent, hash, customTitle, posterFile, tmdbId, imdbId, roots, managedRoots, snapshot, result, tx, ct);
    }

    // True when the folder lies below a root that cannot be used right now (missing, or an empty mount point).
    private bool IsUnderUnavailableRoot(string dir, IReadOnlyList<CategoryRoot> managedRoots, out string reason)
    {
        reason = string.Empty;
        var canonical = Canonicalize(dir);
        var root = canonical == null ? null : FindContainingRoot(managedRoots, canonical);
        if (root == null)
        {
            // Outside every root now: a category folder that was moved or removed from the settings.
            var categoryRoot = canonical == null ? null : FindContainingRoot(GetCategoryRoots(), canonical);
            if (categoryRoot == null)
            {
                return false;
            }

            root = categoryRoot;
        }

        if (_roots.IsAvailable(root.Dir, out var why))
        {
            return false;
        }

        reason = $"The folder '{root.Dir}' is unavailable: {why}";
        WarnRootOnce("unavailable|" + root.Dir, "Not syncing into {Root}: {Reason}", root.Dir, why ?? string.Empty);
        return true;
    }

    /// <summary>
    /// A movie or series folder of its own that is already in the library: every file stays where it is.
    /// </summary>
    private async Task<StrmSyncResult> SyncStandaloneAsync(
        ManifestEntry entry,
        TorrTorrent torrent,
        string hash,
        string? customTitle,
        string? posterFile,
        int? tmdbId,
        string? imdbId,
        IReadOnlyList<CategoryRoot> roots,
        IReadOnlyList<CategoryRoot> managedRoots,
        LibraryIndexSnapshot snapshot,
        StrmSyncResult result,
        FileTransaction tx,
        CancellationToken ct)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var dir = Canonicalize(entry.Dir) ?? entry.Dir;
        var isShow = entry.Kind == ManifestEntry.KindShow;
        result.FolderPath = dir;
        result.Category = entry.Category ?? GetCategoryNameForPath(dir, roots) ?? string.Empty;

        var root = FindContainingRoot(managedRoots, dir);
        if (root == null)
        {
            result.ErrorMessage = "The torrent's folder is outside the configured category folders and Jellyfin libraries.";
            WarnRootOnce("outside|" + hash, "The folder {Dir} of torrent {Hash} is no longer inside a category folder or library; it is left alone", dir, hash);
            return result;
        }

        if (!_roots.IsAvailable(root.Dir, out var unavailable))
        {
            // The disk or share is not there: nothing is written, nothing is moved elsewhere (audit F8).
            result.ErrorMessage = $"The folder '{root.Dir}' is unavailable: {unavailable}";
            WarnRootOnce("unavailable|" + root.Dir, "Not syncing into {Root}: {Reason}", root.Dir, unavailable ?? string.Empty);
            return result;
        }

        var files = torrent.GetEffectiveFiles();
        if (files.Count == 0)
        {
            // The file list is not loaded yet: what is on disk stays as it is.
            result.ErrorMessage = MetadataNotReadyMessage;
            return result;
        }

        var videoFiles = files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).ToList();
        if (videoFiles.Count == 0)
        {
            videoFiles.Add(files[0]);
        }

        result.VideoFilesCount = videoFiles.Count;

        var rawTitle = !string.IsNullOrWhiteSpace(customTitle) ? customTitle : entry.Title ?? torrent.Title ?? string.Empty;
        var (cleanTitle, originalTitle, extractedYear) = TitleCleaner.CleanTitleAndExtractYear(rawTitle);
        var streamBase = _daemonManager.GetStreamBaseUrl();
        var placed = await KeepFilesInPlaceAsync(entry, hash, videoFiles, snapshot, streamBase, tx, ct, () =>
        {
            var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(cleanTitle, originalTitle);
            return isShow
                ? LayoutPlanner.PlanShowEpisodes(config, dir, LayoutPlanner.ShowTokens(fileTitle, originalTitle, extractedYear, rawTitle), videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash))
                : LayoutPlanner.PlanMovieFiles(config, dir, Path.GetFileName(dir), LayoutPlanner.MovieTokens(fileTitle, originalTitle, extractedYear, rawTitle), rawTitle, videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash));
        });

        result.CreatedStrmFiles.AddRange(placed);
        if (tmdbId is > 0 || !string.IsNullOrWhiteSpace(imdbId))
        {
            entry.TmdbId = tmdbId is > 0 ? tmdbId : entry.TmdbId;
            entry.ImdbId = NormalizeImdbId(imdbId) ?? entry.ImdbId;
        }

        _manifest.Set(hash, entry);

        if (isShow)
        {
            if (tx.HasChanges)
            {
                RemoveSeriesPlaceholders(dir, root.Dir, tx);
            }

            await WriteShowNfoAsync(tx, dir, cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, ct);
        }
        else
        {
            if (videoFiles.Count == 1)
            {
                // Movie NFO (so Jellyfin matches reliably), with the probed stream details when they are written at all:
                // the probe writes them into this same file, and leaving them out here would rewrite it on every sync.
                // A collection gets one NFO per movie instead.
                await WriteMovieNfoAsync(tx, dir, Path.GetFileName(dir), cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, createOnly: false, ct,
                    config.WriteStreamDetailsNfo ? _probeCache?.Get(hash, videoFiles[0].Id) : null);
            }
            else
            {
                // Per-movie NFO of a collection (create-only; they carry no ids).
                foreach (var path in placed)
                {
                    var itemBase = Path.GetFileNameWithoutExtension(path);
                    var (partTitle, partOrig, partYear) = TitleCleaner.CleanTitleAndExtractYear(itemBase);
                    await WriteMovieItemNfoAsync(tx, Path.GetDirectoryName(path)!, itemBase, partTitle, partOrig, partYear ?? extractedYear, ct);
                }
            }

            DeletePlaceholderStrms(dir, placed, tx);
        }

        PlacePoster(tx, dir, posterFile);
        result.Success = true;
        LogSyncOutcome(tx, result, cleanTitle);
        return result;
    }

    /// <summary>
    /// The core of "files stay where they are": every video file of the torrent keeps its recorded .strm (its stream
    /// line is rewritten in place if it changed); a recorded file the user moved is followed; a recorded file that is
    /// gone is put back where it was; and only a file the manifest has never seen is placed by <paramref name="plan"/>.
    /// Records the result in <paramref name="entry"/> and returns every .strm in place.
    /// </summary>
    private async Task<List<string>> KeepFilesInPlaceAsync(
        ManifestEntry entry,
        string hash,
        IReadOnlyList<TorrTorrentFile> videoFiles,
        LibraryIndexSnapshot snapshot,
        string streamBase,
        FileTransaction tx,
        CancellationToken ct,
        Func<List<PlannedStrm>> plan)
    {
        var placed = new List<string>();
        List<PlannedStrm>? planned = null;
        var onDisk = snapshot.FilesOf(hash);

        foreach (var videoFile in videoFiles.OrderBy(f => f.Id))
        {
            ct.ThrowIfCancellationRequested();
            var key = videoFile.Id.ToString(CultureInfo.InvariantCulture);
            var url = LayoutPlanner.StreamUrl(streamBase, hash, videoFile.Id);
            string? target = null;

            if (entry.Files.TryGetValue(key, out var recorded))
            {
                var path = entry.ResolveFile(recorded);
                if (File.Exists(path) && !IsOwnedByAnotherTorrent(path, hash))
                {
                    target = path;
                }
                else
                {
                    // Moved by hand: the index knows where this file of the torrent is now.
                    var moved = onDisk.FirstOrDefault(s => s.FileIndex == videoFile.Id && !PathEquals(s.Path, path) && File.Exists(s.Path) && FileOwnedBy(s.Path, hash));
                    if (moved != null)
                    {
                        target = moved.Path;
                        _logger.LogInformation("File {FileId} of torrent {Hash} was moved to {Path}; it stays there", videoFile.Id, hash, moved.Path);
                    }
                    else if (!File.Exists(path))
                    {
                        // Gone: put back where it was.
                        target = path;
                    }
                }
            }
            else
            {
                var found = onDisk.FirstOrDefault(s => s.FileIndex == videoFile.Id && File.Exists(s.Path) && FileOwnedBy(s.Path, hash));
                if (found != null)
                {
                    target = found.Path;
                }
            }

            if (target == null)
            {
                planned ??= plan();
                target = planned.FirstOrDefault(p => p.FileId == videoFile.Id)?.Path;
                if (target == null)
                {
                    continue;
                }
            }

            await tx.WriteTextIfChangedAsync(target, url, ct);
            entry.Files[key] = entry.Record(target);
            placed.Add(target);
        }

        return placed;
    }

    /// <summary>
    /// Places a torrent that is not in the library yet (or a stand-in that now has its file list, or an explicit
    /// relayout): category, folder and file names from its title and files. The torrent's own files elsewhere that the
    /// new layout replaces (the stand-in, the old location of a relayout) are removed afterwards.
    /// </summary>
    private async Task<StrmSyncResult> PlaceNewAsync(
        ManifestEntry? previous,
        TorrTorrent torrent,
        string hash,
        string? category,
        string? customTitle,
        string? posterFile,
        int? tmdbId,
        string? imdbId,
        bool forceCategory,
        IReadOnlyList<CategoryRoot> roots,
        IReadOnlyList<CategoryRoot> managedRoots,
        LibraryIndexSnapshot snapshot,
        string addedBy,
        StrmSyncResult result,
        FileTransaction tx,
        CancellationToken ct)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var rawTitle = !string.IsNullOrWhiteSpace(customTitle) ? customTitle : previous?.Title ?? torrent.Title ?? string.Empty;
        var (cleanTitle, originalTitle, extractedYear) = TitleCleaner.CleanTitleAndExtractYear(rawTitle);

        var categories = GetEffectiveCategories(config);

        // Determine initial category
        var chosenCat = categories.FirstOrDefault(c => c.Name.Equals(category, StringComparison.OrdinalIgnoreCase))
            ?? categories.FirstOrDefault(c => c.IsDefault)
            ?? categories.FirstOrDefault(c => string.Equals(c.Type, "movie", StringComparison.OrdinalIgnoreCase))
            ?? categories[0];

        var files = torrent.GetEffectiveFiles();
        var videoFiles = files.Where(f => EpisodeMatcher.IsVideoFile(f.Path)).ToList();
        var isStub = false;

        if (files.Count == 0)
        {
            // TorrServer has not loaded the file list yet.
            if (snapshot.FilesOf(hash).Any(s => File.Exists(s.Path)))
            {
                // Real files may already be on disk: never replace them with a stand-in, never clean up.
                _logger.LogDebug("Metadata of torrent {Hash} is not ready; leaving its existing .strm files untouched", hash);
                result.ErrorMessage = MetadataNotReadyMessage;
                return result;
            }

            // First add from search: write a single-file stand-in so the item shows up instantly.
            videoFiles.Add(new TorrTorrentFile { Id = 1, Path = $"{cleanTitle}.mkv", Length = torrent.TorrentSize });
            isStub = true;
        }
        else if (videoFiles.Count == 0)
        {
            // No recognisable video extension: treat the first file as the video.
            videoFiles.Add(files[0]);
        }

        result.VideoFilesCount = videoFiles.Count;

        var isChosenCatShow = string.Equals(chosenCat.Type, "show", StringComparison.OrdinalIgnoreCase);
        var isChosenCatMovie = string.Equals(chosenCat.Type, "movie", StringComparison.OrdinalIgnoreCase);
        var isDetectedShow = EpisodeMatcher.IsShowRelease(rawTitle, videoFiles.Select(f => f.Path));

        // Auto-route to Show category ONLY IF category was not explicitly specified and torrent is a detected show
        if (!forceCategory && string.IsNullOrWhiteSpace(category) && isDetectedShow && isChosenCatMovie)
        {
            var showCat = categories.FirstOrDefault(c => string.Equals(c.Type, "show", StringComparison.OrdinalIgnoreCase));
            if (showCat != null)
            {
                _logger.LogInformation("Torrent '{Title}' detected as a TV series. Auto-routing from '{OldCategory}' to '{NewCategory}'", rawTitle, chosenCat.Name, showCat.Name);
                chosenCat = showCat;
                isChosenCatShow = true;
            }
        }

        var isShow = isChosenCatShow;
        result.Category = chosenCat.Name;

        // The category folder must be one of the (safe) managed roots and available; otherwise nothing is written.
        if (!TryResolveCategoryRoot(chosenCat, out var categoryDir) || !roots.Any(r => PathEquals(r.Dir, categoryDir)))
        {
            _logger.LogWarning("Category '{Category}' has no permitted root folder; not syncing torrent {Hash}", chosenCat.Name, hash);
            result.ErrorMessage = $"Category '{chosenCat.Name}' has no permitted root folder.";
            return result;
        }

        if (!_roots.EnsureWritable(new CategoryRoot(chosenCat.Name, categoryDir), out var unavailable))
        {
            result.ErrorMessage = $"Category '{chosenCat.Name}' is unavailable: {unavailable}";
            return result;
        }

        var streamBase = _daemonManager.GetStreamBaseUrl();
        var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(cleanTitle, originalTitle);
        var warnings = new List<string>();
        string itemDir;
        List<PlannedStrm> plan;
        if (isShow)
        {
            var showTokens = LayoutPlanner.ShowTokens(fileTitle, originalTitle, extractedYear, rawTitle);
            itemDir = Path.Combine(categoryDir, LayoutPlanner.ShowFolderName(config, showTokens, rawTitle, fileTitle, extractedYear, hash));
            plan = LayoutPlanner.PlanShowEpisodes(config, itemDir, showTokens, videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash), warnings);
        }
        else
        {
            var tokens = LayoutPlanner.MovieTokens(fileTitle, originalTitle, extractedYear, rawTitle);
            var folderName = LayoutPlanner.MovieFolderName(config, tokens, rawTitle, fileTitle, extractedYear, hash);
            itemDir = Path.Combine(categoryDir, folderName);
            plan = LayoutPlanner.PlanMovieFiles(config, itemDir, folderName, tokens, rawTitle, videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash), warnings);
        }

        foreach (var warning in warnings)
        {
            _logger.LogWarning("{Warning}", warning);
        }

        tx.EnsureDirectory(itemDir);
        result.FolderPath = itemDir;

        var entry = new ManifestEntry
        {
            Kind = isShow ? ManifestEntry.KindShow : ManifestEntry.KindMovie,
            Dir = itemDir,
            Category = chosenCat.Name,
            Stub = isStub,
            Title = rawTitle,
            TmdbId = tmdbId is > 0 ? tmdbId : previous?.TmdbId,
            ImdbId = NormalizeImdbId(imdbId) ?? previous?.ImdbId,
            TvdbId = previous?.TvdbId,
            AddedBy = previous?.AddedBy ?? addedBy,
            AddedUtc = previous?.AddedUtc ?? DateTime.UtcNow
        };

        foreach (var file in plan)
        {
            ct.ThrowIfCancellationRequested();
            await tx.WriteTextIfChangedAsync(file.Path, file.StreamUrl, ct);
            entry.Files[file.FileId.ToString(CultureInfo.InvariantCulture)] = entry.Record(file.Path);
            result.CreatedStrmFiles.Add(file.Path);
        }

        if (isShow)
        {
            if (tx.HasChanges)
            {
                // Real episodes took the place of a series placeholder in this folder (if there is one).
                RemoveSeriesPlaceholders(itemDir, categoryDir, tx);
            }

            await WriteShowNfoAsync(tx, itemDir, cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, ct);
        }
        else
        {
            if (videoFiles.Count == 1)
            {
                // Movie NFO (so Jellyfin matches reliably), with the probed stream details when they are written at all:
                // the probe writes them into this same file, and leaving them out here would rewrite it on every sync.
                // A collection gets one NFO per movie instead.
                await WriteMovieNfoAsync(tx, itemDir, Path.GetFileName(itemDir), cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, createOnly: false, ct,
                    config.WriteStreamDetailsNfo ? _probeCache?.Get(hash, videoFiles[0].Id) : null);
            }
            else
            {
                // Per-movie NFO so Jellyfin can identify each one individually. The torrent-level tmdb/imdb ids
                // belong to the collection as a whole, so they are deliberately not written here.
                foreach (var file in plan)
                {
                    var itemBase = Path.GetFileNameWithoutExtension(file.Path);
                    var (partTitle, partOrig, partYear) = TitleCleaner.CleanTitleAndExtractYear(itemBase);
                    await WriteMovieItemNfoAsync(tx, itemDir, itemBase, partTitle, partOrig, partYear ?? extractedYear, ct);
                }
            }

            // The real stream takes the place of a movie placeholder that sits in this folder under another file name.
            DeletePlaceholderStrms(itemDir, result.CreatedStrmFiles, tx);
        }

        PlacePoster(tx, itemDir, posterFile);

        // The torrent's files the new layout replaces: a stand-in, or the old place of a relayout. Never with a
        // stand-in, and never when nothing was written (that would remove the torrent's last .strm).
        if (!isStub && result.CreatedStrmFiles.Count > 0 && previous != null)
        {
            RemoveReplacedFiles(hash, previous, result.CreatedStrmFiles, snapshot, roots, tx, ct);
        }

        _manifest.Set(hash, entry);
        result.Success = true;
        LogSyncOutcome(tx, result, cleanTitle);
        return result;
    }

    // After a rollback the manifest must say what the disk says again.
    private void RestoreEntry(string hash, ManifestEntry? before)
    {
        if (before != null)
        {
            _manifest.Set(hash, before);
        }
        else
        {
            _manifest.Remove(hash);
        }

        FlushManifest();
    }

    private void LogSyncOutcome(FileTransaction tx, StrmSyncResult result, string title)
    {
        if (tx.HasChanges)
        {
            _logger.LogInformation("Wrote {Count} .strm files for '{Title}' in {Dir}", result.CreatedStrmFiles.Count, title, result.FolderPath);
        }
        else
        {
            _logger.LogDebug("STRM files for '{Title}' in {Dir} are already up to date", title, result.FolderPath);
        }
    }

    /// <summary>
    /// Removes the .strm files (with sidecar .nfo) of <paramref name="hash"/> that an earlier placement left and the new
    /// one does not use: the files recorded in <paramref name="previous"/> and any other file of the torrent inside the
    /// category folders. Never another torrent's file; the emptied folders are pruned.
    /// </summary>
    private void RemoveReplacedFiles(string hash, ManifestEntry previous, IReadOnlyCollection<string> keep, LibraryIndexSnapshot snapshot, IReadOnlyList<CategoryRoot> roots, FileTransaction tx, CancellationToken ct)
    {
        var active = new HashSet<string>(keep.Select(p => Canonicalize(p) ?? p), PathComparer);
        var candidates = new HashSet<string>(PathComparer);
        foreach (var path in previous.AllFiles())
        {
            candidates.Add(Canonicalize(path) ?? path);
        }

        foreach (var strm in snapshot.FilesOf(hash))
        {
            candidates.Add(Canonicalize(strm.Path) ?? strm.Path);
        }

        var affected = new HashSet<string>(PathComparer);
        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (active.Contains(file) || !File.Exists(file) || !IsInsideAnyRoot(roots, file) || !FileOwnedBy(file, hash))
            {
                continue;
            }

            _logger.LogInformation("Deleting the previous .strm of torrent {Hash}: {File}", hash, file);
            if (DeleteStrmWithSidecar(file, tx))
            {
                affected.Add(Path.GetDirectoryName(file)!);
            }
        }

        foreach (var dir in affected)
        {
            PruneEmptyDirectories(dir, tx, roots);
        }
    }

    /// <summary>
    /// Deletes the movie placeholder .strm files (marker, no torrent hash) directly in <paramref name="dir"/> that are
    /// not in <paramref name="keep"/>. Nothing else is touched, not even a placeholder's sidecar .nfo. Returns true
    /// when a file was deleted. The caller guarantees that <paramref name="dir"/> lies inside a managed root.
    /// </summary>
    private bool DeletePlaceholderStrms(string dir, IReadOnlyCollection<string> keep, FileTransaction tx)
    {
        var deleted = false;
        try
        {
            if (!Directory.Exists(dir))
            {
                return false;
            }

            var kept = new HashSet<string>(keep.Select(p => Canonicalize(p) ?? p), PathComparer);
            foreach (var file in Directory.EnumerateFiles(dir, "*.strm", StrmTopLevelEnumeration).ToList())
            {
                if (kept.Contains(Canonicalize(file) ?? file) || !IsPlaceholderStrmFile(file))
                {
                    continue;
                }

                if (tx.DeleteFile(file))
                {
                    deleted = true;
                    _logger.LogInformation("Removed movie placeholder {File}: a real stream took its place", file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not look for movie placeholders in {Dir}", dir);
        }

        return deleted;
    }
}
