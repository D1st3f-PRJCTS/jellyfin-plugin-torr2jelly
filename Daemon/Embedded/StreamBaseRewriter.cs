using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>Outcome of one pass over the .strm files.</summary>
public sealed record StreamBaseRewriteReport(int Scanned, int Rewritten, int Failed, IReadOnlyCollection<string> ChangedDirectories);

/// <summary>
/// Which stream base URLs the .strm files were written with. When the base changes (the backend is switched, the
/// engine port changes) the old one is kept here until a pass over the library found nothing left to rewrite, so an
/// interrupted pass, or a line a sync computed just before the switch, is fixed by the next pass.
/// </summary>
public sealed class StreamBaseHistory
{
    public string Current { get; set; } = string.Empty;

    public List<string> Previous { get; set; } = new();

    /// <summary>A pass is still owed: set by a switch, cleared by a pass that found nothing to rewrite.</summary>
    public bool Pending { get; set; }

    public DateTime? SwitchedUtc { get; set; }

    public DateTime? LastRunUtc { get; set; }

    public int LastRewritten { get; set; }

    public int LastFailed { get; set; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static StreamBaseHistory Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<StreamBaseHistory>(File.ReadAllText(path)) ?? new StreamBaseHistory();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // a broken file only loses the history of old bases; the current one comes from the settings
        }

        return new StreamBaseHistory();
    }

    public void Save(string path)
    {
        EnginePaths.WritePrivateFile(path, JsonSerializer.Serialize(this, Options));
    }

    /// <summary>Records a change of the base: the old one joins the bases still to be rewritten.</summary>
    public void Switch(string oldBase, string newBase, DateTime now)
    {
        var o = StreamBaseRewriter.NormalizeBase(oldBase);
        var n = StreamBaseRewriter.NormalizeBase(newBase);
        Previous.RemoveAll(b => string.Equals(StreamBaseRewriter.NormalizeBase(b), n, StringComparison.OrdinalIgnoreCase));
        if (o.Length > 0 && !string.Equals(o, n, StringComparison.OrdinalIgnoreCase) &&
            !Previous.Any(b => string.Equals(StreamBaseRewriter.NormalizeBase(b), o, StringComparison.OrdinalIgnoreCase)))
        {
            Previous.Add(o);
        }

        // Only a handful of bases ever existed; keep the newest.
        if (Previous.Count > 10)
        {
            Previous.RemoveRange(0, Previous.Count - 10);
        }

        Current = n;
        Pending = Previous.Count > 0;
        SwitchedUtc = now;
    }
}

/// <summary>
/// Rewrites the base URL of the plugin's .strm files after the stream base changed: <c>{old}/stream?link=...</c>
/// becomes <c>{new}/stream?link=...</c>, the hash and file index stay. Only the first significant line of a file is
/// looked at, and only when it starts with a known old base followed by <c>/stream?</c> with a torrent hash, or by
/// the placeholder path. Each file is replaced atomically (temporary file and rename); the pass can be repeated any
/// number of times (a file already on the new base is left alone). Nothing is ever deleted.
/// </summary>
public class StreamBaseRewriter
{
    private const int MaxStrmBytes = 64 * 1024;
    private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

