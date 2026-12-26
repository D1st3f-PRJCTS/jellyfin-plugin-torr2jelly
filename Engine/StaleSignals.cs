using System.Text;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// The signals that a torrent is no longer its release's current torrent, read from searches and tracker answers,
/// and the rule that turns them into a verdict (see <see cref="StaleReleaseService"/>). Strongest first:
/// <list type="bullet">
/// <item>the tracker answers the torrent's announce with "not registered" or "frozen" (closed, absorbed, duplicate),
/// twice in a row (<see cref="Classify"/>);</item>
/// <item>the release's page lists another .torrent: another info-hash, or another size (<see cref="Observe"/>);</item>
/// <item>the release's page is gone from the search, three times over two days, while the indexer answered;</item>
/// <item>nobody seeds it for a week, as the tracker answers the engine's announce probes.</item>
/// </list>
/// One weak signal never makes a torrent stale: a missing page needs a second signal.
/// </summary>
public static class StaleSignals
{
    public const string Unregistered = "unregistered";
    public const string Frozen = "frozen";
    public const string Pending = "pending";

    /// <summary>Signal codes, as <see cref="StaleEntryDto.Signals"/> lists them.</summary>
    public const string SignalTrackerUnregistered = "tracker_unregistered";
    public const string SignalTrackerFrozen = "tracker_frozen";
    public const string SignalTrackerPending = "tracker_pending";
    public const string SignalReuploaded = "reuploaded";
    public const string SignalMissing = "missing";
    public const string SignalNoSeeders = "no_seeders";

    internal const int ConfirmingFails = 2;
    internal static readonly TimeSpan ConfirmAfter = TimeSpan.FromHours(6);
    internal const int MissingChecks = 3;
    internal static readonly TimeSpan MissingFor = TimeSpan.FromHours(48);
    internal static readonly TimeSpan NoSeedersFor = TimeSpan.FromDays(7);

    // The same .torrent listed twice: sizes this close (listings round), at least a megabyte apart to count as another.
    private const double SameSizeTolerance = 0.0005;
    private const long SameSizeMinimum = 1L << 20;

    // Recognising a torrent added before its page was recorded: the listed size of a page is the torrent's size give or
    // take what the listing rounds (a few hundredths of a percent seen on the trackers in use).
    private const double RecognizeTolerance = 0.0003;

    private static readonly string[] UnregisteredWords =
    {
        "not registered", "unregistered", "torrent not found", "unknown torrent", "torrent does not exist", "torrent doesn't exist",
        "no such torrent", "не зареєстр", "не зарегистр", "не знайдено торент", "торрент не найден"
    };

    private static readonly string[] FrozenWords =
    {
        "frozen", "заморож", "consumed", "absorbed", "поглин", "поглощ", "trumped"
    };

    // Words that also appear in network errors ("connection closed"): only with "torrent" in the same answer.
    private static readonly string[] FrozenTorrentWords =
    {
        "closed", "deleted", "removed", "duplicate", "закрит", "видалено", "удален", "повтор"
    };

    // ------------------------------------------------------------------------------------------------------------
    // Tracker answers
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What one tracker failure reason says about the torrent: <see cref="Unregistered"/>, <see cref="Frozen"/>,
    /// <see cref="Pending"/> (in moderation: it comes back), or null for an answer about something else (the network,
    /// the passkey, the client, a rate limit).
    /// </summary>
    public static string? Classify(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        var text = error.ToLowerInvariant();
        if (text.Contains("pending", StringComparison.Ordinal) || text.Contains("moderation", StringComparison.Ordinal) || text.Contains("модерац", StringComparison.Ordinal))
        {
            return Pending;
        }

        if (UnregisteredWords.Any(w => text.Contains(w, StringComparison.Ordinal)))
        {
            return Unregistered;
        }

        if (FrozenWords.Any(w => text.Contains(w, StringComparison.Ordinal)))
        {
            return Frozen;
        }

        var aboutTorrent = text.Contains("torrent", StringComparison.Ordinal) || text.Contains("торент", StringComparison.Ordinal) ||
                           text.Contains("торрент", StringComparison.Ordinal) || text.Contains("роздач", StringComparison.Ordinal) ||
                           text.Contains("раздач", StringComparison.Ordinal);
        return aboutTorrent && FrozenTorrentWords.Any(w => text.Contains(w, StringComparison.Ordinal)) ? Frozen : null;
    }

