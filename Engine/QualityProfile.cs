using System.Globalization;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// The user's quality and audio profile, as the automatic picks apply it. A rule the user set as a limit
/// (an audio language required, maximum resolution, size limits, no Dolby Vision without HDR10) refuses a release; a
/// preference only ranks it. The score is used after a release has proven to be the right title: identity is
/// checked before the profile, never weighed against it.
/// </summary>
public sealed class QualityProfile
{
    private const long Megabyte = 1024L * 1024;

    /// <summary>How far a release's own size may exceed a size limit before the files are read.</summary>
    internal const double LargeMargin = 1.25;

    /// <summary>The preferred audio language (ISO 639-1), or empty: the language is not weighed at all.</summary>
    public string AudioLanguage { get; init; } = string.Empty;

    /// <summary>"required" (a release without the language is refused) or "preferred" (it is ranked first).</summary>
    public string AudioMode { get; init; } = "preferred";
    public int MaxResolution { get; init; }
    public string Hdr { get; init; } = "any";
    public bool RejectDolbyVisionWithoutHdr { get; init; }
    public long MinMovieBytes { get; init; }
    public long MaxMovieBytes { get; init; }
    public long MaxEpisodeBytes { get; init; }

    /// <summary>Whether a release has to carry the preferred audio language.</summary>
    public bool RequiresLanguage => AudioLanguage.Length > 0 && AudioMode == "required";

    public static QualityProfile FromConfig(PluginConfiguration? config)
    {
        config ??= new PluginConfiguration();
        return new QualityProfile
        {
            AudioLanguage = AudioLanguages.Normalize(config.PreferredAudioLanguage),
            AudioMode = string.Equals(config.PreferredAudioMode?.Trim(), "required", StringComparison.OrdinalIgnoreCase) ? "required" : "preferred",
            MaxResolution = Math.Max(0, config.QualityMaxResolution),
            Hdr = (config.QualityHdrPreference ?? "any").Trim().ToLowerInvariant(),
            RejectDolbyVisionWithoutHdr = config.QualityRejectDolbyVisionWithoutHdr,
            MinMovieBytes = Math.Max(0, config.QualityMinMovieSizeMb) * Megabyte,
            MaxMovieBytes = Math.Max(0, config.QualityMaxMovieSizeMb) * Megabyte,
            MaxEpisodeBytes = Math.Max(0, config.QualityMaxEpisodeSizeMb) * Megabyte
        };
    }

    public static QualityProfile Current => FromConfig(Plugin.Instance?.Configuration);

    /// <summary>The same profile with the audio language left out: neither required nor ranked (the picture rules stay).</summary>
    public QualityProfile WithoutLanguage() => new()
    {
        AudioLanguage = string.Empty,
        AudioMode = AudioMode,
        MaxResolution = MaxResolution,
        Hdr = Hdr,
        RejectDolbyVisionWithoutHdr = RejectDolbyVisionWithoutHdr,
        MinMovieBytes = MinMovieBytes,
        MaxMovieBytes = MaxMovieBytes,
        MaxEpisodeBytes = MaxEpisodeBytes
    };

    /// <summary>The verdict on one release: a rejection code (with a short explanation), or null and a score.</summary>
    public readonly record struct Verdict(string? Rejection, string? Detail, double Score)
    {
        public bool Accepted => Rejection == null;
    }