    private static readonly EnumerationOptions StrmEnumeration = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
    };

    private readonly ILogger _logger;
    private readonly ILibraryManager _libraryManager;

    public StreamBaseRewriter(ILogger logger, ILibraryManager libraryManager)
    {
        _logger = logger;
        _libraryManager = libraryManager;
    }

    public static string NormalizeBase(string? value) => (value ?? string.Empty).Trim().TrimEnd('/');

    /// <summary>
    /// The new content of a .strm file (without its BOM), or null when the file does not point at one of
    /// <paramref name="oldBases"/>.
    /// </summary>
    public static string? RewriteContent(string content, IReadOnlyCollection<string> oldBases, string newBase)
    {
        var target = NormalizeBase(newBase);
        if (target.Length == 0)
        {
            return null;
        }

        var bases = oldBases
            .Select(NormalizeBase)
            .Where(b => b.Length > 0 && !string.Equals(b, target, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(b => b.Length)
            .ToList();
        if (bases.Count == 0)
        {
            return null;
        }

        // The first significant line: not blank, not a comment (Jellyfin skips both, see its .strm reader).
        var start = 0;
        while (start < content.Length)
        {
            var end = content.IndexOf('\n', start);
            var lineEnd = end < 0 ? content.Length : end;
            var line = content[start..lineEnd];
            var leading = line.Length - line.TrimStart().Length;
            var trimmed = line.TrimStart();
            if (trimmed.TrimEnd().Length == 0 || trimmed.StartsWith('#'))
            {
                if (end < 0)
                {
                    return null;
                }

                start = end + 1;
                continue;
            }

            foreach (var old in bases)
            {
                if (!trimmed.StartsWith(old, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rest = trimmed[old.Length..];
                var isStream = rest.StartsWith("/stream?", StringComparison.OrdinalIgnoreCase) && TorrentHash.TryExtractFromStrm(rest, out _);
                var isPlaceholder = rest.StartsWith("/" + StrmEngine.PlaceholderMarker + "?", StringComparison.OrdinalIgnoreCase);
                if (!isStream && !isPlaceholder)
                {
                    continue;
                }

                var replaced = line[..leading] + target + rest;
                return content[..start] + replaced + content[lineEnd..];
            }

            return null;
        }

        return null;
    }

    /// <summary>Folders searched for .strm files: every Jellyfin library location, the media root and the category folders.</summary>
    public IReadOnlyList<string> GetRoots(PluginConfiguration config)
    {
        var candidates = new List<string>();
        try
        {
            foreach (var folder in _libraryManager.GetVirtualFolders() ?? new List<MediaBrowser.Model.Entities.VirtualFolderInfo>())
            {
                candidates.AddRange(folder?.Locations ?? Array.Empty<string>());
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Jellyfin library locations");
        }

        var mediaRoot = config.MediaRootPath;
        if (!string.IsNullOrWhiteSpace(mediaRoot))
        {
            candidates.Add(mediaRoot);
        }

        foreach (var category in config.Categories ?? new List<CategoryMapping>())
        {
            var folder = category?.Folder?.Trim();
            if (string.IsNullOrEmpty(folder))
            {
                continue;
            }

            if (Path.IsPathRooted(folder))
            {
                candidates.Add(folder);
            }
            else if (!string.IsNullOrWhiteSpace(mediaRoot))
            {
                candidates.Add(Path.Combine(mediaRoot, folder));
            }
        }

        return ReduceRoots(candidates);
    }

    /// <summary>Existing, absolute folders without '..', each listed once and none inside another.</summary>
    internal static List<string> ReduceRoots(IEnumerable<string> candidates)
    {
        var full = new List<string>();
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathRooted(candidate) ||
                candidate.Split('/', '\\').Any(s => s == ".."))
            {
                continue;
            }

            string path;
            try
            {
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            // A file system root would mean scanning the whole machine.
            if (Path.GetPathRoot(path) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), path, StringComparison.Ordinal))
            {
                continue;
            }

            if (Directory.Exists(path))
            {
                full.Add(path);
            }
        }

        var ordered = full.Distinct(StringComparer.Ordinal).OrderBy(p => p.Length).ToList();
        var result = new List<string>();
        foreach (var path in ordered)
        {
            if (!result.Any(r => EngineManager.IsInside(path, r)))
            {
                result.Add(path);
            }
        }

        return result;
    }

    /// <summary>One pass over all roots.</summary>
    public StreamBaseRewriteReport Rewrite(IReadOnlyList<string> roots, IReadOnlyCollection<string> oldBases, string newBase, bool dryRun, CancellationToken cancellationToken)
    {
        var scanned = 0;
        var rewritten = 0;
        var failed = 0;
        var changedDirs = new HashSet<string>(StringComparer.Ordinal);

        if (oldBases.Count == 0 || NormalizeBase(newBase).Length == 0)
        {
            return new StreamBaseRewriteReport(0, 0, 0, changedDirs);
        }

        foreach (var root in roots)
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.strm", StrmEnumeration);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not list the .strm files in {Root}", root);
                continue;
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;
                switch (RewriteFile(file, oldBases, newBase, dryRun))
                {
                    case true:
                        rewritten++;
                        changedDirs.Add(Path.GetDirectoryName(file) ?? root);
                        break;
                    case null:
                        failed++;
                        break;
                }
            }
        }

        return new StreamBaseRewriteReport(scanned, rewritten, failed, changedDirs);
    }

    /// <summary>True: rewritten (or would be, on a dry run); false: nothing to do; null: failed (left as it was, tried again next pass).</summary>
    internal bool? RewriteFile(string path, IReadOnlyCollection<string> oldBases, string newBase, bool dryRun = false)
    {
        string? tmp = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxStrmBytes)
            {
                return false;
            }

            var bytes = File.ReadAllBytes(path);
            var hasBom = bytes.AsSpan().StartsWith(Utf8Bom);
            var text = new UTF8Encoding(false).GetString(bytes, hasBom ? Utf8Bom.Length : 0, bytes.Length - (hasBom ? Utf8Bom.Length : 0));
            var updated = RewriteContent(text, oldBases, newBase);
            if (updated == null)
            {
                return false;
            }

            if (dryRun)
            {
                return true;
            }

            var output = new UTF8Encoding(false).GetBytes(updated);
            var dir = Path.GetDirectoryName(path)!;
            tmp = Path.Combine(dir, "." + Path.GetFileName(path) + ".t2j-tmp");
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (hasBom)
                {
                    stream.Write(Utf8Bom);
                }

                stream.Write(output);
                stream.Flush(true);
            }

            File.Move(tmp, path, overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not rewrite the stream address in {Path}: {Error}; it is tried again on the next pass", path, ex.Message);
            return null;
        }
        finally
        {
            if (tmp != null)
            {
                try
                {
                    File.Delete(tmp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // a hidden leftover; overwritten by the next pass
                }
            }
        }
    }
}