    /// <summary>What a torrent's trackers answered, summed up.</summary>
    /// <param name="Verdict">The strongest verdict of a tracker (<see cref="Classify"/>); null when one answered fine or none said anything about the torrent.</param>
    /// <param name="Fails">Failed announces in a row of the tracker with that verdict.</param>
    /// <param name="OkSeeders">The seeders the trackers that answered fine reported (null when none did).</param>
    public sealed record TrackerSummary(string? Verdict, int Fails, string? Message, DateTime? AtUtc, bool AnyOk, int? OkSeeders = null);

    /// <summary>Null when there is nothing to say (no tracker answered yet).</summary>
    public static TrackerSummary? Summarize(IReadOnlyList<TorrTrackerStatus>? trackers)
    {
        var answered = trackers?.Where(t => t != null && t.At > 0).ToList();
        if (answered == null || answered.Count == 0)
        {
            return null;
        }

        var at = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(answered.Max(t => t.At), 0, 253402300799)).UtcDateTime;

        // One tracker that still knows the torrent is enough: it is announced somewhere.
        if (answered.Any(t => t.Ok))
        {
            return new TrackerSummary(null, 0, null, at, true, answered.Where(t => t.Ok).Max(t => t.Seeders));
        }

        var classified = answered.Select(t => (Tracker: t, Verdict: Classify(t.Error))).Where(x => x.Verdict != null).ToList();
        foreach (var verdict in new[] { Unregistered, Frozen, Pending })
        {
            var those = classified.Where(x => x.Verdict == verdict).ToList();
            if (those.Count > 0)
            {
                var worst = those.OrderByDescending(x => x.Tracker.Fails).First().Tracker;
                return new TrackerSummary(verdict, Math.Max(1, worst.Fails), Mask(worst.Error), at, false);
            }
        }

