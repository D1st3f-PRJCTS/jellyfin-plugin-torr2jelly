using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public partial class StrmEngine
{
    /// <summary>
    /// Rewrites the stream address of every .strm in the category folders, and of the files the manifest records in
    /// other Jellyfin libraries (see <see cref="StreamBaseScope"/>; a library file the manifest does not know, such as
    /// one of another tool or an orphan left after a purge, keeps its address), that starts with one of
    /// <paramref name="oldBases"/>: "{old}/stream?...link={hash}..." and "{old}/t2j-placeholder?..." become the same
    /// line under <paramref name="newBase"/>. Only the prefix changes (hash, file index and the rest of the line stay);
    /// any other .strm is left alone. Runs under the engine lock, so no sync can write an old address after it, and each
    /// file is replaced atomically through a transaction (the index and the manifest stay in step; Jellyfin is told
    /// which folders changed). Idempotent: running it again rewrites nothing. A file that cannot be written is skipped
    /// and counted in the log; the next run tries it again. Returns the number of files rewritten.
    /// </summary>
    public async Task<int> RewriteStreamBaseAsync(IReadOnlyCollection<string> oldBases, string newBase, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(oldBases);
        var target = (newBase ?? string.Empty).Trim().TrimEnd('/');
        var sources = oldBases.Select(b => (b ?? string.Empty).Trim().TrimEnd('/'))
            .Where(b => b.Length > 0 && !string.Equals(b, target, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (target.Length == 0 || sources.Count == 0)
        {
            return 0;
        }

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            var roots = GetManagedRoots();
            var snapshot = RebuildIndex(roots);
            var scope = StreamBaseScope(roots);
            var rewritten = 0;
            var skipped = 0;
            using var tx = BeginTransaction("rewrite stream base");
            // The same torrent files under a new address: nothing new to probe (StrmFilesWritten stays quiet).
            tx.QuietStrmWrites = true;
            foreach (var strm in snapshot.AllStrms.Where(s => (s.Hash != null || s.IsPlaceholder) && scope.Includes(s.Path)).OrderBy(s => s.Path, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var text = TryReadStrmText(strm.Path);
                if (text == null)
                {
                    continue;
                }

                var replaced = ReplaceStreamBase(text, sources, target);
                if (replaced == null)
                {
                    continue;
                }

                try
                {
                    if (await tx.WriteTextIfChangedAsync(strm.Path, replaced, ct))
                    {
                        rewritten++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped++;
                    _logger.LogWarning("Could not rewrite the stream address in {File} ({Type})", strm.Path, ex.GetType().Name);
                }
            }

            Complete(tx, roots);
            _logger.LogInformation("Stream address changed to {Base}: {Count} .strm file(s) rewritten, {Skipped} skipped", Daemon.TorrServerDaemonManager.RedactUrl(target), rewritten, skipped);
            return rewritten;
        }
        finally
        {
            _lock.Release();
        }
    }

    // The text with the prefix of its first non-empty line replaced, or null when that line has none of the old bases.
    internal static string? ReplaceStreamBase(string text, IReadOnlyList<string> oldBases, string newBase)
    {
        var start = 0;
        while (start < text.Length && (text[start] == '\uFEFF' || char.IsWhiteSpace(text[start])))
        {
            start++;
        }

        var lineEnd = text.IndexOfAny(new[] { '\r', '\n' }, start);
        var line = lineEnd < 0 ? text[start..] : text[start..lineEnd];
        foreach (var old in oldBases)
        {
            var isStream = line.StartsWith(old + "/stream?", StringComparison.OrdinalIgnoreCase) && TorrentHash.TryExtractFromStrm(line, out _);
            var isPlaceholder = line.StartsWith(old + "/" + PlaceholderMarker + "?", StringComparison.OrdinalIgnoreCase);
            if (isStream || isPlaceholder)
            {
                return text[..start] + newBase + line[old.Length..] + (lineEnd < 0 ? string.Empty : text[lineEnd..]);
            }
        }

        return null;
    }

    private const int MaxNfoBytes = 1024 * 1024;

    /// <summary>
    /// True when <paramref name="folder"/> lies inside a category folder and holds a placeholder .strm of the plugin
    /// (the marker and no torrent), directly or in a folder right below it.
    /// </summary>
    private static bool HoldsPlaceholder(string folder, IReadOnlyList<CategoryRoot> categoryRoots)
    {
        if (FindContainingRoot(categoryRoots, folder) == null || categoryRoots.Any(r => PathEquals(r.Dir, folder)))
        {
            return false;
        }

        try
        {
            return Directory.EnumerateFiles(folder, "*.strm", SearchOption.TopDirectoryOnly).Any(IsPlaceholderStrmFile) ||
                Directory.EnumerateDirectories(folder).Any(sub => Directory.EnumerateFiles(sub, "*.strm", SearchOption.TopDirectoryOnly).Any(IsPlaceholderStrmFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Changes one .nfo of the library under the engine lock, through a transaction (atomic, taken back on failure,
    /// index and Jellyfin notified): <paramref name="transform"/> gets the current text (null when the file does not
    /// exist) and returns the new text, or null to leave it as it is. The file must be an .nfo inside a category folder
    /// or a Jellyfin library. For writers of metadata such as runtime and stream details (ffprobe). Returns true when
    /// the file was written.
    /// </summary>
    public async Task<bool> UpdateNfoAsync(string nfoPath, Func<string?, string?> transform, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        var path = Canonicalize(nfoPath);
        if (path == null || !string.Equals(Path.GetExtension(path), ".nfo", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            var roots = GetManagedRoots();
            var root = FindContainingRoot(roots, path);
            var folder = Path.GetDirectoryName(path);
            if (root == null || string.IsNullOrEmpty(folder))
            {
                _logger.LogWarning("Not writing {File}: it is outside the category folders and Jellyfin libraries", path);
                return false;
            }

            if (!_roots.IsAvailable(root.Dir, out _) || !Directory.Exists(folder))
            {
                // Never a folder of its own: the item must be there.
                return false;
            }

            // Only folders of the plugin's own items: the folder (or a season folder below it) of a torrent the manifest
            // records, or the folder of one of its .strm files.
            var canonicalFolder = Canonicalize(folder) ?? folder;
            var ours = _manifest.Snapshot().Values.Any(e =>
            {
                var dir = Canonicalize(e.Dir) ?? e.Dir;
                // An entry whose folder is a root itself (files loose in it) owns only the folders its files are in.
                var dirIsRoot = roots.Any(r => PathEquals(r.Dir, dir));
                return (!dirIsRoot && IsInsideOrEqual(dir, canonicalFolder)) ||
                    e.AllFiles().Any(f => PathEquals(Canonicalize(Path.GetDirectoryName(f)) ?? string.Empty, canonicalFolder));
            });
            // Or the folder of one of the plugin's placeholders inside a category folder: a placeholder has no torrent and
            // so no manifest entry. A series placeholder keeps its episode one folder down ("Season 01/...").
            ours = ours || HoldsPlaceholder(canonicalFolder, GetCategoryRoots());
            if (!ours)
            {
                _logger.LogWarning("Not writing {File}: the folder holds no item of the plugin", path);
                return false;
            }

            if (File.Exists(path) && new FileInfo(path).Length > MaxNfoBytes)
            {
                _logger.LogWarning("Not writing {File}: it is larger than an .nfo should be", path);
                return false;
            }

            var current = File.Exists(path) ? LibraryIndex.ReadText(path, MaxNfoBytes) : null;
            var next = transform(current);
            if (next == null || string.Equals(next, current, StringComparison.Ordinal))
            {
                return false;
            }

            using var tx = BeginTransaction("update nfo");
            var written = await tx.WriteTextIfChangedAsync(path, next, ct);
            Complete(tx, roots);
            return written;
        }
        finally
        {
            _lock.Release();
        }
    }
}
