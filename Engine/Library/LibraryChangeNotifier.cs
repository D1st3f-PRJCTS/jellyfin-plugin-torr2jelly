using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Tells Jellyfin which folders the plugin just changed, so that new items appear (and removed ones go) without a
/// library scan. <see cref="ILibraryMonitor.ReportFileSystemChanged"/> refreshes the nearest known item of each folder
/// after Jellyfin's own short "library monitor delay" (a few seconds), instead of the 45 seconds the
/// begin/complete pair waits. Works the same in Jellyfin 10.9 to 12.x; if the call is ever missing it falls back to the
/// begin/complete pair, and as a last resort to a library scan.
/// </summary>
internal sealed class LibraryChangeNotifier
{
    private readonly ILibraryMonitor _monitor;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;
    private bool _directCallMissing;

    public LibraryChangeNotifier(ILibraryMonitor monitor, ILibraryManager libraryManager, ILogger logger)
    {
        _monitor = monitor;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Reports the folders (deduplicated; a folder that no longer exists is reported through its nearest existing
    /// parent). <paramref name="roots"/> stops the walk upward: nothing above a root is reported.
    /// </summary>
    public void Notify(IEnumerable<string> directories, IReadOnlyList<CategoryRoot>? roots = null)
    {
        var targets = Reduce(directories, roots);
        foreach (var target in targets)
        {
            Report(target);
        }
    }

    /// <summary>The folders to report: existing, distinct, and none below another one already in the list.</summary>
    internal static List<string> Reduce(IEnumerable<string> directories, IReadOnlyList<CategoryRoot>? roots)
    {
        var existing = new HashSet<string>(RootPolicy.PathComparer);
        foreach (var dir in directories)
        {
            var target = NearestExisting(dir, roots);
            if (target != null)
            {
                existing.Add(target);
            }
        }

        // A changed folder whose parent is reported too adds nothing: Jellyfin refreshes the parent with its children.
        return existing
            .Where(d => !existing.Any(other => !RootPolicy.PathEquals(other, d) && RootPolicy.IsInsideOrEqual(other, d)))
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();
    }

    private static string? NearestExisting(string dir, IReadOnlyList<CategoryRoot>? roots)
    {
        var current = RootPolicy.Canonicalize(dir);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            if (roots != null && roots.Any(r => RootPolicy.PathEquals(r.Dir, current)))
            {
                return null;
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    private void Report(string path)
    {
        if (!_directCallMissing)
        {
            try
            {
                ReportChanged(path);
                _logger.LogInformation("Asked Jellyfin to refresh {Path}", path);
                return;
            }
            catch (MissingMethodException)
            {
                _directCallMissing = true;
                _logger.LogWarning("This Jellyfin version has no ReportFileSystemChanged; using the slower begin/complete notification");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ReportFileSystemChanged failed for {Path}", path);
            }
        }

        try
        {
            _monitor.ReportFileSystemChangeBeginning(path);
            _monitor.ReportFileSystemChangeComplete(path, refreshPath: true);
            _logger.LogInformation("Targeted library change reported to Jellyfin for {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to report the change of {Path} to Jellyfin; queueing a library scan", path);
            try
            {
                _libraryManager.QueueLibraryScan();
            }
            catch (Exception scanEx)
            {
                _logger.LogWarning(scanEx, "Failed to queue a library scan");
            }
        }
    }

    // Kept apart (and never inlined) so that a Jellyfin version without this member fails inside Report's try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReportChanged(string path) => _monitor.ReportFileSystemChanged(path);
}
