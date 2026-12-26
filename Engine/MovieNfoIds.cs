using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Adds the ids the plugin knows to a movie.nfo that lacks them, and nothing else. The file may be Jellyfin's own (its
/// NFO saver) or the user's, so its text stays as it is and the new elements go in just before the closing tag; an id
/// the file already carries, under any of the usual names, is never replaced, even when it differs.
/// </summary>
public static class MovieNfoIds
{
    private static readonly Regex MovieRoot = new(@"<movie(?=[\s>/])", RegexOptions.Compiled);
    private static readonly Regex Closing = new(@"</movie\s*>", RegexOptions.Compiled);
    private static readonly Regex Tmdb = new(
        @"<uniqueid\b[^>]*\btype\s*=\s*[""']tmdb[""'][^>]*>\s*\d+\s*</uniqueid>|<tmdbid>\s*\d+\s*</tmdbid>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Imdb = new(
        @"<uniqueid\b[^>]*\btype\s*=\s*[""']imdb[""'][^>]*>\s*tt\d+\s*</uniqueid>|<(imdbid|imdb_id|id)>\s*tt\d+\s*</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ImdbId = new(@"^tt\d{5,10}$", RegexOptions.Compiled);

    /// <summary>
    /// <paramref name="nfoXml"/> with the TMDb and IMDb ids it lacks added, or null when nothing is to be added (both
    /// there or unknown, or the text is no movie NFO the plugin can add to).
    /// </summary>
    public static string? AddMissing(string? nfoXml, int? tmdbId, string? imdbId)
    {
        if (string.IsNullOrEmpty(nfoXml) || !MovieRoot.IsMatch(nfoXml))
        {
            return null;
        }

        var lines = new List<string>();
        if (tmdbId is > 0 && !Tmdb.IsMatch(nfoXml))
        {
            var tmdb = tmdbId.Value.ToString(CultureInfo.InvariantCulture);
            lines.Add($"<uniqueid type=\"tmdb\">{tmdb}</uniqueid>");
            lines.Add($"<tmdbid>{tmdb}</tmdbid>");
        }

        if (imdbId != null && ImdbId.IsMatch(imdbId) && !Imdb.IsMatch(nfoXml))
        {
            lines.Add($"<uniqueid type=\"imdb\">{imdbId}</uniqueid>");
            lines.Add($"<imdbid>{imdbId}</imdbid>");
        }

        var closing = Closing.Matches(nfoXml);
        if (lines.Count == 0 || closing.Count == 0)
        {
            return null;
        }

        var newline = nfoXml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var at = closing[^1].Index;
        var lineStart = at;
        while (lineStart > 0 && (nfoXml[lineStart - 1] == ' ' || nfoXml[lineStart - 1] == '\t'))
        {
            lineStart--;
        }

        var sb = new StringBuilder(nfoXml.Length + 160);
        sb.Append(nfoXml, 0, lineStart);
        if (lineStart > 0 && nfoXml[lineStart - 1] != '\n')
        {
            sb.Append(newline);
        }

        foreach (var line in lines)
        {
            sb.Append("  ").Append(line).Append(newline);
        }

        sb.Append(nfoXml, lineStart, nfoXml.Length - lineStart);
        return sb.ToString();
    }
}
