using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One series folder of the library as the duplicate finder sees it.</summary>
public sealed class SeriesFolderInfo
{
    public string Dir { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Episode .strm files of torrents in the folder.</summary>
    public int Episodes { get; set; }

    /// <summary>The torrents whose episodes are in the folder.</summary>
    public List<string> Torrents { get; set; } = new();
}

/// <summary>Folders that hold the same series (same TMDb, TVDB or IMDb id).</summary>
public sealed class SeriesDuplicateGroup
{
    /// <summary>The ids the folders share ("tmdb:1399", "tvdb:121361", "tt0944947").</summary>
    public List<string> Ids { get; set; } = new();

    public string Title { get; set; } = string.Empty;

    /// <summary>The folders, the one with most episodes first (the suggested target).</summary>
    public List<SeriesFolderInfo> Folders { get; set; } = new();
}

/// <summary>One file a merge moves.</summary>
public sealed class SeriesMergeMove
{
    public string From { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;

    public string Hash { get; set; } = string.Empty;

    public int Season { get; set; }

    public int Episode { get; set; }

    /// <summary>The target already has this episode from another torrent: the moved file becomes a second version of it.</summary>
    public bool SecondVersion { get; set; }

    /// <summary>The target already has this very file (same torrent, same file): the source's copy is only removed.</summary>
    public bool SameFile { get; set; }

    /// <summary>The episode's NFO moves along (the target has none of its own there).</summary>
    public bool Sidecar { get; set; }
}

/// <summary>What merging series folders would do (a dry run), or did.</summary>
public sealed class SeriesMergePlan
{
    public string Target { get; set; } = string.Empty;

    public List<string> Sources { get; set; } = new();

    public List<SeriesMergeMove> Moves { get; set; } = new();

    /// <summary>
    /// Placeholder episodes removed: those of the source folders (the target has the series), and the target's own once
    /// real episodes move in (they take its place, an episode under its name included, as in a sync).
    /// </summary>
    public List<string> Removed { get; set; } = new();

    /// <summary>Files that are not the plugin's (real videos, foreign .strm): they stay, and so does their folder.</summary>
    public List<string> Left { get; set; } = new();

    /// <summary>
    /// Metadata the merge deletes: the NFO, images and season files of the folders it empties (tvshow.nfo, poster.jpg,
    /// season.nfo, ...), and episode NFOs the target already has its own of. Nothing else is deleted.
    /// </summary>
    public List<string> Deleted { get; set; } = new();

    /// <summary>The folders the merge removes, emptied of their episodes and the metadata in <see cref="Deleted"/>.</summary>
    public List<string> DeletedFolders { get; set; } = new();

    /// <summary>Confirms exactly this plan: the merge refuses another token (the folders changed since the dry run).</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>Why the merge cannot be done; null when it can.</summary>
    public string? Refused { get; set; }

    /// <summary>
    /// What Jellyfin alone would lose in this merge, for the dry run to say (the plugin carries the watched state of the
    /// moved episodes over itself): <see cref="WarningNoLastingId"/>, <see cref="WarningIdsDiffer"/>,
    /// <see cref="WarningJellyfin1011"/>. Not part of the token.
    /// </summary>
    public List<string> Warnings { get; set; } = new();

    /// <summary>A folder of the merge has no TVDB or IMDb id: Jellyfin keys the watched state of episodes by those.</summary>
    public const string WarningNoLastingId = "no_lasting_id";

    /// <summary>The folders have different TVDB or IMDb ids: the moved episodes' keys do not match the target's series.</summary>
    public const string WarningIdsDiffer = "ids_differ";

    /// <summary>Jellyfin 10.11 does not give moved files their watched state back, whatever the ids.</summary>
    public const string WarningJellyfin1011 = "jellyfin_10_11";
}

public partial class StrmEngine
{
    // ------------------------------------------------------------------------------------------------------------
    // One series, one folder
    //
    // A new release of a series that is already in the library goes into that series' folder (found by TMDb, TVDB or
    // IMDb id, or by its exact title when the release carries no id). Folders that already hold the same series twice
    // are only ever merged on request, after a dry run, with the plan confirmed by its token.
    // ------------------------------------------------------------------------------------------------------------

    // Year and EndYear are Jellyfin's when FromJellyfin, otherwise only what a folder name says.
    private sealed record LibrarySeries(string Dir, string Name, string? OriginalTitle, int? Year, int? EndYear, HashSet<string> Keys, bool FromJellyfin = false);

