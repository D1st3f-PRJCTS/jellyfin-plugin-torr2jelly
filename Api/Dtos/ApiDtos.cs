using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Api.Dtos;

public class AddTorrentRequestDto
{
    public string Link { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Category { get; set; }
    public string? PosterUrl { get; set; }
    public int? TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public bool SyncNow { get; set; } = true;
}

public class RecategorizeTorrentRequestDto
{
    public string Category { get; set; } = string.Empty;
    public string? CustomTitle { get; set; }
}

public class ServerLibraryDto
{
    public string Name { get; set; } = string.Empty;
    public string CollectionType { get; set; } = string.Empty;
    public string Type { get; set; } = "movie"; // "movie" or "show"
    public List<string> Locations { get; set; } = new();
    public string PrimaryLocation { get; set; } = string.Empty;
}

public class PluginStatusDto
{
    public bool IsDaemonRunning { get; set; }
    public string DaemonVersion { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
    public string EffectiveUrl { get; set; } = string.Empty;
    public string StreamBaseUrl { get; set; } = string.Empty;
    public int ActiveTorrentsCount { get; set; }
    public int CacheSizeMb { get; set; }
    public bool UseDiskCache { get; set; }
    public string DiskCachePath { get; set; } = string.Empty;

    /// <summary>Category folders nothing is written to right now, with the reason (a disk that is not mounted, ...).</summary>
    public Dictionary<string, string> LibraryProblems { get; set; } = new();

    /// <summary>Torrents whose place in the library the manifest records.</summary>
    public int LibraryTorrents { get; set; }

    /// <summary>When the library on disk was first recorded in the manifest; null before the first sync after the update.</summary>
    public DateTime? LibraryAdoptedUtc { get; set; }

    /// <summary>What the library engine wants an administrator to know (renumbered torrents, interrupted updates set aside).</summary>
    public List<string> LibraryNotices { get; set; } = new();
}

public class TestConnectionRequestDto
{
    public string Service { get; set; } = string.Empty; // "prowlarr", "torznab", "torrserver"
    public string? Url { get; set; }
    public string? ApiKey { get; set; }
}

/// <summary>Form of <c>POST Torrents/File</c> (multipart/form-data): a .torrent file instead of a link.</summary>
public class AddTorrentFileForm
{
    public IFormFile? File { get; set; }
    public string? Title { get; set; }
    public string? Category { get; set; }
    public string? ImdbId { get; set; }
    public int? TmdbId { get; set; }
    public bool SyncNow { get; set; } = true;
}

/// <summary>Form of <c>POST Items/{id}/AlternateStream/File</c>.</summary>
public class AddAlternateStreamFileForm
{
    public IFormFile? File { get; set; }
    public bool ReplaceExisting { get; set; }
    public string? OldTorrentHash { get; set; }
    public string? TorrentTitle { get; set; }
}

/// <summary>Form of <c>POST Items/{id}/SeriesTorrent/File</c>.</summary>
public class AddSeriesTorrentFileForm
{
    public IFormFile? File { get; set; }
    public string? TorrentTitle { get; set; }
}

public class AddAlternateStreamRequestDto
{
    public string Link { get; set; } = string.Empty;
    public Guid? TargetItemId { get; set; }
    public string? TargetFolderPath { get; set; }
    public string? QualityTag { get; set; }
    public int? Seeders { get; set; }
    public string? Tracker { get; set; }
    public bool ReplaceExisting { get; set; } = false;
    public string? OldTorrentHash { get; set; }
    public string? LocalizedTitle { get; set; }
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public int? TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public string? TorrentTitle { get; set; }
}

public class AlternateStreamResultDto
{
    public bool Success { get; set; }
    public string TorrentHash { get; set; } = string.Empty;
    public string StrmFilePath { get; set; } = string.Empty;
    public string VersionLabel { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
}

public class AddSeriesTorrentRequestDto
{
    public string Link { get; set; } = string.Empty;
    public string? TorrentTitle { get; set; }
}

/// <summary>Why <see cref="SeriesTorrentResultDto.Success"/> is false. Server-side only: never serialised.</summary>
public enum SeriesTorrentFailure
{
    None = 0,

    /// <summary>The torrent has no usable info-hash (TorrServer answered with something unexpected).</summary>
    InvalidHash,

    /// <summary>The series folder is missing, outside the managed roots, or is a root itself.</summary>
    InvalidTarget,

    /// <summary>The torrent is already registered as an alternate stream or to another folder, or lives elsewhere in the library.</summary>
    Conflict,

    /// <summary>The torrent's file list holds no video file.</summary>
    NoVideoFiles,

    /// <summary>Writing the .strm files failed (details are in the log).</summary>
    WriteFailed,

    /// <summary>The season map would give two episodes the same name (two seasons onto one, or onto a season the torrent keeps).</summary>
    InvalidSeasonMap
}

public class SeriesTorrentResultDto
{
    public bool Success { get; set; }
    public string TorrentHash { get; set; } = string.Empty;

