using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public partial class StrmEngine
{
    // ------------------------------------------------------------------------------------------------------------
    // Deleting: cleanup, orphans, per-torrent and per-stream deletes. Every delete is limited to .strm files whose
    // parsed hash matches, their sidecar .nfo, and directories strictly inside a root; every delete goes through a
    // FileTransaction, so a failure (or cancellation) halfway puts back what was deleted.
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Removes the .strm files (and sidecar .nfo) of <paramref name="torrentHash"/> in the category folders that are not
    /// in <paramref name="activeStrmFiles"/>. Never touches a registered alternate stream or any other torrent's files.
    /// </summary>
    public async Task CleanupObsoleteFilesForTorrentAsync(
        string torrentHash,
        List<string> activeStrmFiles,
        CancellationToken cancellationToken = default)
    {
        var hash = TorrentHash.Normalize(torrentHash ?? string.Empty);
        if (!TorrentHash.IsValid(hash))
        {
            _logger.LogWarning("Refusing to clean up files for an invalid torrent hash: '{Hash}'", Truncate(torrentHash, 64));
            return;
        }

        var active = activeStrmFiles ?? new List<string>();
        if (active.Count == 0)
        {
            // Nothing to compare against: deleting now would remove the torrent's last .strm.
            return;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            EnsureRecovered();
            if (_manifest.TryGet(hash, out var entry) && (entry.IsAlternate || entry.IsSeries) && Directory.Exists(entry.Dir))
            {
                return;
            }

            var roots = GetCategoryRoots();
            using var tx = BeginTransaction("cleanup " + hash);
            var keep = new HashSet<string>(active.Select(p => Canonicalize(p) ?? p), PathComparer);
            var affected = new HashSet<string>(PathComparer);
            foreach (var strm in Index().FilesOf(hash))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var canonical = Canonicalize(strm.Path) ?? strm.Path;
                if (keep.Contains(canonical) || !IsInsideAnyRoot(roots, canonical) || !FileOwnedBy(canonical, hash))
                {
                    continue;
                }

                _logger.LogInformation("Deleting obsolete .strm duplicate for torrent {Hash}: {File}", hash, canonical);
                if (DeleteStrmWithSidecar(canonical, tx))
                {
                    affected.Add(Path.GetDirectoryName(canonical)!);
                    ForgetRecordedFile(hash, canonical);
                }
            }

            foreach (var dir in affected)
            {
                PruneEmptyDirectories(dir, tx, roots);
            }

            Complete(tx, roots);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while cleaning up obsolete files for torrent {Hash}", hash);
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static bool IsOverThreshold(int files, int libraryFiles)
        => files > OrphanPurgeMaxFiles || (long)files * 100 > (long)libraryFiles * OrphanPurgeMaxPercent;

    // The dry run of the orphan clean-up on the category folders (as the library index has them).
    private OrphanPlan PlanOrphansCore(
        LibraryIndexSnapshot snapshot,
        IReadOnlyList<TorrTorrent> torrents,
        IReadOnlyList<CategoryRoot> roots)
    {
        var plan = new OrphanPlan();
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var torrent in torrents)
        {
            var hash = TorrentHash.Normalize(torrent?.Hash ?? string.Empty);
            if (TorrentHash.IsValid(hash))
            {
                active.Add(hash);
            }
        }

        plan.ServerTorrents = active.Count;
        var library = snapshot.Hashes
            .Where(TorrentHash.IsValid)
            .Select(h => (Hash: h, Paths: snapshot.FilesOf(h).Select(s => s.Path).Where(p => IsInsideAnyRoot(roots, p)).ToList()))
            .Where(x => x.Paths.Count > 0)
            .ToList();
        plan.LibraryTorrents = library.Count;
        plan.LibraryFiles = library.Sum(p => p.Paths.Count);
        var orphans = library.Where(p => !active.Contains(p.Hash)).ToList();
        plan.OrphanTorrents = orphans.Count;

        if (active.Count == 0)
        {
            plan.Refused = OrphanPlan.RefusedServerEmpty;
            return plan;
        }

        if (plan.LibraryTorrents >= ServerMismatchMinTorrents &&
            (long)plan.OrphanTorrents * 100 > (long)plan.LibraryTorrents * ServerMismatchPercent)
        {
            plan.Refused = OrphanPlan.RefusedServerMismatch;
            return plan;
        }

        var now = DateTime.UtcNow;
        foreach (var (hash, paths) in orphans)
        {
            foreach (var file in paths)
            {
                if (!File.Exists(file) || !FileOwnedBy(file, hash))
                {
                    continue;
                }

                try
                {
                    if (now - File.GetLastWriteTimeUtc(file) < OrphanGracePeriod)
                    {
                        continue;
                    }
                }
                catch (Exception)
                {
                    continue;
                }

                plan.Files.Add(new OrphanFile { Hash = hash, Path = file });
            }
        }

        plan.Files = plan.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        plan.OverThreshold = IsOverThreshold(plan.Files.Count, plan.LibraryFiles);
        return plan;
    }

    // Deletes the given orphan files (re-checked: inside a root, still owned by the hash) with their sidecar .nfo and
    // prunes emptied folders, in one transaction. The torrents' placements stay in the manifest (see MarkGone).
    private int DeleteOrphanFiles(IReadOnlyList<OrphanFile> files, IReadOnlyList<CategoryRoot> roots, CancellationToken ct)
    {
        var deleted = 0;
        var affectedDirs = new HashSet<string>(PathComparer);

        using var tx = BeginTransaction("purge orphans");
        foreach (var orphan in files)
        {
            ct.ThrowIfCancellationRequested();

            var file = orphan.Path;
            if (!TorrentHash.IsValid(orphan.Hash) || !File.Exists(file) || !IsInsideAnyRoot(roots, file) || !FileOwnedBy(file, orphan.Hash))
            {
                continue;
            }

            if (DeleteStrmWithSidecar(file, tx))
            {
                deleted++;
                _logger.LogInformation("Purged orphaned .strm file for deleted torrent {Hash}: {File}", orphan.Hash, file);
                var parentDir = Path.GetDirectoryName(file);
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    affectedDirs.Add(parentDir);
                }
            }
        }

        foreach (var dir in affectedDirs)
        {
            PruneEmptyDirectories(dir, tx, roots);
        }

        Complete(tx, roots);
        return deleted;
    }

    /// <summary>
    /// Deletes every .strm whose parsed hash equals <paramref name="hash"/> in all category roots and Jellyfin
    /// library roots (an explicit, hash-targeted action, so files outside the category folders go too), plus its
    /// sidecar .nfo (never movie.nfo / tvshow.nfo / season.nfo), prunes the directories this empties (never the
    /// containing root itself or anything above it), and forgets the torrent's placement. Returns the number of
    /// .strm files deleted; an invalid hash deletes nothing.
    /// </summary>
    public async Task<int> DeleteTorrentFilesAsync(string hash, CancellationToken ct = default)
    {
        var normalized = TorrentHash.Normalize(hash ?? string.Empty);
        if (!TorrentHash.IsValid(normalized))
        {
            _logger.LogWarning("Refusing to delete files for an invalid torrent hash: '{Hash}'", Truncate(hash, 64));
            return 0;
        }

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            var roots = GetManagedRoots();
            var candidates = new HashSet<string>(PathComparer);
            foreach (var strm in Index(roots).FilesOf(normalized))
            {
                candidates.Add(strm.Path);
            }

            if (_manifest.TryGet(normalized, out var entry))
            {
                foreach (var recorded in entry.AllFiles())
                {
                    candidates.Add(Canonicalize(recorded) ?? recorded);
                }
            }

            var deleted = 0;
            var affectedDirs = new HashSet<string>(PathComparer);
            using var tx = BeginTransaction("delete torrent " + normalized);
            foreach (var file in candidates.OrderBy(f => f, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(file) || !IsInsideAnyRoot(roots, file) || !FileOwnedBy(file, normalized))
                {
                    continue;
                }

                if (DeleteStrmWithSidecar(file, tx))
                {
                    deleted++;
                    _logger.LogInformation("Deleted .strm {File} of torrent {Hash}", file, normalized);
                    var parentDir = Path.GetDirectoryName(file);
                    if (!string.IsNullOrWhiteSpace(parentDir))
                    {
                        affectedDirs.Add(parentDir);
                    }
                }
            }

            foreach (var dir in affectedDirs)
            {
                PruneEmptyDirectories(dir, tx, roots);
            }

            _manifest.Remove(normalized);
            Complete(tx, roots);
            return deleted;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Deletes the .strm file and its same-named sidecar .nfo. The caller has already verified ownership.</summary>
    private bool DeleteStrmWithSidecar(string strmFile, FileTransaction tx)
    {
        if (!tx.DeleteFile(strmFile))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(strmFile);
        if (!string.IsNullOrEmpty(dir))
        {
            var nfoName = Path.GetFileNameWithoutExtension(strmFile) + ".nfo";
            var nfoPath = Path.Combine(dir, nfoName);
            if (!SharedNfoNames.Contains(nfoName) && File.Exists(nfoPath))
            {
                tx.DeleteFile(nfoPath);
            }
        }

        return true;
    }

    // Drops a deleted file from the torrent's recorded files.
    private void ForgetRecordedFile(string hash, string path)
    {
        if (!_manifest.TryGet(hash, out var entry))
        {
            return;
        }

        var canonical = Canonicalize(path) ?? path;
        var keys = entry.Files.Where(f => PathEquals(Canonicalize(entry.ResolveFile(f.Value)) ?? f.Value, canonical)).Select(f => f.Key).ToList();
        if (keys.Count == 0)
        {
            return;
        }

        foreach (var key in keys)
        {
            entry.Files.Remove(key);
        }

        _manifest.Set(hash, entry);
    }

    /// <summary>
    /// Walks upward from <paramref name="startDir"/> and deletes directories that hold nothing but disposable
    /// metadata. Stops at, and never deletes, the root (category or library root, whichever the caller passed)
    /// containing <paramref name="startDir"/>; outside every given root it does nothing. Any file that is not
    /// disposable (video, audio, subtitles, .strm, anything unknown) keeps its directory and ends the walk.
    /// </summary>
    private bool PruneEmptyDirectories(string startDir, FileTransaction tx, IReadOnlyList<CategoryRoot>? roots = null)
    {
        roots ??= GetCategoryRoots();

        var current = Canonicalize(startDir);
        if (current == null)
        {
            return false;
        }

        var root = FindContainingRoot(roots, current);
        if (root == null)
        {
            return false;
        }

        var deletedAny = false;
        for (var level = 0; level < MaxPruneLevels; level++)
        {
            // Strictly inside the root: the root itself is never a candidate.
            if (current == null || PathEquals(current, root.Dir) || !IsInsideOrEqual(root.Dir, current))
            {
                break;
            }

            var candidate = current;
            if (Directory.Exists(candidate))
            {
                // Never delete a directory that is, or contains, a root.
                if (roots.Any(r => IsInsideOrEqual(candidate, r.Dir)))
                {
                    break;
                }

                if (!IsDisposableDirectory(candidate, 0) || !TryDeleteDisposableTree(candidate, tx))
                {
                    break;
                }

                deletedAny = true;
                _logger.LogInformation("Deleted empty directory {Dir}", candidate);
            }

            current = Path.GetDirectoryName(candidate);
        }

        return deletedAny;
    }

    private static bool IsDisposableDirectory(string path, int depth)
    {
        if (depth > MaxDisposableDepth)
        {
            return false;
        }

        try
        {
            var directory = new DirectoryInfo(path);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                if (entry is DirectoryInfo sub)
                {
                    if (!IsDisposableDirectory(sub.FullName, depth + 1))
                    {
                        return false;
                    }
                }
                else if (!DisposableExtensions.Contains(entry.Extension) || entry is FileInfo { Length: > FileTransaction.MaxJournaledFileBytes })
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool TryDeleteDisposableTree(string dir, FileTransaction tx)
    {
        try
        {
            DeleteDisposableContents(dir, tx);
            return tx.DeleteEmptyDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete directory {Dir}", dir);
            return false;
        }
    }

    private static void DeleteDisposableContents(string dir, FileTransaction tx)
    {
        foreach (var file in Directory.EnumerateFiles(dir).ToList())
        {
            // A file that appeared after the check and is not disposable stops the delete.
            if (!DisposableExtensions.Contains(Path.GetExtension(file)))
            {
                throw new IOException("Directory contains a file that is not disposable: " + file);
            }

            if (!tx.DeleteFile(file))
            {
                throw new IOException("Could not delete " + file);
            }
        }

        foreach (var sub in Directory.EnumerateDirectories(dir).ToList())
        {
            DeleteDisposableContents(sub, tx);
            if (!tx.DeleteEmptyDirectory(sub))
            {
                throw new IOException("Could not delete " + sub);
            }
        }
    }

    public void NotifyPathChanged(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            TriggerLibraryScan();
            return;
        }

        _notifier.NotifyFolders(new[] { folderPath }, GetManagedRoots());
    }

    public void TriggerLibraryScan()
    {
        try
        {
            _libraryManager.QueueLibraryScan();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to queue library scan");
        }
    }
}