    /// <summary>The series folders of the library with their ids: Jellyfin's series and every show NFO the index knows.</summary>
    private List<LibrarySeries> ListLibrarySeries(IReadOnlyList<CategoryRoot> managedRoots)
    {
        var byDir = new Dictionary<string, LibrarySeries>(PathComparer);
        try
        {
            foreach (var series in JellyfinSeries())
            {
                var dir = Canonicalize(series.Dir);
                if (dir == null || !Directory.Exists(dir) || !TryValidateSeriesDirectory(dir, managedRoots, out _, out _))
                {
                    continue;
                }

                byDir[dir] = series with { Dir = dir };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not list the series Jellyfin knows");
        }

        foreach (var nfo in Index(managedRoots).Nfos.Where(n => n.IsSeries))
        {
            var dir = Canonicalize(Path.GetDirectoryName(nfo.Path));
            if (dir == null || !TryValidateSeriesDirectory(dir, managedRoots, out _, out _))
            {
                continue;
            }

            var keys = nfo.Keys.Select(k => k.StartsWith(LibraryIndex.KeyTmdbSeries, StringComparison.Ordinal) ? "tmdb:" + k[LibraryIndex.KeyTmdbSeries.Length..] : k).ToList();
            if (byDir.TryGetValue(dir, out var known))
            {
                known.Keys.UnionWith(keys);
            }
            else
            {
                var (clean, _, year) = TitleCleaner.CleanTitleAndExtractYear(Path.GetFileName(dir));
                byDir[dir] = new LibrarySeries(dir, clean, null, year, null, new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase));
            }
        }

        // The series folders of the manifest (shows of their own and folders releases were merged into), with their ids.
        foreach (var entry in _manifest.Snapshot().Values.Where(e => e.Kind is ManifestEntry.KindShow or ManifestEntry.KindSeries))
        {
            var dir = Canonicalize(entry.Dir);
            if (dir == null || !Directory.Exists(dir) || !TryValidateSeriesDirectory(dir, managedRoots, out _, out _))
            {
                continue;
            }

            var keys = IdKeys(entry.TmdbId, entry.ImdbId, entry.TvdbId);
            if (byDir.TryGetValue(dir, out var known))
            {
                known.Keys.UnionWith(keys);
            }
            else
            {
                var (clean, _, year) = TitleCleaner.CleanTitleAndExtractYear(Path.GetFileName(dir));
                byDir[dir] = new LibrarySeries(dir, clean, null, year, null, keys);
            }
        }

        return byDir.Values.ToList();
    }