        return new TrackerSummary(null, 0, Mask(answered.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Error))?.Error), at, false);
    }

    // Long runs of letters and digits in a tracker's answer: an info-hash, a passkey, a token. Never kept.
    private static readonly System.Text.RegularExpressions.Regex LongToken =
        new(@"[A-Za-z0-9+/=_%\-]{20,}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A tracker's answer as it may be kept and shown: long tokens masked, at most 200 characters.</summary>
    internal static string? Mask(string? error) =>
        string.IsNullOrEmpty(error) ? error : Truncate(LongToken.Replace(error, "…"), 200);

    // ------------------------------------------------------------------------------------------------------------
    // Searches
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Whether a listing of a release's page is the torrent the page listed when it was recorded.</summary>
    public static bool SameTorrent(TorrentSearchResult listed, ReleaseTopic topic, string hash)
    {
        if (!string.IsNullOrWhiteSpace(listed.InfoHash))
        {
            return TorrentHash.Equal(listed.InfoHash, hash);
        }

        if (topic.Size <= 0 || listed.Size <= 0)
        {
            return true; // nothing tells them apart: the page is there
        }

        return Math.Abs(listed.Size - topic.Size) <= Math.Max((long)(topic.Size * SameSizeTolerance), SameSizeMinimum);
    }

    /// <summary>What one search showed of a torrent's release pages.</summary>
    /// <param name="Seen">Pages that still list the torrent.</param>
    /// <param name="Replaced">Pages that list another .torrent instead.</param>
    /// <param name="Missing">Pages missing from an answer that would have shown them.</param>
    /// <param name="Inconclusive">Pages missing from an answer that may simply not reach them (the indexer gave nothing, or only newer releases).</param>
    /// <param name="SeenSeeders">The most seeders a page that lists the torrent reported.</param>
    /// <param name="Replacement">The page's new listing (the newest, when several).</param>
    /// <param name="ReplacedExact">
    /// A page lists another info-hash, so "another torrent" is certain, and that settles it: the page is the one the
    /// torrent was downloaded from, or no other page of the release is missing or unanswered (a mirror re-uploaded
    /// while the torrent's own tracker said nothing is not enough on its own).
    /// </param>
    /// <param name="NewTopics">Other pages that list the very torrent (same info-hash), to watch as well.</param>
    public sealed record Observation(
        int Seen, int Replaced, int Missing, int Inconclusive, int? SeenSeeders,
        TorrentSearchResult? Replacement, bool ReplacedExact, IReadOnlyList<ReleaseTopic> NewTopics);

    public static Observation Observe(ReleaseOrigin origin, string hash, IReadOnlyList<TorrentSearchResult> results)
    {
        int seen = 0, replaced = 0, missing = 0, inconclusive = 0;
        int? seeders = null;
        TorrentSearchResult? replacement = null;
        var exactSource = false;
        var exactMirror = false;
        foreach (var topic in origin.Topics)
        {
            var page = results.Where(r => SameIndexer(r.Indexer, topic.Indexer) && string.Equals(ReleaseOrigins.TopicKeyOf(r), topic.Key, StringComparison.Ordinal)).ToList();
            var same = page.Where(r => SameTorrent(r, topic, hash)).ToList();
            if (same.Count > 0)
            {
                seen++;
                seeders = Math.Max(seeders ?? 0, same.Max(r => r.Seeders));
            }
            else if (page.Count > 0)
            {
                replaced++;
                var newest = page.OrderByDescending(r => r.PublishDate ?? DateTime.MinValue).ThenByDescending(r => r.Seeders).First();
                if (replacement == null || (newest.PublishDate ?? DateTime.MinValue) > (replacement.PublishDate ?? DateTime.MinValue))
                {
                    replacement = newest;
                }

                // A listing with an info-hash that is not ours is another torrent for certain.
                if (!string.IsNullOrWhiteSpace(newest.InfoHash))
                {
                    exactSource |= topic.Source;
                    exactMirror |= !topic.Source;
                }
            }
            else if (Answered(topic, results))
            {
                missing++;
            }
            else
            {
                inconclusive++;
            }
        }

        var known = origin.Topics.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        var others = results
            .Where(r => !string.IsNullOrWhiteSpace(r.InfoHash) && TorrentHash.Equal(r.InfoHash, hash))
            .Select(ReleaseOrigins.TopicOf)
            .Where(t => t != null && known.Add(t.Key))
            .Select(t => t!)
            .ToList();
        var exact = exactSource || (exactMirror && missing == 0 && inconclusive == 0);
        return new Observation(seen, replaced, missing, inconclusive, seeders, replacement, exact, others);
    }

    /// <summary>
    /// Whether the indexer's answer would have listed the page: it answered at all, and either reaches back to the
    /// page's date or is short enough not to be cut off.
    /// </summary>
    internal static bool Answered(ReleaseTopic topic, IReadOnlyList<TorrentSearchResult> results)
    {
        var own = results.Where(r => SameIndexer(r.Indexer, topic.Indexer)).ToList();
        if (own.Count == 0)
        {
            return false;
        }

        if (topic.PublishedUtc is { } published && own.Any(r => r.PublishDate is { } date && date.ToUniversalTime() <= published))
        {
            return true;
        }

        return own.Count < 30 && results.Count < 50;
    }

    /// <summary>
    /// The pages that list torrent <paramref name="hash"/> in a search, for a torrent whose page was never recorded:
    /// a listing with its info-hash; a listing without one of exactly the size of such a listing (the same .torrent on
    /// another tracker); else a listing of the torrent's size give or take the listing's rounding that carries the
    /// torrent's own name (or is the only one of about that size).
    /// </summary>
    /// <remarks>
    /// Last, for a season release only: a listing that is the same release at a later moment (<see cref="SameReleaseLater"/>,
    /// published after the torrent was added) is its page with a new .torrent; it is recorded with the torrent's own
    /// size and name, so the next look sees the page re-uploaded. Never without the time the torrent was added: a
    /// listing of the same name could then just as well be an older copy of the release.
    /// </remarks>
    /// <param name="sameTitle">
    /// Whether a listing is the torrent's movie or series at all (ids, or the exact title): every recognition but the one
    /// by info-hash needs it, so that a size that happens to match never ties the torrent to another title's page.
    /// </param>
    public static List<ReleaseTopic> Recognize(
        string hash, string? torrentTitle, long torrentSize, IReadOnlyList<TorrentSearchResult> results, DateTime? addedUtc = null,
        Func<TorrentSearchResult, bool>? sameTitle = null)
    {
        sameTitle ??= _ => true;
        var topics = RecognizeListed(hash, torrentTitle, torrentSize, results, sameTitle);
        if (topics.Count > 0 || string.IsNullOrWhiteSpace(torrentTitle) || addedUtc == null)
        {
            return topics;
        }

        return results
            .Where(r => string.IsNullOrWhiteSpace(r.InfoHash) || !TorrentHash.Equal(r.InfoHash, hash))
            .Where(r => SameReleaseLater(torrentTitle, r.Title) && (r.PublishDate?.ToUniversalTime() ?? DateTime.MinValue) > addedUtc && sameTitle(r))
            .Select(ReleaseOrigins.TopicOf)
            .Where(t => t != null)
            .Select(t => { t!.Size = torrentSize; t.Title = torrentTitle; t.InfoHash = null; t.PublishedUtc = null; return t; })
            .GroupBy(t => t.Key, StringComparer.Ordinal).Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// Whether <paramref name="later"/> names the season release <paramref name="earlier"/> names, at another moment: the
    /// same seasons, the same years, and the same name once the counters are gone ("Show (S2E1) (2026) WEB-DL 1080p"
    /// and "Show (S2E1-3) (2026) WEB-DL 1080p"). Never for a name without a season.
    /// </summary>
    public static bool SameReleaseLater(string? earlier, string? later)
    {
        var a = SeasonTag.Parse(earlier);
        var b = SeasonTag.Parse(later);
        return a.Seasons.Count > 0 && a.Seasons.SetEquals(b.Seasons) &&
               SeasonTag.ReleaseKey(earlier) == SeasonTag.ReleaseKey(later) &&
               Years(earlier).SetEquals(Years(later));
    }

    private static HashSet<int> Years(string? title)
    {
        var years = new HashSet<int>();
        foreach (System.Text.RegularExpressions.Match match in YearPattern.Matches(title ?? string.Empty))
        {
            years.Add(int.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture));
        }

        return years;
    }

    private static readonly System.Text.RegularExpressions.Regex YearPattern =
        new(@"(?<!\d)(?:19|20)\d{2}(?!\d)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static List<ReleaseTopic> RecognizeListed(string hash, string? torrentTitle, long torrentSize, IReadOnlyList<TorrentSearchResult> results, Func<TorrentSearchResult, bool> sameTitle)
    {
        var found = new List<TorrentSearchResult>();
        var byHash = results.Where(r => !string.IsNullOrWhiteSpace(r.InfoHash) && TorrentHash.Equal(r.InfoHash, hash)).ToList();
        found.AddRange(byHash);
        foreach (var size in byHash.Select(r => r.Size).Where(s => s > 0).Distinct())
        {
            found.AddRange(results.Where(r => string.IsNullOrWhiteSpace(r.InfoHash) && r.Size == size && sameTitle(r)));
        }

        if (found.Count == 0 && torrentSize > 0)
        {
            var near = results.Where(r => string.IsNullOrWhiteSpace(r.InfoHash) && r.Size > 0 &&
                                          Math.Abs(r.Size - torrentSize) <= torrentSize * RecognizeTolerance && sameTitle(r)).ToList();
            var named = near.Where(r => SameName(r.Title, torrentTitle)).ToList();
            if (named.Count > 0)
            {
                found.AddRange(named);
            }
            else if (near.Count == 1 && results.Count(r => r.Size > 0 && Math.Abs(r.Size - torrentSize) <= torrentSize * 0.02) == 1)
            {
                found.AddRange(near);
            }
        }

        return found.Select(ReleaseOrigins.TopicOf).Where(t => t != null).Select(t => t!)
            .GroupBy(t => t.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();
    }

    /// <summary>Whether two release names are the same release (letters and digits only; a file name's extension ignored).</summary>
    public static bool SameName(string? a, string? b)
    {
        var left = NameKey(a);
        var right = NameKey(b);
        return left.Length > 0 && (left == right || (SeasonTag.ReleaseKey(a) is { Length: > 0 } ka && ka == SeasonTag.ReleaseKey(b)));
    }

    private static string NameKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var text = name.Trim();
        if (EpisodeMatcher.IsVideoFile(text))
        {
            text = Path.GetFileNameWithoutExtension(text);
        }

        var builder = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    internal static bool SameIndexer(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static readonly Dictionary<string, int> SourceRank = new(StringComparer.Ordinal)
    {
        ["Remux"] = 6, ["BluRay"] = 5, ["BDRip"] = 5, ["WEB-DL"] = 4, ["WEBRip"] = 3, ["HDRip"] = 2, ["HDTV"] = 2, ["DVDRip"] = 1, ["CAM"] = 0
    };

    /// <summary>
    /// Whether <paramref name="candidate"/> is a worse picture than <paramref name="old"/>: a lower resolution, no HDR where
    /// there was HDR, or a lower class of source (a WEBRip for a WEB-DL, a BDRip for a Remux). Unknown counts as not worse.
    /// </summary>
    public static bool IsWorse(ReleaseLabelsDto old, ReleaseLabelsDto candidate)
    {
        if (ReleaseLabels.Height(old) is { } oldHeight && ReleaseLabels.Height(candidate) is { } height && height < oldHeight)
        {
            return true;
        }

        if (old.Hdr.Count > 0 && candidate.Hdr.Count == 0)
        {
            return true;
        }

        return old.Source != null && candidate.Source != null &&
               SourceRank.TryGetValue(old.Source, out var oldRank) && SourceRank.TryGetValue(candidate.Source, out var rank) && rank < oldRank;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Verdict
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Stale, suspect (a signal that is not enough on its own), or neither; with the signal codes.</summary>
    public sealed record Verdict(bool Stale, bool Suspect, IReadOnlyList<string> Signals);

    /// <summary>
    /// Whether the tracker said for certain that it no longer tracks the torrent: "not registered" or "frozen" twice in a
    /// row, the latest answer at least <see cref="ConfirmAfter"/> after the first (a tracker hiccup does not last that long;
    /// two answers minutes apart and then silence confirm nothing, however much time has passed since).
    /// </summary>
    public static bool TrackerConfirmed(StaleEntryDto entry, DateTime now) =>
        entry.TrackerVerdict is Unregistered or Frozen && entry.TrackerFails >= ConfirmingFails &&
        entry.TrackerFirstFailUtc is { } first && entry.TrackerAtUtc is { } latest && latest - first >= ConfirmAfter;

    public static Verdict Evaluate(StaleEntryDto entry, DateTime now)
    {
        var signals = new List<string>();
        var dead = entry.TrackerVerdict is Unregistered or Frozen;
        if (entry.TrackerVerdict != null)
        {
            signals.Add(entry.TrackerVerdict switch
            {
                Unregistered => SignalTrackerUnregistered,
                Frozen => SignalTrackerFrozen,
                _ => SignalTrackerPending
            });
        }

        var trackerConfirmed = TrackerConfirmed(entry, now);
        var trackerOnce = dead && !trackerConfirmed;

        // A re-uploaded page is a fact of the page: seen twice (searches days apart), or once when both listings carry an
        // info-hash and so cannot be the same torrent misread.
        var reuploaded = entry.ReplacedCount >= 2 || (entry.ReplacedCount >= 1 && entry.ReplacedExact);
        if (entry.ReplacedCount > 0)
        {
            signals.Add(SignalReuploaded);
        }

        var missing = entry.MissingCount >= MissingChecks && entry.MissingSinceUtc is { } since && now - since >= MissingFor;
        if (entry.MissingCount > 0)
        {
            signals.Add(SignalMissing);
        }

        // Seeders as the trackers themselves answered the engine's announces: a search listing's 0 often means "unknown".
        var noSeeders = entry.ZeroSeedersSinceUtc is { } zero && now - zero >= NoSeedersFor;
        if (noSeeders)
        {
            signals.Add(SignalNoSeeders);
        }

        var stale = trackerConfirmed || reuploaded || (missing && (noSeeders || trackerOnce));
        var suspect = !stale && (dead || entry.ReplacedCount > 0 || entry.MissingCount > 0 || noSeeders);
        return new Verdict(stale, suspect, signals);
    }

    internal static string? Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? text : text.Length <= max ? text : text[..max];
}