    /// <summary>Number of episode .strm files of this torrent that are in place in the series folder after the call.</summary>
    public int EpisodesWritten { get; set; }

    /// <summary>TorrServer has not loaded the file list yet: nothing was written now, the episodes appear on the next sync.</summary>
    public bool Pending { get; set; }

    public string? Message { get; set; }

    [JsonIgnore]
    public SeriesTorrentFailure Failure { get; set; }
}

/// <summary>Body of <c>POST Plugins/Torr2Jelly/Placeholders</c>: movies to create library placeholders for.</summary>
public class CreatePlaceholdersRequestDto
{
    public List<PlaceholderItemDto> Items { get; set; } = new();
}

public class PlaceholderItemDto
{
    public string Category { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int? Year { get; set; }
    public string ImdbId { get; set; } = string.Empty;
    public int? TmdbId { get; set; }

    /// <summary>"movie" (default) or "series".</summary>
    public string? Kind { get; set; }

    public int? TvdbId { get; set; }
}

public class CreatePlaceholdersResponseDto
{
    public List<PlaceholderResultDto> Results { get; set; } = new();
}

/// <summary>
/// Per-item outcome: <see cref="Status"/> is "created", "exists" or "error"; <see cref="Reason"/> is a fixed code.
/// <see cref="ImdbId"/> echoes the request's IMDb id (kept for compatibility); <see cref="Key"/> is whichever id was used.
/// </summary>
public class PlaceholderResultDto
{
    public string ImdbId { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = "movie";
    public string Status { get; set; } = string.Empty;
    public string? Folder { get; set; }
    public string? Reason { get; set; }
}

/// <summary>One TMDb match (<c>GET Tmdb/Search</c>).</summary>
public class TmdbResultDto
{
    public int TmdbId { get; set; }

    /// <summary>"movie" or "series".</summary>
    public string Kind { get; set; } = "movie";

    public string Title { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? Overview { get; set; }
    public string? PosterUrl { get; set; }
    public bool InLibrary { get; set; }

    /// <summary>"stream", "placeholder" or null.</summary>
    public string? InLibraryAs { get; set; }

    /// <summary>A copy that can be annotated without touching a cached original.</summary>
    public TmdbResultDto Clone() => (TmdbResultDto)MemberwiseClone();
}

public class TmdbTestRequestDto
{
    public string? ApiKey { get; set; }
}

public class TmdbTestResultDto
{
    public bool Ok { get; set; }
    public string? Code { get; set; }
}

public class FromTitlesRequestDto
{
    public List<string> Lines { get; set; } = new();

    /// <summary>"auto" (default), "movie" or "series".</summary>
    public string? Kind { get; set; }

    public string? Category { get; set; }
}

public class FromTitlesResponseDto
{
    public List<FromTitlesLineResultDto> Results { get; set; } = new();
}

public class FromTitlesLineResultDto
{
    public string Line { get; set; } = string.Empty;

    /// <summary>"created", "exists", "ambiguous", "not_found" or "error".</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>"movie", "series" or null.</summary>
    public string? Kind { get; set; }

    public int TmdbId { get; set; }
    public string? Title { get; set; }
    public int? Year { get; set; }
    public string? Folder { get; set; }
    public string? Reason { get; set; }

    /// <summary>Only for "ambiguous": up to 3 candidates.</summary>
    public List<TmdbResultDto>? Candidates { get; set; }
}

public class MovieStreamInfoDto
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? TorrentHash { get; set; }
    public string VersionLabel { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }

    /// <summary>Size of the torrent in TorrServer; null when TorrServer is unreachable or does not know the hash.</summary>
    public long? SizeBytes { get; set; }

    /// <summary>Connected seeders reported by TorrServer; null when 0 or unknown.</summary>
    public int? Seeders { get; set; }

    /// <summary>Peers reported by TorrServer; null when 0 or unknown.</summary>
    public int? Peers { get; set; }

    /// <summary>The torrent's title in TorrServer; null when unknown.</summary>
    public string? TorrentTitle { get; set; }
}

public class MovieAlternativesResponseDto
{
    public Guid ItemId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string OriginalTitle { get; set; } = string.Empty;
    public int? Year { get; set; }
    public string? ImdbId { get; set; }
    public int? TmdbId { get; set; }

    /// <summary>The item's first title that the indexers can be searched for (empty when it has none).</summary>
    public string SearchQuery { get; set; } = string.Empty;

    public List<MovieStreamInfoDto> ExistingStreams { get; set; } = new();
    public List<TorrentSearchResult> Alternatives { get; set; } = new();
}

/// <summary>
/// Body of <c>POST Library/SeriesMerge</c>: merge <see cref="SourceDirs"/> into <see cref="TargetDir"/>. Without
/// <see cref="ConfirmToken"/> it is a dry run that returns the plan and its token; with the token of that plan the merge
/// is done (refused when the folders changed meanwhile).
/// </summary>
public class SeriesMergeRequestDto
{
    public string TargetDir { get; set; } = string.Empty;

    public List<string> SourceDirs { get; set; } = new();

    public string? ConfirmToken { get; set; }
}
