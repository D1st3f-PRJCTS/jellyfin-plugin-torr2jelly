using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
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
                EnsureRecovered();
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
            EnsureRecovered();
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
            EnsureRecovered();
            var torrents = await client.ListTorrentsAsync(ct)
                ?? throw new InvalidOperationException($"{BackendNames.EnTitle()} did not return its torrent list; nothing was changed.");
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
            EnsureRecovered();
            var torrents = await client.ListTorrentsAsync(ct)
                ?? throw new InvalidOperationException($"{BackendNames.EnTitle()} did not return its torrent list; nothing was changed.");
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
            EnsureRecovered();
            var torrents = await client.ListTorrentsAsync(ct)
                ?? throw new InvalidOperationException($"{BackendNames.EnTitle()} did not return its torrent list; nothing was changed.");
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
            foreach (var purged in plan.Files.Select(o => TorrentHash.Normalize(o.Hash)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_manifest.TryGet(purged, out var purgedEntry) && !purgedEntry.AllFiles().Any(File.Exists))
                {
                    purgedEntry.PurgedUtc = DateTime.UtcNow;
                    _manifest.Set(purged, purgedEntry);
                }
            }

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
        EnsureRecovered();
        var snapshot = RebuildIndex(managedRoots);
        EnsureAdopted();
        snapshot = _index.Current ?? snapshot;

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
            else if (string.Equals(result.ErrorMessage, MetadataNotReadyMessage, StringComparison.Ordinal) ||
                     string.Equals(result.ErrorMessage, PlacementReservedMessage, StringComparison.Ordinal))
            {
                report.SkippedNotReady++;
            }
            else if (string.Equals(result.ErrorMessage, FolderGoneMessage, StringComparison.Ordinal))
            {
                report.Gone++;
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
            "Full sync finished: {Synced} synced, {Failed} failed, {NotReady} waiting for metadata, {Gone} with their folder gone",
            report.Synced, report.Failed, report.SkippedNotReady, report.Gone);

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

        if (IsPlacementReserved(hash))
            return new StrmSyncResult { TorrentHash = hash, ErrorMessage = PlacementReservedMessage };

        var result = new StrmSyncResult
        {
            TorrentHash = hash,
            TorrentTitle = torrent.Title ?? string.Empty
        };

        using var tx = BeginTransaction("sync " + hash);
        var before = _manifest.TryGet(hash, out var saved) ? saved : null;

        // "Change category" lays the torrent out again under new paths: what every user had on its files goes to their
        // new items (see WatchedStateGuard.CarryOver). Read before anything moves; remembered with the new paths once done.
        var carried = relayout && before != null && _watchedGuard != null ? _watchedGuard.ReadForMove(before.AllFiles().Select(p => (p, p))) : null;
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
                // A torrent TorrServer lists again after it was gone (a restored TorrServer, a purge that was confirmed
                // while it was missing): it comes back where it was, its folder included.
                var returning = entry.GoneSinceUtc != null;
                if (returning)
                {
                    entry.GoneSinceUtc = null;
                    _manifest.Set(hash, entry);
                }

                var outcome = await SyncKnownAsync(entry, torrent, hash, customTitle, posterFile, tmdbId, imdbId, roots, managedRoots, snapshot, relayout, returning, result, tx, ct);
                if (outcome != null)
                {
                    Complete(tx, managedRoots);
                    RememberMovedFiles(carried, hash, before);
                    return outcome;
                }
            }

            var placed = await PlaceNewAsync(entry, torrent, hash, category, customTitle, posterFile, tmdbId, imdbId, forceCategory, roots, managedRoots, snapshot, relayout, addedBy, result, tx, ct);
            Complete(tx, managedRoots);
            RememberMovedFiles(carried, hash, before);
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

    // After a committed relayout: each file whose path the manifest now records elsewhere (same torrent file id) gets
    // what its old item had; a file that stayed where it was gets nothing.
    private void RememberMovedFiles(WatchedStateGuard.CarryBatch? carried, string hash, ManifestEntry? before)
    {
        if (carried == null || carried.Count == 0 || before == null || !_manifest.TryGet(hash, out var after))
        {
            return;
        }

        var moved = new Dictionary<string, string>(PathComparer);
        foreach (var (key, recorded) in before.Files)
        {
            if (after.Files.TryGetValue(key, out var now))
            {
                moved[Path.GetFullPath(before.ResolveFile(recorded))] = after.ResolveFile(now);
            }
        }

        _watchedGuard!.Remember(carried.MovedTo(old => moved.TryGetValue(old, out var to) ? to : null));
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
        bool returning,
        StrmSyncResult result,
        FileTransaction tx,
        CancellationToken ct)
    {
        // A stand-in, or "change category": laid out anew (the only cases a known torrent is placed again).
        if (entry.IsStandalone && (entry.Stub || relayout))
        {
            return null;
        }

        // The folder (or the files) moved: the placement follows the files, whatever the kind (review: a renamed folder
        // must never turn a series release or a version into an item of its own).
        var located = Locate(entry, hash, snapshot, managedRoots, roots, returning, out var problem);
        result.FolderPath = entry.Dir;
        if (located == null)
        {
            result.ErrorMessage = problem;
            return result;
        }

        entry = located;
        result.FolderPath = entry.Dir;
        if (entry.PurgedUtc != null)
        {
            // Back after a purge: its folder comes back with it, and the mark goes.
            if (!Directory.Exists(entry.Dir))
            {
                tx.EnsureDirectory(entry.Dir);
            }

            entry.PurgedUtc = null;
            _manifest.Set(hash, entry);
        }

        if (entry.IsSeries)
        {
            // A release merged into an existing series: its episodes stay in that series folder.
            if (!await TrySyncRegisteredSeriesAsync(torrent, hash, entry, roots, result, tx, ct) && result.ErrorMessage == null)
            {
                result.ErrorMessage = "The series folder of this release can no longer be used.";
            }

            return result;
        }

        if (entry.IsAlternate)
        {
            // An alternate version lives inside its item's folder; a sync never writes it.
            result.Success = true;
            result.Category = GetCategoryNameForPath(entry.Dir, roots) ?? string.Empty;
            _logger.LogDebug("Torrent {Hash} is an alternate stream of {Dir}; skipping standalone sync", hash, entry.Dir);
            return result;
        }

        return await SyncStandaloneAsync(entry, torrent, hash, customTitle, posterFile, tmdbId, imdbId, roots, managedRoots, snapshot, result, tx, ct);
    }

    /// <summary>
    /// Where a known torrent is now. Its recorded folder when that is still there with its files; otherwise the folder
    /// its files were moved to (found in the index by the torrent's hash), which then becomes its recorded folder, with
    /// the kind kept. Null, with <paramref name="problem"/> set, when nothing may be written: the folder's disk is not
    /// mounted, or the folder is gone and the files are nowhere (<see cref="FolderGoneMessage"/>).
    /// </summary>
    private ManifestEntry? Locate(ManifestEntry entry, string hash, LibraryIndexSnapshot snapshot, IReadOnlyList<CategoryRoot> managedRoots, IReadOnlyList<CategoryRoot> categoryRoots, bool returning, out string? problem)
    {
        problem = null;
        var dir = Canonicalize(entry.Dir) ?? entry.Dir;
        var dirExists = Directory.Exists(dir);
        var insideRoots = FindContainingRoot(managedRoots, dir) != null;
        var recordedThere = entry.AllFiles().Any(f => File.Exists(f) && FileOwnedBy(f, hash));

        if (dirExists && insideRoots && (recordedThere || entry.Files.Count == 0))
        {
            return entry;
        }

        if (!dirExists && IsUnderUnavailableRoot(dir, managedRoots, out var unavailable))
        {
            // Gone because its disk or share is: never placed elsewhere (audit F8).
            problem = unavailable;
            return null;
        }

        var found = snapshot.FilesOf(hash)
            .Where(s => s.FileIndex != null && File.Exists(s.Path) && FileOwnedBy(s.Path, hash))
            .Select(s => (Strm: s, Canonical: Canonicalize(s.Path) ?? s.Path))
            .Select(x => (x.Strm, x.Canonical, Root: FindContainingRoot(managedRoots, x.Canonical)))
            .Where(x => x.Root != null)
            .ToList();
        if (found.Count > 0 && !recordedThere)
        {
            // A version sits directly in its item folder; a movie or series owns the top folder below its root.
            var groups = found
                .GroupBy(x => entry.IsAlternate ? Path.GetDirectoryName(x.Canonical)! : ItemFolderOf(x.Root!.Dir, x.Canonical), PathComparer)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .ToList();
            var newDir = groups[0].Key;
            if (FindContainingRoot(managedRoots, newDir) is { } newRoot && PathEquals(newRoot.Dir, newDir) && !entry.IsAlternate)
            {
                // Loose in a root: not a folder of its own to follow.
                problem = "The torrent's files lie loose in a library folder; nothing is written.";
                return null;
            }

            var moved = entry.Clone();
            moved.Dir = newDir;
            moved.FolderGoneUtc = null;
            moved.PurgedUtc = null;
            moved.Category = GetCategoryNameForPath(newDir, categoryRoots) ?? moved.Category;
            moved.Files.Clear();
            foreach (var x in groups[0].OrderBy(x => x.Canonical, StringComparer.Ordinal))
            {
                moved.Files.TryAdd(x.Strm.FileIndex!.Value.ToString(CultureInfo.InvariantCulture), moved.Record(x.Canonical));
            }

            if (moved.IsAlternate)
            {
                moved.StrmPath = groups[0].First().Canonical;
            }

            _manifest.Set(hash, moved);
            _logger.LogInformation("The files of torrent {Hash} moved from {Old} to {New}; its placement follows them", hash, entry.Dir, newDir);
            return moved;
        }

        if (!insideRoots && recordedThere)
        {
            // The files are where they were, but that place is no longer a library folder (settings changed): left alone.
            problem = "The torrent's folder is outside the configured category folders and Jellyfin libraries.";
            WarnRootOnce("outside|" + hash, "The folder {Dir} of torrent {Hash} is no longer inside a category folder or library; it is left alone", dir, hash);
            return null;
        }

        if (!dirExists && entry.PurgedUtc != null && entry.FolderGoneUtc == null && insideRoots)
        {
            // The plugin itself removed the files (a confirmed orphan purge) and the torrent is listed again: it is put
            // back as it was, folder included. A folder deleted by hand is never put back this way.
            return entry;
        }

        if (!dirExists)
        {
            // Deleted by hand (folder and files): nothing is put back, nothing is placed anew, also after the torrent was
            // briefly missing from a TorrServer list.
            if (entry.FolderGoneUtc == null)
            {
                entry.FolderGoneUtc = DateTime.UtcNow;
                _manifest.Set(hash, entry);
            }

            problem = FolderGoneMessage;
            WarnRootOnce("gone|" + hash, "The folder {Dir} of torrent {Hash} is gone and its files are nowhere in the library; nothing is written (delete the torrent in the plugin to remove it)", dir, hash);
            return null;
        }

        // The folder is there but its files were deleted by hand: they are put back where they were.
        return entry;
    }

    // An unreadable folder that may hold the item being placed: one that overlaps its planned folder, or an item folder of
    // the category with the same title (its files are unseen). Null when there is none.
    private static string? UnreadableItemFolderFor(LibraryIndexSnapshot snapshot, string categoryDir, string itemDir, string cleanTitle, string? originalTitle)
    {
        var titles = new[] { cleanTitle, originalTitle, TitleCleaner.GetEnglishOrLatinTitle(cleanTitle, originalTitle) }
            .Select(TitleNormalizer.Compact).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        foreach (var error in snapshot.ReadErrors)
        {
            if (IsInsideOrEqual(itemDir, error) || IsInsideOrEqual(error, itemDir))
            {
                return error;
            }

            if (!IsInsideOrEqual(categoryDir, error) || PathEquals(categoryDir, error))
            {
                continue;
            }

            var itemFolder = ItemFolderOf(categoryDir, error);
            var (folderTitle, _, _) = TitleCleaner.CleanTitleAndExtractYear(Path.GetFileName(itemFolder));
            if (titles.Contains(TitleNormalizer.Compact(folderTitle)))
            {
                return error;
            }
        }

        return null;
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
        var placed = await KeepFilesInPlaceAsync(entry, hash, videoFiles, snapshot, streamBase, tx, ct, allFiles: files, plan: () =>
        {
            var fileTitle = TitleCleaner.GetEnglishOrLatinTitle(cleanTitle, originalTitle);
            return isShow
                ? LayoutPlanner.PlanShowEpisodes(config, dir, LayoutPlanner.ShowTokens(fileTitle, originalTitle, extractedYear, rawTitle), videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash), seasonMap: FittingSeasonMap(entry.SeasonMap, videoFiles, hash))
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
                await WriteMovieNfoAsync(tx, dir, cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, createOnly: false, ct,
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
    /// A planned path never takes over another file of the same torrent (review: a changed numbering order must not
    /// move an episode's item to another file): such a file gets a free name next to it instead.
    /// When TorrServer numbers the torrent's files differently than when they were placed, every .strm follows its
    /// file by the file's path inside the torrent. Records the result in <paramref name="entry"/> and returns every .strm
    /// in place.
    /// </summary>
    private async Task<List<string>> KeepFilesInPlaceAsync(
        ManifestEntry entry,
        string hash,
        IReadOnlyList<TorrTorrentFile> videoFiles,
        LibraryIndexSnapshot snapshot,
        string streamBase,
        FileTransaction tx,
        CancellationToken ct,
        Func<List<PlannedStrm>> plan,
        IReadOnlyList<TorrTorrentFile>? allFiles = null)
    {
        FollowRenumbering(entry, hash, allFiles ?? videoFiles);

        var placed = new List<string>();
        List<PlannedStrm>? planned = null;
        var onDisk = snapshot.FilesOf(hash);

        // Every path some file of this torrent already plays (recorded or found): never a target for another file.
        var claimed = new Dictionary<string, string>(PathComparer);
        foreach (var (key, recorded) in entry.Files)
        {
            claimed.TryAdd(Canonicalize(entry.ResolveFile(recorded)) ?? recorded, key);
        }

        foreach (var strm in onDisk.Where(s => s.FileIndex != null))
        {
            claimed.TryAdd(Canonicalize(strm.Path) ?? strm.Path, strm.FileIndex!.Value.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var videoFile in videoFiles.OrderBy(f => f.Id))
        {
            ct.ThrowIfCancellationRequested();
            var key = videoFile.Id.ToString(CultureInfo.InvariantCulture);
            var url = LayoutPlanner.StreamUrl(streamBase, hash, videoFile.Id);
            string? target = null;

            if (entry.Files.TryGetValue(key, out var recorded))
            {
                var path = entry.ResolveFile(recorded);
                if (File.Exists(path) && !IsTakenByAnotherTorrent(path, hash))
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
                    else if (!File.Exists(path) && Directory.Exists(entry.Dir))
                    {
                        // Gone: put back where it was (only inside the item folder that is still there).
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

                target = FreePathFor(target, key, claimed, hash, videoFile.Id);
            }

            // A planned target is free by FreePathFor: new, a placeholder or empty leftover, the file of a torrent being
            // replaced, or this very file. Never another file of this torrent.
            await tx.WriteTextIfChangedAsync(target, url, ct);

            claimed[Canonicalize(target) ?? target] = key;
            entry.Files[key] = entry.Record(target);
            entry.Sources[key] = videoFile.Path;
            placed.Add(target);
        }

        return placed;
    }

    // A planned path that no other file of the torrent plays and that holds nothing else; otherwise the next free
    // "[fileId]" / "[hash8-fileId]" name next to it.
    private string FreePathFor(string planned, string key, IReadOnlyDictionary<string, string> claimed, string hash, int fileId)
    {
        bool Free(string candidate)
        {
            var canonical = Canonicalize(candidate) ?? candidate;
            if (claimed.TryGetValue(canonical, out var owner) && owner != key)
            {
                return false;
            }

            if (!File.Exists(candidate))
            {
                return true;
            }

            if (FileOwnedBy(candidate, hash))
            {
                // This torrent's own file: free only when it already plays this very file.
                return TryReadStrmText(candidate)?.Contains("index=" + fileId.ToString(CultureInfo.InvariantCulture) + "&", StringComparison.Ordinal) == true;
            }

            // Another torrent's file is free only when that torrent is being replaced; a placeholder or an empty
            // leftover is free too (see IsTakenByAnotherTorrent).
            return !IsTakenByAnotherTorrent(candidate, hash);
        }

        if (Free(planned))
        {
            return planned;
        }

        foreach (var suffix in new[] { $" [{fileId}]", $" [{hash[..8]}-{fileId}]" })
        {
            var candidate = Path.Combine(Path.GetDirectoryName(planned)!, LayoutPlanner.InsertBeforeExtension(Path.GetFileName(planned), suffix));
            if (Free(candidate))
            {
                _logger.LogWarning("'{Name}' is already another file of torrent {Hash}; file {FileId} gets '{Chosen}'", Path.GetFileName(planned), hash, fileId, Path.GetFileName(candidate));
                return candidate;
            }
        }

        throw new IOException($"No free name for file {fileId} of torrent {hash} next to {planned}");
    }

    // TorrServer may number a torrent's files differently than when they were placed (another version, another
    // engine): each recorded .strm then follows its file by the file's path inside the torrent.
    private void FollowRenumbering(ManifestEntry entry, string hash, IReadOnlyList<TorrTorrentFile> files)
    {
        if (entry.Sources.Count == 0 || files.Count == 0)
        {
            return;
        }

        var idByPath = files.GroupBy(f => f.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Id.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal);
        var pathById = files.GroupBy(f => f.Id).ToDictionary(g => g.Key.ToString(CultureInfo.InvariantCulture), g => g.First().Path, StringComparer.Ordinal);
        var changed = new List<string>();
        var newFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var newSources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, recorded) in entry.Files)
        {
            if (entry.Sources.TryGetValue(key, out var source) &&
                (!pathById.TryGetValue(key, out var now) || !string.Equals(now, source, StringComparison.Ordinal)) &&
                idByPath.TryGetValue(source, out var newKey))
            {
                changed.Add($"{key}→{newKey}");
                newFiles[newKey] = recorded;
                newSources[newKey] = source;
            }
            else if (!newFiles.ContainsKey(key))
            {
                newFiles[key] = recorded;
                if (entry.Sources.TryGetValue(key, out var kept))
                {
                    newSources[key] = kept;
                }
            }
        }

        if (changed.Count == 0)
        {
            return;
        }

        entry.Files = newFiles;
        entry.Sources = newSources;
        _logger.LogWarning("TorrServer numbers the files of torrent {Hash} differently now ({Changes}); each .strm follows its file", hash, string.Join(", ", changed.Take(10)));
        Notice($"torrent {hash}: TorrServer renumbered {changed.Count} file(s); the .strm files follow their files");
    }

    // The season map of a torrent if it fits its files (see LayoutPlanner.TryNormalizeSeasonMap); otherwise the files'
    // own numbers, with a warning.
    private Dictionary<int, int>? FittingSeasonMap(IReadOnlyDictionary<int, int>? seasonMap, IEnumerable<TorrTorrentFile> videoFiles, string hash)
    {
        if (seasonMap == null)
        {
            return null;
        }

        if (LayoutPlanner.TryNormalizeSeasonMap(seasonMap, LayoutPlanner.EpisodesOf(videoFiles.Select(f => f.Path)).Select(e => e.Season), out var map, out var error))
        {
            return map;
        }

        _logger.LogWarning("The season map of torrent {Hash} does not fit its files ({Reason}); its own season numbers are used", hash, error);
        return null;
    }

    // The ids a torrent's previous placement knew: its manifest entry's, completed from the id NFO (movie.nfo,
    // tvshow.nfo) of its old item folder; a folder that is a category or library root has no NFO of its own.
    private static (int? Tmdb, string? Imdb, int? Tvdb) PreviousIds(ManifestEntry previous, LibraryIndexSnapshot snapshot, IReadOnlyList<CategoryRoot> managedRoots)
    {
        int? tmdb = previous.TmdbId is > 0 ? previous.TmdbId : null;
        var imdb = NormalizeImdbId(previous.ImdbId);
        int? tvdb = previous.TvdbId is > 0 ? previous.TvdbId : null;
        var dir = Canonicalize(previous.Dir);
        if (dir == null || managedRoots.Any(r => PathEquals(r.Dir, dir)))
        {
            return (tmdb, imdb, tvdb);
        }

        static int? Number(string key) =>
            int.TryParse(key[(key.IndexOf(':') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
        foreach (var nfo in snapshot.Nfos.Where(n => Canonicalize(Path.GetDirectoryName(n.Path)) is { } d && PathEquals(d, dir)))
        {
            foreach (var key in nfo.Keys)
            {
                if (key.StartsWith(LibraryIndex.KeyTmdbMovie, StringComparison.Ordinal) || key.StartsWith(LibraryIndex.KeyTmdbSeries, StringComparison.Ordinal))
                {
                    tmdb ??= Number(key);
                }
                else if (key.StartsWith(LibraryIndex.KeyTvdb, StringComparison.Ordinal))
                {
                    tvdb ??= Number(key);
                }
                else if (key.StartsWith("tt", StringComparison.Ordinal))
                {
                    imdb ??= key;
                }
            }
        }

        return (tmdb, imdb, tvdb);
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
        bool relayout,
        string addedBy,
        StrmSyncResult result,
        FileTransaction tx,
        CancellationToken ct)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var rawTitle = !string.IsNullOrWhiteSpace(customTitle) ? customTitle : previous?.Title ?? torrent.Title ?? string.Empty;
        var (cleanTitle, originalTitle, extractedYear) = TitleCleaner.CleanTitleAndExtractYear(rawTitle);

        // A torrent placed again (a relayout, a stand-in that got its files) keeps the ids its previous placement knew,
        // for routing, its manifest entry and its NFO: without them a "change category" would leave the movie or series
        // unidentified in its new folder (and, on 10.10 and 12.4, without the keys Jellyfin keeps watched state by).
        int? tvdbId = null;
        if (previous != null)
        {
            var known = PreviousIds(previous, snapshot, managedRoots);
            tmdbId = tmdbId is > 0 ? tmdbId : known.Tmdb;
            imdbId = NormalizeImdbId(imdbId) ?? known.Imdb;
            tvdbId = known.Tvdb;
        }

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

        // One series, one folder: a release of a series already in the library goes into that series' folder.
        if (isShow)
        {
            var existingSeries = TryResolveCategoryRoot(chosenCat, out var routeRoot)
                ? FindSeriesFolderFor(hash, cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, null, managedRoots, routeRoot)
                : null;
            if (existingSeries != null && (previous == null || !PathEquals(Canonicalize(previous.Dir) ?? previous.Dir, existingSeries)))
            {
                var seriesRoot = FindContainingRoot(managedRoots, existingSeries);
                if (seriesRoot != null && _roots.IsAvailable(seriesRoot.Dir, out _) && !snapshot.HasReadErrorsUnder(existingSeries))
                {
                    return await PlaceIntoSeriesAsync(existingSeries, previous, torrent, hash, rawTitle, tmdbId, imdbId, roots, managedRoots, snapshot,
                        replacePrevious: relayout || previous?.Stub == true, addedBy, result, tx, ct);
                }
            }
        }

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
            plan = LayoutPlanner.PlanShowEpisodes(config, itemDir, showTokens, videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash), warnings, FittingSeasonMap(previous?.SeasonMap, videoFiles, hash));
        }
        else
        {
            var tokens = LayoutPlanner.MovieTokens(fileTitle, originalTitle, extractedYear, rawTitle);
            var folderName = LayoutPlanner.MovieFolderName(config, tokens, rawTitle, fileTitle, extractedYear, hash);
            itemDir = Path.Combine(categoryDir, folderName);
            plan = LayoutPlanner.PlanMovieFiles(config, itemDir, folderName, tokens, rawTitle, videoFiles, hash, streamBase, p => IsTakenByAnotherTorrent(p, hash), warnings);
        }

        if (UnreadableItemFolderFor(snapshot, categoryDir, itemDir, cleanTitle, originalTitle) is { } unreadable)
        {
            // What cannot be read may hold this very item: placing it now could make a second copy.
            result.ErrorMessage = $"The folder '{unreadable}' cannot be read; '{Path.GetFileName(itemDir)}' is placed once it can.";
            return result;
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
            TvdbId = tvdbId,
            SeasonMap = previous?.SeasonMap,
            AddedBy = previous?.AddedBy ?? addedBy,
            AddedUtc = previous?.AddedUtc ?? DateTime.UtcNow
        };

        foreach (var file in plan)
        {
            ct.ThrowIfCancellationRequested();
            await tx.WriteTextIfChangedAsync(file.Path, file.StreamUrl, ct);
            var key = file.FileId.ToString(CultureInfo.InvariantCulture);
            entry.Files[key] = entry.Record(file.Path);
            var source = videoFiles.FirstOrDefault(v => v.Id == file.FileId)?.Path;
            if (!isStub && source != null)
            {
                entry.Sources[key] = source;
            }

            result.CreatedStrmFiles.Add(file.Path);
        }

        if (isShow)
        {
            if (tx.HasChanges)
            {
                // Real episodes took the place of a series placeholder in this folder (if there is one).
                RemoveSeriesPlaceholders(itemDir, categoryDir, tx);
            }

            await WriteShowNfoAsync(tx, itemDir, cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, ct, tvdbId);
        }
        else
        {
            if (videoFiles.Count == 1)
            {
                // Movie NFO (so Jellyfin matches reliably), with the probed stream details when they are written at all:
                // the probe writes them into this same file, and leaving them out here would rewrite it on every sync.
                // A collection gets one NFO per movie instead.
                await WriteMovieNfoAsync(tx, itemDir, cleanTitle, originalTitle, extractedYear, tmdbId, imdbId, createOnly: false, ct,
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
        if (!isStub && result.CreatedStrmFiles.Count > 0 && previous != null && (relayout || previous.Stub))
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
