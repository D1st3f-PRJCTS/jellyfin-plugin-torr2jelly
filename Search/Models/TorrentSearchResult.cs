using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;

namespace Jellyfin.Plugin.Torr2Jelly.Search.Models;

public class TorrentSearchResult
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// True when <see cref="Id"/> names nothing a later search would find again: the indexer gave no id of its own and
    /// one was made up for this answer, or its id is a proxied download link (Prowlarr's <c>/{id}/download</c>,
    /// Jackett's <c>/dl/</c>), whose encrypted part differs in every answer.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IdIsGenerated { get; set; }

    /// <summary>Whether <paramref name="id"/> is a proxied download link rather than a lasting id.</summary>
    internal static bool IsProxiedLink(string? id) =>
        Uri.TryCreate(id, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        Search.ProwlarrLinks.IsDownloadPath(uri.AbsolutePath);
    public string Title { get; set; } = string.Empty;
    public long Size { get; set; }
    public string SizeFormatted { get; set; } = string.Empty;
    public int Seeders { get; set; }
    public int Peers { get; set; }
    public string Indexer { get; set; } = string.Empty;

    /// <summary>Download link for the browser. Never contains an <c>apikey</c> parameter (see <see cref="ProwlarrLinks.StripApiKey"/>).</summary>
    public string DownloadUrl { get; set; } = string.Empty;

    /// <summary>Magnet link. Synthesised from <see cref="InfoHash"/> when the indexer supplied none.</summary>
    public string MagnetUrl { get; set; } = string.Empty;

    /// <summary>Lowercase hex info-hash, or empty when unknown.</summary>
    public string InfoHash { get; set; } = string.Empty;

    /// <summary>
    /// The release's page on the tracker (Prowlarr's <c>infoUrl</c>, Torznab's <c>comments</c>), cleaned of keys: the
    /// one link that stays the same when the tracker replaces the release's .torrent (see <see cref="Engine.ReleaseOrigins"/>).
    /// Server side only.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DetailsUrl { get; set; }

    /// <summary>
    /// True only when the download does not count against the tracker's statistics: a download volume factor of
    /// exactly 0, or an exact <c>freeleech</c> flag. Half / silver / bronze / freeleech25|50|75 are not freeleech.
    /// </summary>
    public bool IsFreeleech { get; set; }

    /// <summary>The indexer's download volume factor (0 = free, 1 = full), when it reported one.</summary>
    public double? DownloadVolumeFactor { get; set; }

    public bool IsGold { get; set; }
    public List<string> Tags { get; set; } = new();
    public DateTime? PublishDate { get; set; }
    public List<int> Categories { get; set; } = new();
    public string? PosterUrl { get; set; }
    public string? ImdbId { get; set; }
    public int? TmdbId { get; set; }
    public int? TvdbId { get; set; }

    /// <summary>What the name says about the release (audio languages, resolution, HDR...); null when not read yet.</summary>
    public ReleaseLabelsDto? Labels { get; set; }

    private static readonly string[] SizeSuffixes = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };

    /// <summary>A shallow copy (lists shared): lets a result be redacted for one caller without touching cached results.</summary>
    public TorrentSearchResult ShallowCopy() => (TorrentSearchResult)MemberwiseClone();

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            bytes = 0;
        }

        int counter = 0;
        decimal number = bytes;
        // The suffix index is clamped so a huge value can never run past the array.
        while (number >= 1024m && counter < SizeSuffixes.Length - 1)
        {
            number /= 1024;
            counter++;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.0} {1}", number, SizeSuffixes[counter]);
    }
}
