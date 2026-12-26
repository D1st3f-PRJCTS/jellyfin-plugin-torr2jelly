using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Torr2Jelly.Api.Dtos;

/// <summary>
/// What a release name says about the release (see <c>Search.ReleaseLabels</c>). A hint, read from the name and the
/// indexer's tags: the torrent's files are not looked at.
/// </summary>
public sealed class ReleaseLabelsDto
{
    /// <summary>The audio languages the name lists (ISO 639-1, in the name's order; see <c>Search.AudioLanguages</c>).</summary>
    public List<string> AudioLanguages { get; set; } = new();

    /// <summary>The subtitle languages the name lists (ISO 639-1, in the name's order).</summary>
    public List<string> SubtitleLanguages { get; set; } = new();

    /// <summary>Whether the name lists <paramref name="code"/> among the audio languages.</summary>
    public bool HasAudio(string? code) => !string.IsNullOrEmpty(code) && AudioLanguages.Contains(code, StringComparer.Ordinal);

    /// <summary>Whether the name lists <paramref name="code"/> among the subtitle languages.</summary>
    public bool HasSubtitles(string? code) => !string.IsNullOrEmpty(code) && SubtitleLanguages.Contains(code, StringComparer.Ordinal);

    /// <summary>Kept for clients of an earlier release: Ukrainian among <see cref="AudioLanguages"/>. To be removed.</summary>
    [Obsolete("Use AudioLanguages.")]
    public bool Ukrainian => HasAudio("uk");

    /// <summary>Kept for clients of an earlier release: Ukrainian among <see cref="SubtitleLanguages"/>. To be removed.</summary>
    [Obsolete("Use SubtitleLanguages.")]
    public bool UkrainianSubtitles => HasSubtitles("uk");

    /// <summary>"2160p", "1440p", "1080p", "720p", "576p", "480p", or null when the name does not say.</summary>
    public string? Resolution { get; set; }

    /// <summary>Dynamic range formats named: "DV", "HDR10+", "HDR10", "HDR", "HLG". Empty for SDR or unknown.</summary>
    public List<string> Hdr { get; set; } = new();

    /// <summary>"Remux", "BluRay", "BDRip", "WEB-DL", "WEBRip", "HDRip", "HDTV", "DVDRip", "CAM", or null.</summary>
    public string? Source { get; set; }

    /// <summary>"HEVC", "AVC", "AV1", or null.</summary>
    public string? Codec { get; set; }

    /// <summary>How many episodes the release holds, when its name (or its .torrent) says.</summary>
    public int? EpisodeCount { get; set; }

    /// <summary>The size of one episode of a pack (size / <see cref="EpisodeCount"/>), when known.</summary>
    public long? SizePerEpisode { get; set; }
}

/// <summary>
/// One release an automatic pick (new episodes, placeholder movies, the switch to Ukrainian audio) looked at, and what
/// it made of it. <see cref="Picked"/>: this one was taken. <see cref="Rejection"/> null and not picked: acceptable,
/// but a better one was taken or its turn did not come. Otherwise <see cref="Rejection"/> is a fixed code.
/// </summary>
public sealed class PickCandidateDto
{
    public string Title { get; set; } = string.Empty;
    public string? Indexer { get; set; }
    public long Size { get; set; }
    public int Seeders { get; set; }
    public bool IsFreeleech { get; set; }
    public string? InfoHash { get; set; }

    /// <summary>The indexer's download link (never with an <c>apikey</c>), for "take this one".</summary>
    public string? DownloadUrl { get; set; }

    public string? MagnetUrl { get; set; }
    public ReleaseLabelsDto? Labels { get; set; }

    /// <summary>The quality profile's score (higher is better); null when the release never got that far.</summary>
    public double? Score { get; set; }

    public bool Picked { get; set; }

    /// <summary>
    /// Null, or one of: not_freeleech, no_seeders, id_conflict, id_missing, not_single_movie, title_or_year_mismatch,
    /// title_mismatch, wrong_season, nothing_new, already_held, other_release, no_torrent_file, no_ukrainian,
    /// resolution_too_high, too_large, too_small, dv_without_hdr, metadata_unavailable, hash_mismatch, unsafe_files,
    /// ambiguous_files, file_title_mismatch, no_wanted_episodes, ukr_external_only (Ukrainian audio only as a separate
    /// audio file), ukr_not_delivered (added once as Ukrainian and had none), season_numbering (a release of a season
    /// under its own title that cannot be renumbered safely), torrent_already_present, file_metadata_mismatch,
    /// torrserver_rejected, torrserver_unavailable, metadata_pending, write_failed, intake_superseded,
    /// recovery_pending, rollback_pending.
    /// </summary>
    public string? Rejection { get; set; }

    /// <summary>A short Ukrainian explanation ("1080p > 720p", "58.2 GB > 40 GB"), when there is more to say than the code.</summary>
    public string? RejectionDetail { get; set; }
}