    // Kept apart (and never inlined) so that a Jellyfin version without these members only fails inside the caller's try.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private List<LibrarySeries> JellyfinSeries()
    {
        var list = new List<LibrarySeries>();
        var items = LibraryItems.Query(_libraryManager, new MediaBrowser.Controller.Entities.InternalItemsQuery
        {
            IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Series },
            Recursive = true
        });
        foreach (var item in items ?? new List<MediaBrowser.Controller.Entities.BaseItem>())
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tmdb = MediaBrowser.Model.Entities.ProviderIdsExtensions.GetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Tmdb);
            var tvdb = MediaBrowser.Model.Entities.ProviderIdsExtensions.GetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Tvdb);
            var imdb = MediaBrowser.Model.Entities.ProviderIdsExtensions.GetProviderId(item, MediaBrowser.Model.Entities.MetadataProvider.Imdb);
            if (!string.IsNullOrEmpty(tmdb) && tmdb.All(char.IsAsciiDigit)) keys.Add("tmdb:" + tmdb);
            if (!string.IsNullOrEmpty(tvdb) && tvdb.All(char.IsAsciiDigit)) keys.Add(LibraryIndex.KeyTvdb + tvdb);
            if (!string.IsNullOrEmpty(imdb) && PlaceholderRequestImdbRegex.IsMatch(imdb.ToLowerInvariant())) keys.Add(imdb.ToLowerInvariant());
            list.Add(new LibrarySeries(item.Path, item.Name ?? Path.GetFileName(item.Path), item.OriginalTitle, item.ProductionYear, item.EndDate?.Year, keys, FromJellyfin: true));
        }

        return list;
    }

    private static HashSet<string> IdKeys(int? tmdbId, string? imdbId, int? tvdbId)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (tmdbId is > 0) keys.Add("tmdb:" + tmdbId.Value.ToString(CultureInfo.InvariantCulture));
        if (tvdbId is > 0) keys.Add(LibraryIndex.KeyTvdb + tvdbId.Value.ToString(CultureInfo.InvariantCulture));
        var imdb = NormalizeImdbId(imdbId);
        if (imdb != null) keys.Add(imdb.ToLowerInvariant());
        return keys;
    }

    private int EpisodeCount(string dir) => ListSeriesEpisodes(dir).Count(f => f.Hash != null);

    /// <summary>
    /// The folder of a series already in the library that a new release of it belongs in, searched only in the folder of
    /// the category the release goes to (<paramref name="categoryRoot"/>): by TMDb, TVDB or IMDb id when the release has
    /// one; without any id, by its exact title (the folder's, or Jellyfin's name or original title) and a year within the
    /// series' years as Jellyfin knows them (from its first year to its last, or to now while it runs). A release without
    /// ids and without a year, or a series Jellyfin knows no years of, is never routed by its title. Several folders of the
    /// same series: the one with most episodes. Null when there is none.
    /// </summary>
    private string? FindSeriesFolderFor(string hash, string cleanTitle, string? originalTitle, int? year, int? tmdbId, string? imdbId, int? tvdbId,
        IReadOnlyList<CategoryRoot> managedRoots, string categoryRoot)
    {
        var known = _manifest.TryGet(hash, out var entry) ? entry : null;
        var ids = IdKeys(tmdbId ?? known?.TmdbId, imdbId ?? known?.ImdbId, tvdbId ?? known?.TvdbId);
        var series = ListLibrarySeries(managedRoots).Where(s => IsInsideOrEqual(categoryRoot, s.Dir) && !PathEquals(categoryRoot, s.Dir)).ToList();
        List<LibrarySeries> matches;
        if (ids.Count > 0)
        {
            matches = series.Where(s => s.Keys.Overlaps(ids)).ToList();
        }
        else if (year == null)
        {
            // A title alone may be another series of the same name.
            return null;
        }
        else
        {
            var wanted = new[] { cleanTitle, originalTitle, TitleCleaner.GetEnglishOrLatinTitle(cleanTitle, originalTitle) }
                .Select(TitleNormalizer.Compact).Where(t => t.Length >= 3).ToHashSet(StringComparer.Ordinal);
            matches = series.Where(s =>
            {
                var (folderTitle, _, _) = TitleCleaner.CleanTitleAndExtractYear(Path.GetFileName(s.Dir));
                var names = new[] { s.Name, s.OriginalTitle, folderTitle }.Select(TitleNormalizer.Compact).Where(t => t.Length >= 3);
                if (!names.Any(wanted.Contains))
                {
                    return false;
                }

                // A remake of the same name is another series: the release must fall within the series' years, as Jellyfin
                // knows them (a year in a folder name says nothing about when a series ended).
                return s.FromJellyfin && s.Year is { } start && year >= start && year <= (s.EndYear ?? DateTime.UtcNow.Year);
            }).ToList();

            // Without ids two different series of the same name are ambiguous: nothing is chosen.
            var identities = matches.Select(m => m.Keys.Count == 0 ? "dir:" + m.Dir : string.Join(",", m.Keys.OrderBy(k => k, StringComparer.Ordinal))).Distinct().ToList();
            if (identities.Count > 1 && !matches.All(m => m.Keys.Overlaps(matches[0].Keys)))
            {
                return null;
            }
        }

        return matches
            .Select(m => (m.Dir, Count: EpisodeCount(m.Dir)))
            .OrderByDescending(m => m.Count)
            .ThenBy(m => m.Dir, StringComparer.Ordinal)
            .Select(m => m.Dir)
            .FirstOrDefault();
    }

    /// <summary>
    /// Places a new show torrent into the folder of the series it belongs to (see <see cref="FindSeriesFolderFor"/>), as a
    /// series release: episodes named after that folder, season folders it already has reused. Without a file list yet
    /// the torrent is only recorded there; the episodes follow with the file list.
    /// </summary>
    private async Task<StrmSyncResult> PlaceIntoSeriesAsync(string seriesDir, ManifestEntry? previous, TorrTorrent torrent, string hash, string rawTitle,
        int? tmdbId, string? imdbId, IReadOnlyList<CategoryRoot> roots, IReadOnlyList<CategoryRoot> managedRoots, LibraryIndexSnapshot snapshot,
        bool replacePrevious, string addedBy, StrmSyncResult result, FileTransaction tx, CancellationToken ct)
    {
        var entry = new ManifestEntry
        {
            Kind = ManifestEntry.KindSeries,
            Dir = seriesDir,
            Category = GetCategoryNameForPath(seriesDir, roots),
            Title = rawTitle,
            TmdbId = tmdbId is > 0 ? tmdbId : previous?.TmdbId,
            ImdbId = NormalizeImdbId(imdbId) ?? previous?.ImdbId,
            TvdbId = previous?.TvdbId,
            SeasonMap = previous?.SeasonMap,
            AddedBy = previous?.AddedBy ?? addedBy,
            AddedUtc = previous?.AddedUtc ?? DateTime.UtcNow
        };
        _manifest.Set(hash, entry);

        var outcome = await MaterializeSeriesAsync(seriesDir, hash, torrent, entry, managedRoots, tx, ct);
        result.FolderPath = seriesDir;
        result.Category = entry.Category ?? string.Empty;
        result.VideoFilesCount = outcome.VideoFiles;
        result.CreatedStrmFiles.AddRange(outcome.Written);
        if (outcome.NoVideoFiles)
        {
            _manifest.Remove(hash);
            result.ErrorMessage = "The torrent contains no video files.";
            return result;
        }

        if (replacePrevious && previous != null && outcome.Written.Count > 0)
        {
            RemoveReplacedFiles(hash, previous, outcome.Written, snapshot, roots, tx, ct);
        }

        result.Success = true;
        _logger.LogInformation("Torrent {Hash} belongs to the series in {Dir}: {Count} episode(s) placed there{Pending}", hash, seriesDir, outcome.Written.Count, outcome.Pending ? " (file list not loaded yet)" : string.Empty);
        return result;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Duplicates and merging
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Folders of the library that hold the same series (they share a TMDb, TVDB or IMDb id), each group with its folders
    /// (most episodes first). Read-only; nothing is ever merged by itself.
    /// </summary>
    public IReadOnlyList<SeriesDuplicateGroup> FindSeriesDuplicates()
    {
        var managedRoots = GetManagedRoots();
        var series = ListLibrarySeries(managedRoots).Where(s => s.Keys.Count > 0).ToList();

        // Union of folders sharing any id.
        var parent = Enumerable.Range(0, series.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        for (var i = 0; i < series.Count; i++)
        {
            for (var j = i + 1; j < series.Count; j++)
            {
                if (series[i].Keys.Overlaps(series[j].Keys))
                {
                    parent[Find(j)] = Find(i);
                }
            }
        }

        var groups = new List<SeriesDuplicateGroup>();
        foreach (var group in Enumerable.Range(0, series.Count).GroupBy(Find).Where(g => g.Count() > 1))
        {
            var members = group.Select(i => series[i]).ToList();
            var folders = members.Select(m =>
            {
                var files = ListSeriesEpisodes(m.Dir).Where(f => f.Hash != null).ToList();
                return new SeriesFolderInfo
                {
                    Dir = m.Dir,
                    Name = Path.GetFileName(m.Dir),
                    Episodes = files.Count,
                    Torrents = files.Select(f => f.Hash!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(h => h, StringComparer.Ordinal).ToList()
                };
            }).OrderByDescending(f => f.Episodes).ThenBy(f => f.Dir, StringComparer.Ordinal).ToList();

            groups.Add(new SeriesDuplicateGroup
            {
                Ids = members.SelectMany(m => m.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.Ordinal).ToList(),
                Title = members.Select(m => m.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? folders[0].Name,
                Folders = folders
            });
        }

        return groups.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The dry run of merging <paramref name="sourceDirs"/> into <paramref name="targetDir"/>: every episode .strm of the
    /// sources moves into the target, named by the target's templates and season folders (an episode the target already
    /// has from another torrent becomes a second version of it), placeholder episodes go, and anything else stays where
    /// it is (with its folder). Nothing is changed.
    /// </summary>
    public SeriesMergePlan PlanSeriesMerge(string targetDir, IReadOnlyCollection<string> sourceDirs) => PlanSeriesMergeCore(targetDir, sourceDirs, GetManagedRoots());

    private SeriesMergePlan PlanSeriesMergeCore(string targetDir, IReadOnlyCollection<string> sourceDirs, IReadOnlyList<CategoryRoot> managedRoots)
    {
        var plan = new SeriesMergePlan();
        if (!TryValidateSeriesDirectory(targetDir, managedRoots, out var target, out var targetError))
        {
            plan.Refused = "target: " + targetError;
            return plan;
        }

        plan.Target = target;
        var sources = new List<string>();
        foreach (var source in sourceDirs ?? Array.Empty<string>())
        {
            if (!TryValidateSeriesDirectory(source, managedRoots, out var dir, out var error))
            {
                plan.Refused = "source: " + error;
                return plan;
            }

            if (IsInsideOrEqual(dir, target) || IsInsideOrEqual(target, dir) || sources.Any(s => IsInsideOrEqual(s, dir) || IsInsideOrEqual(dir, s)))
            {
                plan.Refused = "The folders to merge must be different folders, none inside another.";
                return plan;
            }

            sources.Add(dir);
        }

        if (sources.Count == 0)
        {
            plan.Refused = "Nothing to merge.";
            return plan;
        }

        // Only folders of one series: every folder shares a TMDb, TVDB or IMDb id with the others (as the duplicates
        // the plugin finds do), directly or through another folder of the merge.
        var keysByDir = ListLibrarySeries(managedRoots).ToDictionary(x => x.Dir, x => x.Keys, PathComparer);
        HashSet<string> KeysOf(string dir) => keysByDir.TryGetValue(dir, out var k) ? k : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connected = new List<string> { target };
        var reached = new HashSet<string>(KeysOf(target), StringComparer.OrdinalIgnoreCase);
        var waiting = new List<string>(sources);
        for (var grew = true; grew && waiting.Count > 0;)
        {
            grew = false;
            foreach (var dir in waiting.ToList().Where(d => KeysOf(d).Overlaps(reached)))
            {
                reached.UnionWith(KeysOf(dir));
                connected.Add(dir);
                waiting.Remove(dir);
                grew = true;
            }
        }

        if (waiting.Count > 0)
        {
            plan.Refused = "These folders share no TMDb, TVDB or IMDb id with the others, so they are not known to be the same series: " +
                string.Join(", ", waiting.Select(Path.GetFileName));
            return plan;
        }

        plan.Sources = sources;
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var tokens = LayoutPlanner.SeriesFolderTokens(target);
        var targetFiles = ListSeriesEpisodes(target);
        var targetEpisodes = targetFiles.Where(f => f.Hash != null).ToList();

        // The target's series placeholder (a series one, in a season folder of the target): real episodes that move in
        // take its place, as in a sync. Its season folder is the season's folder only when no real episode has one. Any
        // other placeholder (a movie's, one in "Extras") is not the series' and stays.
        var targetPlaceholders = targetFiles.Where(f => f.IsPlaceholder && IsSeriesPlaceholderOf(target, f.Path)).ToList();
        var seasonFolders = targetEpisodes
            .Select(f => (f.Season, Dir: Path.GetDirectoryName(f.Path)!))
            .Where(x => !PathEquals(x.Dir, target))
            .GroupBy(x => x.Season)
            .ToDictionary(g => g.Key, g => g.GroupBy(x => x.Dir, PathComparer).OrderByDescending(d => d.Count()).First().Key);
        foreach (var placeholder in targetPlaceholders)
        {
            seasonFolders.TryAdd(placeholder.Season, Path.GetDirectoryName(placeholder.Path)!);
        }

        var have = targetEpisodes.SelectMany(f => Enumerable.Range(f.Episode, Math.Max(1, f.LastEpisode - f.Episode + 1)).Select(e => (f.Season, e))).ToHashSet();
        var used = new HashSet<string>(PathComparer);

        foreach (var source in sources)
        {
            foreach (var file in ListSeriesEpisodes(source).OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                if (file.IsPlaceholder)
                {
                    plan.Removed.Add(file.Path);
                    continue;
                }

                if (file.Hash == null)
                {
                    plan.Left.Add(file.Path);
                    continue;
                }

                var (to, sameFile) = MergeTarget(config, target, tokens, seasonFolders, file, used, targetPlaceholders.Select(p => p.Path).ToHashSet(PathComparer));
                var second = !sameFile && Enumerable.Range(file.Episode, Math.Max(1, file.LastEpisode - file.Episode + 1)).Any(e => have.Contains((file.Season, e)));
                used.Add(to);
                plan.Moves.Add(new SeriesMergeMove { From = file.Path, To = to, Hash = file.Hash, Season = file.Season, Episode = file.Episode, SecondVersion = second, SameFile = sameFile });
            }

            // Anything that is neither a .strm nor disposable metadata (a real video, subtitles, ...) stays with its folder.
            foreach (var other in Directory.EnumerateFiles(source, "*", SafeTreeEnumeration))
            {
                var ext = Path.GetExtension(other);
                if (!ext.Equals(".strm", StringComparison.OrdinalIgnoreCase) && !DisposableExtensions.Contains(ext) && Path.GetFileName(other) != RootPolicy.MarkerName)
                {
                    plan.Left.Add(other);
                }
            }
        }

        if (plan.Moves.Any(m => !m.SameFile))
        {
            plan.Removed.AddRange(targetPlaceholders.Select(p => p.Path).OrderBy(p => p, StringComparer.Ordinal));
        }

        PlanMergeDeletions(plan, managedRoots);
        if (plan.Moves.Count > 0)
        {
            // Jellyfin keys an episode's watched state by its series' TVDB or IMDb id and the episode number (TMDb is not
            // one of the keys), otherwise by the series item: what moves into another series folder keeps it only when
            // those ids are there and the same.
            var lasting = new[] { target }.Concat(sources).Select(d => KeysOf(d).Where(k => k.StartsWith(LibraryIndex.KeyTvdb, StringComparison.Ordinal) || k.StartsWith("tt", StringComparison.Ordinal)).ToList()).ToList();
            if (lasting.Any(k => k.Count == 0))
            {
                plan.Warnings.Add(SeriesMergePlan.WarningNoLastingId);
            }

            var all = lasting.SelectMany(k => k).ToList();
            if (all.Where(k => k.StartsWith(LibraryIndex.KeyTvdb, StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1 ||
                all.Where(k => k.StartsWith("tt", StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            {
                plan.Warnings.Add(SeriesMergePlan.WarningIdsDiffer);
            }

            if (typeof(MediaBrowser.Controller.Entities.BaseItem).Assembly.GetName().Version is { Major: 10, Minor: 11 })
            {
                plan.Warnings.Add(SeriesMergePlan.WarningJellyfin1011);
            }
        }

        plan.Token = PlanToken(plan);
        return plan;
    }

    // What the merge deletes besides the moved episodes, worked out the way a clean-up would: an episode NFO goes along
    // with its episode unless the target has its own; a folder whose files are, after the moves, only disposable
    // metadata (NFO, images; see DisposableExtensions) goes with that metadata, and so on up to the category folder.
    // The merge deletes exactly these.
    private void PlanMergeDeletions(SeriesMergePlan plan, IReadOnlyList<CategoryRoot> managedRoots)
    {
        var gone = new HashSet<string>(plan.Moves.Select(m => m.From).Concat(plan.Removed), PathComparer);

        // A placeholder of the target goes with its NFO: an episode moving in under its name brings its own.
        var targetRemoved = plan.Removed.Where(p => IsInsideOrEqual(plan.Target, p)).ToList();
        foreach (var placeholder in targetRemoved)
        {
            var sidecar = Path.ChangeExtension(placeholder, ".nfo");
            if (File.Exists(sidecar) && gone.Add(sidecar))
            {
                plan.Deleted.Add(sidecar);
            }
        }

        foreach (var move in plan.Moves)
        {
            var sidecar = Path.ChangeExtension(move.From, ".nfo");
            if (!File.Exists(sidecar))
            {
                continue;
            }

            gone.Add(sidecar);
            var there = Path.ChangeExtension(move.To, ".nfo");
            move.Sidecar = !File.Exists(there) || gone.Contains(there);
            if (!move.Sidecar)
            {
                plan.Deleted.Add(sidecar);
            }
        }

        var folders = new HashSet<string>(PathComparer);
        bool Disposable(string dir, int depth)
        {
            if (depth > MaxDisposableDepth || folders.Contains(dir))
            {
                return depth <= MaxDisposableDepth;
            }

            try
            {
                if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    if (entry is DirectoryInfo sub ? !Disposable(sub.FullName, depth + 1) :
                        !gone.Contains(entry.FullName) && (!DisposableExtensions.Contains(entry.Extension) || entry is FileInfo { Length: > FileTransaction.MaxJournaledFileBytes }))
                    {
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        void Take(string dir)
        {
            if (!folders.Add(dir))
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                Take(sub);
            }

            plan.Deleted.AddRange(Directory.EnumerateFiles(dir).Where(f => !gone.Contains(f)).OrderBy(f => f, StringComparer.Ordinal));
        }

        // Folders are cleaned up in the sources only; the target keeps its folders (see below for a season folder its
        // placeholder alone was in).
        var starts = gone.Select(Path.GetDirectoryName).OfType<string>().Where(d => plan.Sources.Any(s => IsInsideOrEqual(s, d)))
            .Concat(plan.Sources).Distinct(PathComparer).OrderByDescending(d => d.Length).ThenBy(d => d, StringComparer.Ordinal);
        foreach (var start in starts)
        {
            var current = Canonicalize(start);
            var root = current == null ? null : FindContainingRoot(managedRoots, current);
            for (var level = 0; current != null && root != null && level < MaxPruneLevels; level++)
            {
                if (PathEquals(current, root.Dir) || !IsInsideOrEqual(root.Dir, current) || managedRoots.Any(r => IsInsideOrEqual(current, r.Dir)) ||
                    !Directory.Exists(current) || !Disposable(current, 0))
                {
                    break;
                }

                Take(current);
                current = Path.GetDirectoryName(current);
            }
        }

        // A season folder of the target that held its placeholder and otherwise only disposable metadata (season.nfo,
        // a poster: the NFO saver writes those), and that no episode moves into, goes too, with that metadata.
        foreach (var dir in targetRemoved.Select(Path.GetDirectoryName).OfType<string>().Distinct(PathComparer))
        {
            if (!PathEquals(dir, plan.Target) && IsInsideOrEqual(plan.Target, dir) && Directory.Exists(dir) &&
                !plan.Moves.Any(m => IsInsideOrEqual(dir, Path.GetDirectoryName(m.To)!)) && Disposable(dir, 0))
            {
                Take(dir);
            }
        }

        plan.DeletedFolders.AddRange(folders.OrderByDescending(d => d.Length).ThenBy(d => d, StringComparer.Ordinal));
    }

    // A series placeholder (its query names a TV series: kind=tv or a TVDB id) directly in a season folder of the series.
    private static bool IsSeriesPlaceholderOf(string seriesDir, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir == null || !PathEquals(Path.GetDirectoryName(dir) ?? string.Empty, seriesDir) || !SeasonFolderName.IsMatch(Path.GetFileName(dir)))
        {
            return false;
        }

        var query = LibraryIndex.ParseStrm(path, TryReadStrmText(path)).PlaceholderQuery;
        return query != null && query.Split('&').Any(part =>
            part.Equals("kind=tv", StringComparison.OrdinalIgnoreCase) || part.StartsWith("tvdb=", StringComparison.OrdinalIgnoreCase));
    }

    // Where an episode .strm of a source folder goes in the target: the target's season folder for that season (an
    // existing one first), the episode name of the templates, and a free name when that is taken. A name is free when
    // nothing is there, or when the target already has this very file there (same torrent, same file index: SameFile).
    // Another file of the same torrent is never written over (as FreePathFor in a sync). Always the same answer for the
    // same folders: the merge plans again and compares with the dry run's token. The season and episode come from the
    // .strm written in the source folder, already in the series' numbering: a torrent's season map is not applied again
    // (it moves along with the torrent's manifest entry).
    private (string Path, bool SameFile) MergeTarget(PluginConfiguration config, string target, Dictionary<string, string> tokens, IReadOnlyDictionary<int, string> seasonFolders,
        SeriesEpisodeFile file, HashSet<string> used, IReadOnlySet<string> placeholders)
    {
        var tag = file.LastEpisode > file.Episode
            ? $"S{file.Season:D2}E{file.Episode:D2}-E{file.LastEpisode:D2}"
            : $"S{file.Season:D2}E{file.Episode:D2}";
        var planned = LayoutPlanner.PlanShowEpisodes(config, target, tokens,
            new[] { new TorrTorrentFile { Id = 1, Path = tag + ".mkv" } }, file.Hash!, string.Empty, _ => false)[0].Path;
        var name = config.EnableShowRenaming ? Path.GetFileName(planned) : Path.GetFileName(file.Path);
        var folder = seasonFolders.TryGetValue(file.Season, out var existing) ? existing : Path.GetDirectoryName(planned)!;
        var candidate = Path.Combine(folder, name);
        var fileIndex = LibraryIndex.ParseStrm(file.Path, TryReadStrmText(file.Path)).FileIndex;
        bool Same(string p) => fileIndex != null && LibraryIndex.ParseStrm(p, TryReadStrmText(p)) is { Hash: { } owner, FileIndex: { } idx } &&
            TorrentHash.Equal(owner, file.Hash!) && idx == fileIndex;
        // A placeholder of the target is no episode: its name is free (the placeholder goes, see PlanSeriesMergeCore).
        bool Taken(string p) => used.Contains(p) || (File.Exists(p) && !Same(p) && !placeholders.Contains(p));
        if (!Taken(candidate))
        {
            return (candidate, File.Exists(candidate) && Same(candidate));
        }

        var hash8 = file.Hash![..8];
        foreach (var suffix in new[] { $" [{hash8}]", $" [{hash8}-{file.Season}x{file.Episode}]" })
        {
            var other = Path.Combine(folder, LayoutPlanner.InsertBeforeExtension(name, suffix));
            if (!Taken(other))
            {
                return (other, File.Exists(other) && Same(other));
            }
        }

        for (var n = 2; ; n++)
        {
            var other = Path.Combine(folder, LayoutPlanner.InsertBeforeExtension(name, $" [{hash8}-{n}]"));
            if (!Taken(other))
            {
                return (other, File.Exists(other) && Same(other));
            }
        }
    }

    private static string PlanToken(SeriesMergePlan plan)
    {
        var text = new StringBuilder().Append(plan.Target).Append('\n');
        foreach (var source in plan.Sources) text.Append("S ").Append(source).Append('\n');
        foreach (var move in plan.Moves) text.Append("M ").Append(move.From).Append(" > ").Append(move.To).Append(move.SameFile ? " =" : move.SecondVersion ? " +" : string.Empty).Append('\n');
        foreach (var removed in plan.Removed) text.Append("R ").Append(removed).Append('\n');
        foreach (var move in plan.Moves.Where(m => m.Sidecar)) text.Append("N ").Append(move.From).Append('\n');
        foreach (var deleted in plan.Deleted) text.Append("D ").Append(deleted).Append('\n');
        foreach (var folder in plan.DeletedFolders) text.Append("F ").Append(folder).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16].ToLowerInvariant();
    }

    /// <summary>
    /// Merges series folders, exactly as the dry run with token <paramref name="confirmToken"/> said (the plan is made
    /// again and must give the same token; otherwise nothing is done). One transaction: the episode .strm files move
    /// (with their sidecar .nfo), placeholder episodes go, the emptied source folders are removed (a folder that holds
    /// anything else stays), the moved torrents become series releases of the target, and Jellyfin is told. A failure
    /// takes everything back.
    /// </summary>
    public async Task<SeriesMergePlan> MergeSeriesAsync(string targetDir, IReadOnlyCollection<string> sourceDirs, string confirmToken, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            // A library no sync has read yet is recorded first: the moved torrents keep what is known about them.
            EnsureAdopted();
            var roots = GetCategoryRoots();
            var managedRoots = GetManagedRoots(roots);
            var plan = PlanSeriesMergeCore(targetDir, sourceDirs, managedRoots);
            if (plan.Refused != null)
            {
                return plan;
            }

            if (!string.Equals(plan.Token, confirmToken?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                plan.Refused = "The folders changed since the dry run; look at the plan again and confirm it.";
                return plan;
            }

            // What every user had on the episodes that move goes to their new items (Jellyfin alone keeps it only in some
            // cases, see SeriesMergePlan.Warnings): read now, while the old items are there, and remembered only once the
            // merge is done; a merge that is taken back leaves nothing behind.
            // An episode that moves onto a placeholder's name keeps the placeholder's Jellyfin item: its state is the
            // moved episode's, never the placeholder's (which is no viewing of the user's).
            var placeholderPaths = new HashSet<string>(plan.Removed, PathComparer);
            var carried = _watchedGuard?.ReadForMove(plan.Moves.Select(m => (m.From, m.To)), plan.Moves.Where(m => placeholderPaths.Contains(m.To)).Select(m => m.To).ToList());

            var before = plan.Moves.Select(m => m.Hash).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(h => h, h => _manifest.TryGet(h, out var e) ? e : null, StringComparer.OrdinalIgnoreCase);
            using var tx = BeginTransaction("merge series into " + plan.Target);
            try
            {
                // What goes first (placeholders, then the metadata the dry run listed): an episode may move in under a
                // placeholder's name, with its own NFO.
                foreach (var removed in plan.Removed)
                {
                    tx.DeleteFile(removed);
                }

                foreach (var deleted in plan.Deleted)
                {
                    tx.DeleteFile(deleted);
                }

                foreach (var move in plan.Moves)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!move.SameFile)
                    {
                        // The same file already in the target keeps its own content (its stream address may be newer).
                        var content = LibraryIndex.ReadText(move.From, MaxStrmReadChars) ?? throw new IOException("Cannot read " + move.From);
                        await tx.WriteTextIfChangedAsync(move.To, content, ct);
                    }

                    tx.DeleteFile(move.From);
                    if (move.Sidecar)
                    {
                        var sidecar = Path.ChangeExtension(move.From, ".nfo");
                        var nfo = LibraryIndex.ReadText(sidecar, 1024 * 1024) ?? throw new IOException("Cannot read " + sidecar);
                        await tx.CreateTextIfMissingAsync(Path.ChangeExtension(move.To, ".nfo"), nfo, ct);
                        tx.DeleteFile(sidecar);
                    }
                }

                // Then the folders the dry run listed (deepest first), once they are empty.
                foreach (var folder in plan.DeletedFolders)
                {
                    if (tx.DeleteEmptyDirectory(folder))
                    {
                        _logger.LogInformation("Deleted empty directory {Dir}", folder);
                    }
                }

                // The moved torrents are series releases of the target now.
                foreach (var group in plan.Moves.GroupBy(m => m.Hash, StringComparer.OrdinalIgnoreCase))
                {
                    var hash = TorrentHash.Normalize(group.Key);
                    var entry = before[group.Key]?.Clone() ?? new ManifestEntry { AddedBy = "adopted", AddedUtc = DateTime.UtcNow };
                    var moves = group.ToDictionary(m => Canonicalize(m.From) ?? m.From, m => m.To, PathComparer);
                    var files = new Dictionary<string, string>(StringComparer.Ordinal);
                    var oldDir = entry.Dir;
                    foreach (var (key, recorded) in entry.Files)
                    {
                        var resolved = Canonicalize(entry.ResolveFile(recorded)) ?? recorded;
                        files[key] = moves.TryGetValue(resolved, out var to) ? to : resolved;
                    }

                    entry.Kind = ManifestEntry.KindSeries;
                    entry.Dir = plan.Target;
                    entry.Category = GetCategoryNameForPath(plan.Target, roots) ?? entry.Category;
                    entry.Files = files.ToDictionary(f => f.Key, f => entry.Record(f.Value), StringComparer.Ordinal);
                    if (entry.Files.Count == 0)
                    {
                        foreach (var move in group)
                        {
                            var idx = TryReadStrmText(move.From) is { } t ? LibraryIndex.ParseStrm(move.From, t).FileIndex : null;
                            if (idx != null) entry.Files[idx.Value.ToString(CultureInfo.InvariantCulture)] = entry.Record(move.To);
                        }
                    }

                    _manifest.Set(hash, entry);
                    _logger.LogInformation("Merged the episodes of torrent {Hash} from {Old} into {Dir}", hash, oldDir, plan.Target);
                }

                Complete(tx, managedRoots);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
            {
                tx.Rollback();
                foreach (var (hash, entry) in before)
                {
                    RestoreEntry(hash, entry);
                }

                if (ex is OperationCanceledException)
                {
                    throw;
                }

                _logger.LogError(ex, "Merging series folders into {Dir} failed; nothing was changed", plan.Target);
                plan.Refused = "The merge failed and was taken back; see the Jellyfin log for details.";
                return plan;
            }

            if (carried != null)
            {
                _watchedGuard!.Remember(carried);
            }

            _logger.LogInformation("Merged {Sources} folder(s) into {Dir}: {Moves} episode file(s) moved, {Removed} placeholder(s) removed", plan.Sources.Count, plan.Target, plan.Moves.Count, plan.Removed.Count);
            return plan;
        }
        finally
        {
            _lock.Release();
        }
    }
}
