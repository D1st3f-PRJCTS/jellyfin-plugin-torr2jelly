using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>What a change of the stream base concerns, read fresh from disk (see <see cref="StrmEngine.ScanStreamBaseAsync"/>).</summary>
/// <param name="Hashes">The torrents the library's .strm files point at.</param>
/// <param name="OnOldBase">.strm files that still start with one of the old bases (what a rewrite would change).</param>
/// <param name="ReadErrors">Folders that could not be read in full: their files are neither counted nor rewritten.</param>
public sealed record StreamBaseScan(IReadOnlyCollection<string> Hashes, int OnOldBase, int ReadErrors);

public partial class StrmEngine
{
    /// <summary>
    /// The torrents of the library and the .strm files still on one of <paramref name="oldBases"/>, over exactly the set
    /// <see cref="RewriteStreamBaseAsync"/> works on (every .strm with a torrent hash or a placeholder in the category
    /// folders, and the files the manifest records in other Jellyfin libraries), read fresh from disk under the engine
    /// lock. Changes nothing. The switch between
    /// the external TorrServer and the embedded engine uses it to count missing torrents, to preview the rewrite and to
    /// tell whether a pass left anything behind.
    /// </summary>
    /// <summary>
    /// The .strm files a change of the stream base may touch: everything under a category folder (the plugin's own
    /// folders, orphans included), and outside them only the files the library manifest records (versions and series
    /// releases the plugin wrote into other Jellyfin libraries). A .strm another tool wrote into a library, even one on
    /// the same TorrServer address, is never touched.
    /// </summary>
    private Func<string, bool> StreamBaseScope(IReadOnlyList<CategoryRoot> roots)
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

        return path => categories.Any(dir => IsInsideOrEqual(dir, path)) || recorded.Contains(RootPolicy.Canonicalize(path) ?? path);
    }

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
            var inScope = StreamBaseScope(roots);
            var concerned = snapshot.AllStrms.Where(s => (s.Hash != null || s.IsPlaceholder) && inScope(s.Path)).ToList();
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
            return new StreamBaseScan(hashes, onOldBase, snapshot.ReadErrors.Count);
        }
        finally
        {
            _lock.Release();
        }
    }
}
