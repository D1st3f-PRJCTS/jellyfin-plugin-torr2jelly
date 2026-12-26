using System;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// The record format of <c>alternate-streams.json</c>, the registrations of versions and series releases before the
/// library manifest (<see cref="LibraryManifest"/>) replaced it. The manifest reads it once and keeps writing it as a
/// compatibility copy, so going back to an older plugin version keeps the registrations.
///
/// A torrent that lives inside the folder of an existing library item instead of in a standalone folder of its own.
/// <see cref="Kind"/> says how: an <see cref="AlternateStreamEntry.KindAlternate"/> version sits next to the item's
/// primary stream (movies); a <see cref="AlternateStreamEntry.KindSeries"/> release has its episodes written into
/// the season folders of an existing series, which <see cref="TargetDir"/> is.
/// </summary>
public sealed class AlternateStreamEntry
{
    /// <summary>An alternate version of a movie (the default; also what entries written by older versions are).</summary>
    public const string KindAlternate = "alternate";

    /// <summary>A release whose episodes are merged into an existing series folder.</summary>
    public const string KindSeries = "series";

    [JsonPropertyName("targetDir")]
    public string TargetDir { get; init; } = string.Empty;

    [JsonPropertyName("itemId")]
    public Guid? ItemId { get; init; }

    [JsonPropertyName("strmPath")]
    public string StrmPath { get; init; } = string.Empty;

    /// <summary><see cref="KindAlternate"/> or <see cref="KindSeries"/>; a missing or unknown value reads as alternate.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = KindAlternate;

    [JsonIgnore]
    public bool IsSeries => string.Equals(Kind, KindSeries, StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeKind(string? kind) =>
        string.Equals(kind?.Trim(), KindSeries, StringComparison.OrdinalIgnoreCase) ? KindSeries : KindAlternate;
}
