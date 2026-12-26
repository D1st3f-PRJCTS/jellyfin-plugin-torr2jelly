using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>One .strm a plan puts on disk: the torrent's file id, the path, and the line it holds.</summary>
internal sealed record PlannedStrm(int FileId, string Path, string StreamUrl, string? ItemNfoTitleSource = null, int Season = -1, int Episode = -1);

/// <summary>
/// Where the files of a NEW torrent go: folder names, season folders and .strm names from the naming templates, the
/// parsed title and the torrent's file list. A pure function of its inputs; the only outside knowledge it takes is
/// <c>isTaken(path)</c>, "does this path already belong to another torrent", so that two torrents never share a file.
///
/// It is used only to place what is not in the library yet. Files that already are on disk stay where they are, under
/// whatever names they have (see <see cref="LibraryManifest"/>): changing a template or improving a parser never moves
/// the existing library.
/// </summary>
internal static class LayoutPlanner
{
    public const string DefaultMovieFolderTemplate = "{Title} ({Year})";
    public const string DefaultMovieFileTemplate = "{Title} ({Year}).strm";
    public const string DefaultShowFolderTemplate = "{Title} ({Year})";
    public const string DefaultSeasonFolderTemplate = "Season {Season:00}";
    public const string DefaultEpisodeFileTemplate = "{Title} - {EpisodeTag}.strm";

    private static readonly StringComparer PathComparer = RootPolicy.PathComparer;

    /// <summary>The line of a .strm that plays file <paramref name="fileId"/> of torrent <paramref name="hash"/>.</summary>
    public static string StreamUrl(string streamBase, string hash, int fileId) =>
        $"{streamBase}/stream?link={hash}&index={fileId}&play\n";