    /// <summary>
    /// Judges <paramref name="release"/> by its name. <paramref name="episode"/> selects the episode size limit, applied
    /// to <see cref="ReleaseLabelsDto.SizePerEpisode"/>; the exact size check comes once the files are known
    /// (<see cref="CheckSize"/>). <paramref name="forceLanguage"/>: the release must carry the preferred audio
    /// language whatever the mode says (the switch to a version in that language).
    /// </summary>
    public Verdict Evaluate(TorrentSearchResult release, bool episode, bool forceLanguage = false)
    {
        var labels = release.Labels ??= ReleaseLabels.Parse(release);
        if (AudioLanguage.Length > 0 && (RequiresLanguage || forceLanguage) && !labels.HasAudio(AudioLanguage))
        {
            return new Verdict("no_preferred_audio", labels.HasSubtitles(AudioLanguage) ? "лише субтитри мовою «" + AudioLanguages.NameOf(AudioLanguage) + "»" : null, 0);
        }

        var height = ReleaseLabels.Height(labels);
        if (MaxResolution > 0 && height > MaxResolution)
        {
            return new Verdict("resolution_too_high", $"{height}p > {MaxResolution}p", 0);
        }

        if (RejectDolbyVisionWithoutHdr && labels.Hdr.Contains("DV") && !labels.Hdr.Any(h => h is "HDR10" or "HDR10+" or "HDR"))
        {
            return new Verdict("dv_without_hdr", "Dolby Vision без шару HDR10", 0);
        }

        // Before the .torrent is read only the release's size is known: the whole torrent (extras, other audio,
        // samples), or for a pack an estimate per episode. "Too small" is certain from it (a file is never larger than
        // its torrent); "too large" only past a margin, and exactly once the files are known (CheckSize).
        var size = episode ? labels.SizePerEpisode : release.Size > 0 ? release.Size : null;
        if (size is > 0)
        {
            if (!episode && MinMovieBytes > 0 && size < MinMovieBytes)
            {
                return new Verdict("too_small", $"{Gb(size.Value)} < {Gb(MinMovieBytes)}", 0);
            }

            var max = episode ? MaxEpisodeBytes : MaxMovieBytes;
            if (max > 0 && size > max * LargeMargin)
            {
                return new Verdict("too_large", $"≈{Gb(size.Value)} > {Gb(max)}{(episode ? " на серію" : string.Empty)}", 0);
            }
        }

        return new Verdict(null, null, Score(release, labels));
    }

    /// <summary>Whether the labels list the preferred audio language (false when none is preferred).</summary>
    public bool HasPreferredAudio(ReleaseLabelsDto? labels) => AudioLanguage.Length > 0 && labels?.HasAudio(AudioLanguage) == true;

    /// <summary>The size limits alone, for a size learnt from the torrent's files; null when <paramref name="bytes"/> fits.</summary>
    public Verdict? CheckSize(long? bytes, bool episode)
    {
        if (bytes is not > 0)
        {
            return null;
        }

        var max = episode ? MaxEpisodeBytes : MaxMovieBytes;
        if (max > 0 && bytes > max)
        {
            return new Verdict("too_large", $"{Gb(bytes.Value)} > {Gb(max)}{(episode ? " на серію" : string.Empty)}", 0);
        }

        if (!episode && MinMovieBytes > 0 && bytes < MinMovieBytes)
        {
            return new Verdict("too_small", $"{Gb(bytes.Value)} < {Gb(MinMovieBytes)}", 0);
        }

        return null;
    }

    /// <summary>
    /// Higher is better. The preferred audio language (when set) outweighs everything else; then the picture (resolution,
    /// HDR as the profile asks, source) and the swarm (seeders start the stream sooner) weigh about the same.
    /// </summary>
    public double Score(TorrentSearchResult release, ReleaseLabelsDto labels)
    {
        double score = 0;
        if (HasPreferredAudio(labels))
        {
            score += 100;
        }

        score += ReleaseLabels.Height(labels) switch
        {
            >= 2160 => 20,
            >= 1440 => 17,
            >= 1080 => 15,
            >= 720 => 10,
            > 0 => 4,
            _ => 8
        };

        var hdr = labels.Hdr.Count > 0;
        score += Hdr switch
        {
            "prefer" => hdr ? 15 : 0,
            "avoid" => hdr ? -15 : 0,
            _ => 0
        };

        score += labels.Source switch
        {
            "Remux" or "BluRay" => 4,
            "WEB-DL" => 3,
            "BDRip" or "WEBRip" => 2,
            "CAM" => -40,
            _ => 0
        };

        score += 3 * Math.Log2(Math.Max(0, release.Seeders) + 1);
        return Math.Round(score, 1);
    }

    private static string Gb(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
}
