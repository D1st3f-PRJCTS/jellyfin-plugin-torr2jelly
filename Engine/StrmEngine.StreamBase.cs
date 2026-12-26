using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>What a change of the stream base concerns, read fresh from disk (see <see cref="StrmEngine.ScanStreamBaseAsync"/>).</summary>
/// <param name="Hashes">The torrents the library's .strm files point at.</param>
/// <param name="OnOldBase">.strm files that still start with one of the old bases (what a rewrite would change).</param>
/// <param name="ReadErrors">Folders of the scope that could not be read in full: their files are neither counted nor rewritten.</param>
public sealed record StreamBaseScan(IReadOnlyCollection<string> Hashes, int OnOldBase, int ReadErrors);

public partial class StrmEngine
{
    /// <summary>
    /// The .strm files a change of the stream base may touch: everything under a category folder (the plugin's own
    /// folders, orphans included), and outside them only the files the library manifest records (versions and series
    /// releases the plugin wrote into other Jellyfin libraries). A .strm another tool wrote into a library, even one on
    /// the same TorrServer address, is never touched.
    /// </summary>
    private sealed class StreamBaseScopeSet
    {
        private readonly List<string> _categories;
        private readonly HashSet<string> _recorded;

        public StreamBaseScopeSet(List<string> categories, HashSet<string> recorded)
        {
            _categories = categories;
            _recorded = recorded;
        }

        public bool Includes(string path) =>
            _categories.Any(dir => IsInsideOrEqual(dir, path)) || _recorded.Contains(RootPolicy.Canonicalize(path) ?? path);

        /// <summary>
        /// Whether a folder that could not be read hides files of the scope: it lies in or above a category folder, or
        /// holds a file the manifest records. An unreadable folder of another tool's library does not.
        /// </summary>
        public bool Concerns(string unreadableDir)
        {
            var dir = RootPolicy.Canonicalize(unreadableDir) ?? unreadableDir;
            return _categories.Any(c => IsInsideOrEqual(c, dir) || IsInsideOrEqual(dir, c)) ||
                   _recorded.Any(file => IsInsideOrEqual(dir, file));
        }
    }

    private StreamBaseScopeSet StreamBaseScope(IReadOnlyList<CategoryRoot> roots)
    {
        var categories = roots.Where(r => r.Name != LibraryRootName).Select(r => r.Dir).ToList();
        var recorded = new HashSet<string>(PathComparer);
        foreach (var entry in _manifest.Snapshot().Values)
        {
            foreach (var file in entry.AllFiles())
            {
                recorded.Add(RootPolicy.Canonicalize(file) ?? file);
            }

            if (!string.IsNullOrEmpty(entry.StrmPath))
            {
                recorded.Add(RootPolicy.Canonicalize(entry.StrmPath) ?? entry.StrmPath);
            }
        }

        return new StreamBaseScopeSet(categories, recorded);
    }

    /// <summary>
    /// The torrents of the library and the .strm files still on one of <paramref name="oldBases"/>, over exactly the set
    /// <see cref="RewriteStreamBaseAsync"/> works on (see <see cref="StreamBaseScope"/>), read fresh from disk under the
    /// engine lock. Changes nothing. The switch between the external TorrServer and the embedded engine uses it to count
    /// missing torrents, to preview the rewrite and to tell whether a pass left anything behind. Only folders that hide
    /// files of the scope count as read errors.
    /// </summary>
    public async Task<StreamBaseScan> ScanStreamBaseAsync(IReadOnlyCollection<string> oldBases, string newBase, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(oldBases);
        var target = (newBase ?? string.Empty).Trim().TrimEnd('/');
        var sources = oldBases.Select(b => (b ?? string.Empty).Trim().TrimEnd('/'))
            .Where(b => b.Length > 0 && !string.Equals(b, target, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        await _lock.WaitAsync(ct);
        try
        {
            EnsureRecovered();
            var roots = GetManagedRoots();
            var snapshot = RebuildIndex(roots);
            var scope = StreamBaseScope(roots);
            var concerned = snapshot.AllStrms.Where(s => (s.Hash != null || s.IsPlaceholder) && scope.Includes(s.Path)).ToList();
            var onOldBase = 0;
            if (target.Length > 0 && sources.Count > 0)
            {
                foreach (var strm in concerned)
                {
                    ct.ThrowIfCancellationRequested();
                    var text = TryReadStrmText(strm.Path);
                    if (text != null && ReplaceStreamBase(text, sources, target) != null)
                    {
                        onOldBase++;
                    }
                }
            }

            var hashes = concerned.Where(s => s.Hash != null).Select(s => TorrentHash.Normalize(s.Hash!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new StreamBaseScan(hashes, onOldBase, snapshot.ReadErrors.Count(scope.Concerns));
        }
        finally
        {
            _lock.Release();
        }
    }
}