    public static string FormatTemplate(string template, Dictionary<string, string> tokens)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return string.Empty;
        }

        var result = template;
        foreach (var (key, value) in tokens)
        {
            result = result.Replace("{" + key + "}", value, StringComparison.OrdinalIgnoreCase);
        }

        // Clean up empty parentheses or brackets if a token was empty (e.g. "Title ()" -> "Title")
        result = Regex.Replace(result, @"\(\s*\)", "").Trim();
        result = Regex.Replace(result, @"\[\s*\]", "").Trim();
        result = Regex.Replace(result, @"\s{2,}", " ").Trim();

        return result;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Tokens and folder names
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The tokens a movie's folder / file templates are filled from (shared by the torrent sync and by placeholders,
    /// so both land on the same names). The year token stays empty when the title already contains the year.
    /// </summary>
    public static Dictionary<string, string> MovieTokens(string fileTitle, string? originalTitle, int? year, string rawTitle)
    {
        var yearToken = year.HasValue && !fileTitle.Contains(year.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            ? year.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

        return new Dictionary<string, string>
        {
            ["Title"] = fileTitle,
            ["OriginalTitle"] = originalTitle ?? fileTitle,
            ["Year"] = yearToken,
            ["RawTitle"] = rawTitle
        };
    }

    /// <summary>
    /// The tokens a show's folder / season / episode templates are filled from. The year token stays empty when the
    /// title already contains the year (no "Show 2008 (2008)").
    /// </summary>
    public static Dictionary<string, string> ShowTokens(string showFileTitle, string? originalTitle, int? year, string rawTitle)
    {
        var showYearToken = year.HasValue && !showFileTitle.Contains(year.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            ? year.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

        return new Dictionary<string, string>
        {
            ["Title"] = showFileTitle,
            ["OriginalTitle"] = originalTitle ?? showFileTitle,
            ["Year"] = showYearToken,
            ["RawTitle"] = rawTitle
        };
    }

    /// <summary>The tokens of the episodes written into an existing series folder: its name (without "(Year)") is the title.</summary>
    public static Dictionary<string, string> SeriesFolderTokens(string seriesDir)
    {
        var folderName = Path.GetFileName(seriesDir);
        var (cleanTitle, _, year) = TitleCleaner.CleanTitleAndExtractYear(folderName);
        var title = string.IsNullOrWhiteSpace(cleanTitle) ? folderName : cleanTitle;
        return ShowTokens(title, null, year, folderName);
    }

    public static string MovieFolderName(PluginConfiguration config, Dictionary<string, string> tokens, string rawTitle, string fileTitle, int? year, string hash)
    {
        var folderTemplate = !string.IsNullOrWhiteSpace(config.MovieFolderTemplate) ? config.MovieFolderTemplate : DefaultMovieFolderTemplate;
        return FolderName(config.EnableMovieRenaming, folderTemplate, tokens, rawTitle, fileTitle, year, hash);
    }

    public static string ShowFolderName(PluginConfiguration config, Dictionary<string, string> tokens, string rawTitle, string fileTitle, int? year, string hash)
    {
        var showFolderTemplate = !string.IsNullOrWhiteSpace(config.ShowFolderTemplate) ? config.ShowFolderTemplate : DefaultShowFolderTemplate;
        return FolderName(config.EnableShowRenaming, showFolderTemplate, tokens, rawTitle, fileTitle, year, hash);
    }

    public static string FolderName(bool renaming, string template, Dictionary<string, string> tokens, string rawTitle, string fileTitle, int? year, string hash)
    {
        string name;
        if (renaming)
        {
            name = TitleCleaner.SanitizeFilenameOrEmpty(FormatTemplate(template, tokens));
            if (name.Length == 0)
            {
                name = TitleCleaner.SanitizeFilenameOrEmpty(TitleCleaner.FormatFolderTitle(fileTitle, year));
            }
        }
        else
        {
            name = TitleCleaner.SanitizeFilenameOrEmpty(rawTitle);
        }

        if (name.Length == 0)
        {
            name = TitleCleaner.SanitizeFilenameOrEmpty(fileTitle);
        }

        return name.Length > 0 ? name : TitleCleaner.FallbackName(hash);
    }

    /// <summary>The .strm file name of a single-video movie (the primary file of its folder).</summary>
    public static string SingleMovieStrmName(PluginConfiguration config, Dictionary<string, string> tokens, string rawTitle, string? videoPath, string folderName, string hash)
    {
        string stemRaw;
        if (config.EnableMovieRenaming)
        {
            var fileTemplate = !string.IsNullOrWhiteSpace(config.MovieFileTemplate) ? config.MovieFileTemplate : DefaultMovieFileTemplate;
            stemRaw = FormatTemplate(fileTemplate, tokens);
        }
        else
        {
            var origBase = BaseName(videoPath);
            stemRaw = string.IsNullOrWhiteSpace(origBase) ? rawTitle : origBase;
        }

        return StrmFileName(stemRaw, folderName, hash, wholeNameSanitized: config.EnableMovieRenaming);
    }

    /// <summary>
    /// Builds "{stem}.strm" from a template or file-name result: sanitised, length-capped, never empty.
    /// <paramref name="wholeNameSanitized"/> keeps the historic behaviour of the template paths, where the whole
    /// name including ".strm" was sanitised (so "Title .strm" stays "Title .strm"); the file-name paths sanitised
    /// the stem first and appended ".strm" afterwards.
    /// </summary>
    public static string StrmFileName(string rawName, string? fallbackStem, string hash, bool wholeNameSanitized)
    {
        var stemRaw = rawName ?? string.Empty;
        if (stemRaw.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            stemRaw = stemRaw[..^5];
        }

        if (TitleCleaner.SanitizeFilenameOrEmpty(stemRaw).Length == 0)
        {
            var fallback = TitleCleaner.SanitizeFilenameOrEmpty(fallbackStem);
            if (fallback.Length == 0)
            {
                fallback = TitleCleaner.FallbackName(hash);
            }

            return TitleCleaner.SanitizeFilename(fallback + ".strm", hash);
        }

        return wholeNameSanitized
            ? TitleCleaner.SanitizeFilename(stemRaw + ".strm", hash)
            : TitleCleaner.SanitizeFilename(TitleCleaner.SanitizeFilenameOrEmpty(stemRaw) + ".strm", hash);
    }

    public static string BaseName(string? path)
    {
        var normalized = (path ?? string.Empty).Replace('\\', '/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        return Path.GetFileNameWithoutExtension(name);
    }

    public static string InsertBeforeExtension(string fileName, string suffix)
    {
        var ext = Path.GetExtension(fileName);
        return fileName[..^ext.Length] + suffix + ext;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Files
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The .strm files of a movie torrent in <paramref name="movieDir"/>: one named after the movie for a single video,
    /// otherwise one per video in ordinal path order (each with its own title when renaming is on).
    /// </summary>
    public static List<PlannedStrm> PlanMovieFiles(
        PluginConfiguration config,
        string movieDir,
        string folderName,
        Dictionary<string, string> tokens,
        string rawTitle,
        IReadOnlyList<TorrTorrentFile> videoFiles,
        string hash,
        string streamBase,
        Func<string, bool> isTaken,
        ICollection<string>? warnings = null)
    {
        var plan = new List<PlannedStrm>();
        var usedPaths = new HashSet<string>(PathComparer);

        if (videoFiles.Count == 1)
        {
            var mainFile = videoFiles[0];
            var strmName = SingleMovieStrmName(config, tokens, rawTitle, mainFile.Path, folderName, hash);
            var strmPath = ResolveStrmPath(movieDir, strmName, mainFile.Id, hash, usedPaths, isTaken, warnings);
            plan.Add(new PlannedStrm(mainFile.Id, strmPath, StreamUrl(streamBase, hash, mainFile.Id)));
            return plan;
        }

        var fileTemplate = !string.IsNullOrWhiteSpace(config.MovieFileTemplate) ? config.MovieFileTemplate : DefaultMovieFileTemplate;
        foreach (var videoFile in videoFiles.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var fileBase = BaseName(videoFile.Path);
            string stemRaw;
            var wholeName = false;
            if (config.EnableMovieRenaming)
            {
                var (itemCleanTitle, itemOrigTitle, itemYear) = TitleCleaner.CleanTitleAndExtractYear(fileBase);
                if (!string.IsNullOrWhiteSpace(itemCleanTitle) && itemCleanTitle.Length > 2)
                {
                    var itemFileTitle = TitleCleaner.GetEnglishOrLatinTitle(itemCleanTitle, itemOrigTitle);
                    var itemYearToken = itemYear.HasValue && !itemFileTitle.Contains(itemYear.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                        ? itemYear.Value.ToString(CultureInfo.InvariantCulture)
                        : string.Empty;

                    var itemTokens = new Dictionary<string, string>
                    {
                        ["Title"] = itemFileTitle,
                        ["OriginalTitle"] = itemOrigTitle ?? itemFileTitle,
                        ["Year"] = itemYearToken,
                        ["RawTitle"] = fileBase
                    };
                    stemRaw = FormatTemplate(fileTemplate, itemTokens);
                    wholeName = true;
                }
                else
                {
                    stemRaw = fileBase;
                }
            }
            else
            {
                stemRaw = string.IsNullOrWhiteSpace(fileBase) ? $"Movie_{videoFile.Id}" : fileBase;
            }

            var strmName = StrmFileName(stemRaw, $"Movie_{videoFile.Id}", hash, wholeName);
            var strmPath = ResolveStrmPath(movieDir, strmName, videoFile.Id, hash, usedPaths, isTaken, warnings);
            plan.Add(new PlannedStrm(videoFile.Id, strmPath, StreamUrl(streamBase, hash, videoFile.Id), Path.GetFileNameWithoutExtension(strmPath)));
        }

        return plan;
    }

    /// <summary>
    /// One .strm per video file in <paramref name="seriesDir"/>, laid out by season (season folder / episode file
    /// templates, collision and foreign-file rules). Ordinal order, and a fallback episode counter per season.
    /// </summary>
    public static List<PlannedStrm> PlanShowEpisodes(
        PluginConfiguration config,
        string seriesDir,
        Dictionary<string, string> showTokens,
        IReadOnlyList<TorrTorrentFile> videoFiles,
        string hash,
        string streamBase,
        Func<string, bool> isTaken,
        ICollection<string>? warnings = null,
        IReadOnlyDictionary<int, int>? seasonMap = null)
    {
        var plan = new List<PlannedStrm>();
        var seasonFolderTemplate = !string.IsNullOrWhiteSpace(config.ShowSeasonFolderTemplate) ? config.ShowSeasonFolderTemplate : DefaultSeasonFolderTemplate;
        var epFileTemplate = !string.IsNullOrWhiteSpace(config.ShowEpisodeFileTemplate) ? config.ShowEpisodeFileTemplate : DefaultEpisodeFileTemplate;

        var ordered = videoFiles.OrderBy(f => f.Path, NaturalOrder.Instance).ToList();

        // The season of the series, not of the files (a season released as a title of its own): every name below
        // (season folder, {Season}, {EpisodeTag}) and the planned season use it.
        var episodeInfos = ParseInPlanOrder(ordered.Select(f => f.Path).ToList(), seasonMap);

        var usedPaths = new HashSet<string>(PathComparer);
        for (var i = 0; i < ordered.Count; i++)
        {
            var videoFile = ordered[i];
            var epInfo = episodeInfos[i];

            var seasonTokens = new Dictionary<string, string>(showTokens)
            {
                ["Season"] = epInfo.SeasonNumber.ToString(CultureInfo.InvariantCulture),
                ["Season:00"] = epInfo.SeasonNumber.ToString("D2", CultureInfo.InvariantCulture),
                ["SeasonFolder"] = epInfo.FormatSeasonFolder()
            };

            var seasonFolderName = TitleCleaner.SanitizeFilenameOrEmpty(FormatTemplate(seasonFolderTemplate, seasonTokens));
            if (seasonFolderName.Length == 0)
            {
                seasonFolderName = epInfo.FormatSeasonFolder();
            }

            var seasonDir = Path.Combine(seriesDir, seasonFolderName);
            var epTag = epInfo.FormatEpisodeTag();
            var epTokens = new Dictionary<string, string>(seasonTokens)
            {
                ["Episode"] = epInfo.EpisodeNumber.ToString(CultureInfo.InvariantCulture),
                ["Episode:00"] = epInfo.EpisodeNumber.ToString("D2", CultureInfo.InvariantCulture),
                ["EpisodeTag"] = epTag
            };

            string stemRaw;
            if (config.EnableShowRenaming)
            {
                stemRaw = FormatTemplate(epFileTemplate, epTokens);
            }
            else
            {
                var origEpBase = BaseName(videoFile.Path);
                stemRaw = string.IsNullOrWhiteSpace(origEpBase)
                    ? $"Episode {epInfo.EpisodeNumber.ToString("D2", CultureInfo.InvariantCulture)}"
                    : origEpBase;
            }

            var strmFileName = StrmFileName(stemRaw, epTag, hash, wholeNameSanitized: true);
            var strmPath = ResolveStrmPath(seasonDir, strmFileName, videoFile.Id, hash, usedPaths, isTaken, warnings);
            plan.Add(new PlannedStrm(videoFile.Id, strmPath, StreamUrl(streamBase, hash, videoFile.Id), null, epInfo.SeasonNumber, epInfo.EpisodeNumber));
        }

        return plan;
    }

    /// <summary>One video file of a torrent with the season and episodes the plugin names it by.</summary>
    public sealed record EpisodeNumbers(string Path, int Season, int Episode, int LastEpisode);

    /// <summary>
    /// The episodes of a torrent's video files exactly as the plugin names them: numbers from the file names in natural
    /// order, numbers for files without any, and the season map applied (see <see cref="MapSeason"/>). Without a map: the
    /// files' own seasons ("raw" seasons). Whatever counts what a release brings (episodes added, files to mark fresh,
    /// releases superseded) should count with this, so that it agrees with the names written.
    /// </summary>
    public static List<EpisodeNumbers> EpisodesOf(IEnumerable<string> videoPaths, IReadOnlyDictionary<int, int>? seasonMap = null)
    {
        var ordered = videoPaths.OrderBy(p => p, NaturalOrder.Instance).ToList();
        var infos = ParseInPlanOrder(ordered, seasonMap);
        return ordered.Select((path, i) => new EpisodeNumbers(path, infos[i].SeasonNumber, infos[i].EpisodeNumber,
            infos[i].EndEpisodeNumber is { } end && end > infos[i].EpisodeNumber ? end : infos[i].EpisodeNumber)).ToList();
    }

    // The planner's reading of episode numbers, for paths already in natural order.
    private static List<EpisodeInfo> ParseInPlanOrder(IReadOnlyList<string> orderedPaths, IReadOnlyDictionary<int, int>? seasonMap)
    {
        var infos = orderedPaths.Select(p => EpisodeMatcher.ParseEpisodeInfo(p, 0)).ToList();
        EpisodeMatcher.AssignFallbackEpisodeNumbers(infos);
        foreach (var info in infos)
        {
            info.SeasonNumber = MapSeason(seasonMap, info.SeasonNumber);
        }

        return infos;
    }

    /// <summary>
    /// The season of the series for a season of a torrent's files: <paramref name="season"/> itself without a map, for a
    /// season the map does not name, and always for specials (season 0).
    /// </summary>
    public static int MapSeason(IReadOnlyDictionary<int, int>? seasonMap, int season) =>
        season > 0 && seasonMap != null && seasonMap.TryGetValue(season, out var mapped) && mapped > 0 ? mapped : season;

    /// <summary>
    /// A season map as the manifest keeps it, checked against the torrent's own seasons (<paramref name="rawSeasons"/>,
    /// from <see cref="EpisodesOf"/> without a map; null while the file list is not known). Refused (false, with the
    /// reason) when two seasons would become one, or when a season would become one the torrent already has and keeps:
    /// either way two different episodes would get the same name. True with null when there is no map to keep.
    /// </summary>
    public static bool TryNormalizeSeasonMap(IReadOnlyDictionary<int, int>? seasonMap, IEnumerable<int>? rawSeasons, out Dictionary<int, int>? normalized, out string? error)
    {
        normalized = NormalizeSeasonMap(seasonMap);
        error = null;
        if (normalized == null)
        {
            return true;
        }

        var merged = normalized.GroupBy(kv => kv.Value).FirstOrDefault(g => g.Count() > 1);
        if (merged != null)
        {
            error = $"Seasons {string.Join(" and ", merged.Select(kv => kv.Key).OrderBy(k => k))} would both become season {merged.Key}.";
        }
        else if (rawSeasons != null)
        {
            var map = normalized;
            var kept = rawSeasons.Where(s => s > 0 && !map.ContainsKey(s)).ToHashSet();
            var onto = map.Where(kv => kept.Contains(kv.Value)).OrderBy(kv => kv.Key).Select(kv => (int?)kv.Key).FirstOrDefault();
            if (onto is { } season)
            {
                error = $"Season {season} would become season {map[season]}, which the torrent already has.";
            }
        }

        if (error != null)
        {
            normalized = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// A season map as the manifest keeps it: only seasons above 0 on both sides that actually change (specials are
    /// never renumbered, nothing becomes a special); null when nothing is left. Not checked against a torrent's files:
    /// see <see cref="TryNormalizeSeasonMap"/>.
    /// </summary>
    public static Dictionary<int, int>? NormalizeSeasonMap(IReadOnlyDictionary<int, int>? seasonMap)
    {
        if (seasonMap == null)
        {
            return null;
        }

        var map = seasonMap.Where(kv => kv.Key > 0 && kv.Value > 0 && kv.Key != kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value);
        return map.Count == 0 ? null : map;
    }

    /// <summary>
    /// The season folder and file name of the series placeholder episode (S01E01), named like a real episode.
    /// </summary>
    public static (string SeasonFolder, string FileName) PlaceholderEpisode(PluginConfiguration config, Dictionary<string, string> showTokens, string seed)
    {
        var seasonFolderTemplate = !string.IsNullOrWhiteSpace(config.ShowSeasonFolderTemplate) ? config.ShowSeasonFolderTemplate : DefaultSeasonFolderTemplate;
        var epFileTemplate = !string.IsNullOrWhiteSpace(config.ShowEpisodeFileTemplate) ? config.ShowEpisodeFileTemplate : DefaultEpisodeFileTemplate;
        var epInfo = EpisodeMatcher.ParseEpisodeInfo("S01E01.mkv", 0);
        var seasonTokens = new Dictionary<string, string>(showTokens)
        {
            ["Season"] = epInfo.SeasonNumber.ToString(CultureInfo.InvariantCulture),
            ["Season:00"] = epInfo.SeasonNumber.ToString("D2", CultureInfo.InvariantCulture),
            ["SeasonFolder"] = epInfo.FormatSeasonFolder()
        };

        var seasonFolderName = TitleCleaner.SanitizeFilenameOrEmpty(FormatTemplate(seasonFolderTemplate, seasonTokens));
        if (seasonFolderName.Length == 0)
        {
            seasonFolderName = epInfo.FormatSeasonFolder();
        }

        var epTag = epInfo.FormatEpisodeTag();
        var epTokens = new Dictionary<string, string>(seasonTokens)
        {
            ["Episode"] = epInfo.EpisodeNumber.ToString(CultureInfo.InvariantCulture),
            ["Episode:00"] = epInfo.EpisodeNumber.ToString("D2", CultureInfo.InvariantCulture),
            ["EpisodeTag"] = epTag
        };

        return (seasonFolderName, StrmFileName(FormatTemplate(epFileTemplate, epTokens), epTag, seed, wholeNameSanitized: true));
    }

    /// <summary>
    /// Picks the path of a .strm to write. A name already used by another video file of the same plan, or already
    /// owned by a different torrent (or by a file that is not ours), is disambiguated instead of being overwritten.
    /// </summary>
    public static string ResolveStrmPath(
        string dir,
        string strmFileName,
        int fileId,
        string hash,
        HashSet<string> usedPaths,
        Func<string, bool> isTaken,
        ICollection<string>? warnings)
    {
        var first = Path.Combine(dir, strmFileName);
        var sameSyncCollision = usedPaths.Contains(first);
        if (!sameSyncCollision && !isTaken(first))
        {
            usedPaths.Add(first);
            return first;
        }

        var shortHash = hash[..8];
        var suffixes = sameSyncCollision
            ? new[] { $" [{fileId}]", $" [{shortHash}-{fileId}]" }
            : new[] { $" [{shortHash}]", $" [{shortHash}-{fileId}]" };

        string? chosen = null;
        foreach (var suffix in suffixes)
        {
            var candidate = Path.Combine(dir, InsertBeforeExtension(strmFileName, suffix));
            if (!usedPaths.Contains(candidate) && !isTaken(candidate))
            {
                chosen = candidate;
                break;
            }
        }

        // Every candidate is taken: reuse the last one (this torrent's own file, rewritten in place).
        chosen ??= Path.Combine(dir, InsertBeforeExtension(strmFileName, suffixes[^1]));

        warnings?.Add(sameSyncCollision
            ? $"Two video files of torrent {hash} map to the same .strm name '{strmFileName}'; writing '{Path.GetFileName(chosen)}' for file {fileId}"
            : $"'{strmFileName}' already belongs to another torrent in {dir}; writing '{Path.GetFileName(chosen)}' for torrent {hash}");

        usedPaths.Add(chosen);
        return chosen;
    }
}
