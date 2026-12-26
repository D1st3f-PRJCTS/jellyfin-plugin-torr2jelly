using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Collects what an automatic pick made of every release it looked at, for the "why is it not there" panel: each
/// release once (by its link), with its last verdict. A later stage overrides an earlier one (accepted by name, then
/// refused by its files); a pick is final.
/// </summary>
public sealed class PickRecorder
{
    public const int MaxKept = 20;

    private readonly Dictionary<string, PickCandidateDto> _byKey = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();

    public int Count => _byKey.Count;

    /// <summary>The release was found acceptable (not taken yet).</summary>
    public void Accept(TorrentSearchResult release, double score)
    {
        var entry = Entry(release);
        if (entry.Picked)
        {
            return;
        }

        entry.Rejection = null;
        entry.RejectionDetail = null;
        entry.Score = score;
    }

    public void Reject(TorrentSearchResult release, string code, string? detail = null, double? score = null)
    {
        var entry = Entry(release);
        if (entry.Picked)
        {
            return;
        }

        entry.Rejection = code;
        entry.RejectionDetail = detail;
        if (score != null)
        {
            entry.Score = score;
        }
    }

    public void Pick(TorrentSearchResult release)
    {
        var entry = Entry(release);
        entry.Picked = true;
        entry.Rejection = null;
        entry.RejectionDetail = null;
    }

    /// <summary>The verdict recorded for <paramref name="release"/> so far, if any.</summary>
    public PickCandidateDto? Find(TorrentSearchResult release) => _byKey.TryGetValue(Key(release), out var entry) ? entry : null;

    /// <summary>
    /// The releases to show (at most <see cref="MaxKept"/>): the one taken, the acceptable ones by score, then the
    /// refused ones, those that came closest first; and how many were refused for each reason, all of them counted.
    /// </summary>
    public (List<PickCandidateDto> Candidates, Dictionary<string, int> RejectionCounts) Build(int max = MaxKept)
    {
        var all = _order.Select(k => _byKey[k]).ToList();
        var counts = all.Where(c => c.Rejection != null)
            .GroupBy(c => c.Rejection!, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var shown = all
            .OrderByDescending(c => c.Picked)
            .ThenBy(c => c.Rejection == null ? 0 : 1)
            .ThenBy(c => Closeness(c.Rejection))
            .ThenByDescending(c => c.Score ?? double.MinValue)
            .ThenByDescending(c => c.Seeders)
            .Take(max)
            .ToList();
        return (shown, counts);
    }

    // How far a refused release got: refused by its files is closer than refused by the profile, which is closer than
    // being another title.
    private static int Closeness(string? code) => code switch
    {
        null => 0,
        "metadata_unavailable" or "hash_mismatch" or "ambiguous_files" or "file_title_mismatch" or "unsafe_files" or "no_wanted_episodes" or "preferred_audio_external_only"
            or "torrent_already_present" or "file_metadata_mismatch" or "torrserver_rejected" or "torrserver_unavailable"
            or "metadata_pending" or "write_failed" or "intake_superseded" or "recovery_pending" or "rollback_pending" => 1,
        "no_preferred_audio" or "resolution_too_high" or "too_large" or "too_small" or "dv_without_hdr" or "not_freeleech" or "no_seeders" or "season_numbering" => 2,
        "id_missing" or "nothing_new" or "already_held" or "other_release" or "no_torrent_file" or "wrong_season" or "preferred_audio_not_delivered" => 3,
        _ => 4
    };

    private PickCandidateDto Entry(TorrentSearchResult release)
    {
        var key = Key(release);
        if (_byKey.TryGetValue(key, out var entry))
        {
            // One indexer may file ids or a freeleech flag another one omits: keep what the copies tell.
            entry.IsFreeleech |= release.IsFreeleech;
            entry.Seeders = Math.Max(entry.Seeders, release.Seeders);
            return entry;
        }

        entry = new PickCandidateDto
        {
            Title = release.Title ?? string.Empty,
            Indexer = string.IsNullOrWhiteSpace(release.Indexer) ? null : release.Indexer,
            Size = release.Size,
            Seeders = release.Seeders,
            IsFreeleech = release.IsFreeleech,
            InfoHash = string.IsNullOrWhiteSpace(release.InfoHash) ? null : release.InfoHash,
            DownloadUrl = string.IsNullOrWhiteSpace(release.DownloadUrl) ? null : release.DownloadUrl,
            MagnetUrl = string.IsNullOrWhiteSpace(release.MagnetUrl) ? null : release.MagnetUrl,
            Labels = release.Labels ??= ReleaseLabels.Parse(release)
        };
        _byKey[key] = entry;
        _order.Add(key);
        return entry;
    }

    private static string Key(TorrentSearchResult release) =>
        !string.IsNullOrWhiteSpace(release.DownloadUrl) ? "u:" + release.DownloadUrl
        : !string.IsNullOrWhiteSpace(release.InfoHash) ? "h:" + release.InfoHash.ToLowerInvariant()
        : "t:" + release.Indexer + "|" + release.Title;
}
