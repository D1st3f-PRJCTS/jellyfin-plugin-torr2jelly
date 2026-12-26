using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// Writes a probe result into an NFO as <c>&lt;runtime&gt;</c> and Kodi's <c>&lt;fileinfo&gt;&lt;streamdetails&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin (10.9 to 12.4) reads from these only the runtime, the video width, height, aspect ratio and
/// <c>durationinseconds</c>, and whether there are subtitles; audio and subtitle tracks are not imported from an NFO
/// (MediaBrowser.XbmcMetadata BaseNfoParser.FetchFromVideoNode). The tracks reach Jellyfin through its own probe,
/// see <see cref="MediaProbeService"/>; the NFO keeps them for Kodi and for whoever reads the files, and keeps the
/// duration when the library item is recreated.
/// </para>
/// <para>
/// <see cref="Merge"/> is what both the engine (when it writes the NFO) and the probe (when it updates one) use, so
/// either way the file comes out byte for byte the same and a sync never rewrites it back and forth. Numbers Jellyfin
/// parses with <c>ReadElementContentAsInt</c> are written as invariant integers: anything else would make Jellyfin
/// drop the whole NFO, ids included.
/// </para>
/// </remarks>
public static class StreamDetailsNfo
{
    private static readonly Regex RuntimeElement = new(@"^[ \t]*<runtime>[^<]*</runtime>[ \t]*\r?\n?", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex FileInfoElement = new(@"^[ \t]*<fileinfo>.*?</fileinfo>[ \t]*\r?\n?", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RootElement = new(@"<(movie|episodedetails)(?=[\s>/])", RegexOptions.Compiled);
    private static readonly Regex InvalidXmlChars = new(@"[^\x09\x0A\x0D\x20-\uD7FF\uE000-\uFFFD]", RegexOptions.Compiled);

    public const string EpisodeRoot = "episodedetails";
    public const string MovieRoot = "movie";

    /// <summary>
    /// The NFO with its <c>&lt;runtime&gt;</c> and <c>&lt;fileinfo&gt;</c> replaced by the ones of
    /// <paramref name="result"/>, placed just before the closing root tag. Unchanged when there is nothing to write
    /// or the document is not a movie or episode NFO.
    /// </summary>
    public static string Merge(string nfoXml, MediaProbeResult? result)
    {
        if (string.IsNullOrEmpty(nfoXml) || result == null || !result.IsUseful)
        {
            return nfoXml;
        }

        var root = RootElement.Match(nfoXml);
        if (!root.Success)
        {
            return nfoXml;
        }

        var closing = "</" + root.Groups[1].Value + ">";
        var stripped = FileInfoElement.Replace(RuntimeElement.Replace(nfoXml, string.Empty), string.Empty);
        var at = stripped.LastIndexOf(closing, StringComparison.Ordinal);
        if (at < 0)
        {
            return nfoXml;
        }

        var newline = nfoXml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lineStart = at;
        while (lineStart > 0 && (stripped[lineStart - 1] == ' ' || stripped[lineStart - 1] == '\t'))
        {
            lineStart--;
        }

        var sb = new StringBuilder(stripped.Length + 1024);
        sb.Append(stripped, 0, lineStart);
        if (lineStart > 0 && stripped[lineStart - 1] != '\n')
        {
            sb.Append(newline);
        }

        AppendBlock(sb, result, newline);
        sb.Append(stripped, lineStart, stripped.Length - lineStart);
        return sb.ToString();
    }

    /// <summary>A new episode NFO that carries only the stream details (Jellyfin and TMDb fill in the rest).</summary>
    public static string CreateEpisodeNfo(MediaProbeResult result)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>\n");
        sb.Append('<').Append(EpisodeRoot).Append(">\n");
        AppendBlock(sb, result, "\n");
        sb.Append("</").Append(EpisodeRoot).Append(">\n");
        return sb.ToString();
    }

    /// <summary>The root element name of a movie or episode NFO, or null for anything else.</summary>
    public static string? GetRoot(string nfoXml)
    {
        var match = RootElement.Match(nfoXml ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// True when the NFO already describes a video track in its <c>&lt;fileinfo&gt;</c>, as Jellyfin's own NFO saver
    /// writes it once Jellyfin has probed the item. Such a file is left alone: rewriting it would only start a
    /// back-and-forth with that saver over the same file.
    /// </summary>
    public static bool HasStreamDetails(string nfoXml)
    {
        var match = FileInfoElement.Match(nfoXml ?? string.Empty);
        return match.Success && match.Value.Contains("<video>", StringComparison.Ordinal);
    }

    /// <summary>The NFO without the parts <see cref="Merge"/> writes, to compare two NFOs regardless of them.</summary>
    public static string StripDetails(string nfoXml)
        => FileInfoElement.Replace(RuntimeElement.Replace(nfoXml ?? string.Empty, string.Empty), string.Empty);

    /// <summary>
    /// The NFO files Jellyfin reads for <paramref name="strmPath"/> that may carry its stream details, and whether a
    /// missing one may be created. Episodes: the same-named NFO (Jellyfin reads no other), created when missing.
    /// Movies: the same-named NFO if it exists, plus <c>movie.nfo</c> when it is its twin; <c>movie.nfo</c> alone only
    /// when this is the folder's only .strm (otherwise its runtime would be another version's). A movie NFO is never
    /// created: a new same-named file would hide <c>movie.nfo</c> and with it the ids and titles.
    /// </summary>
    public static IReadOnlyList<string> ResolveTargets(string strmPath, bool isEpisode, out bool createIfMissing)
    {
        createIfMissing = false;
        var dir = Path.GetDirectoryName(strmPath);
        if (string.IsNullOrEmpty(dir))
        {
            return Array.Empty<string>();
        }

        var sidecar = Path.ChangeExtension(strmPath, ".nfo");
        if (isEpisode)
        {
            createIfMissing = !File.Exists(sidecar);
            return new[] { sidecar };
        }

        var movieNfo = Path.Combine(dir, "movie.nfo");
        var hasMovieNfo = File.Exists(movieNfo) && !string.Equals(sidecar, movieNfo, StringComparison.OrdinalIgnoreCase);
        if (File.Exists(sidecar))
        {
            var targets = new List<string> { sidecar };
            if (hasMovieNfo && AreTwins(sidecar, movieNfo))
            {
                targets.Add(movieNfo);
            }

            return targets;
        }

        if (hasMovieNfo && IsOnlyStrm(dir, strmPath))
        {
            return new[] { movieNfo };
        }

        return Array.Empty<string>();
    }

    private static bool AreTwins(string a, string b)
    {
        try
        {
            return string.Equals(StripDetails(File.ReadAllText(a)), StripDetails(File.ReadAllText(b)), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsOnlyStrm(string dir, string strmPath)
    {
        try
        {
            var strms = Directory.EnumerateFiles(dir, "*.strm").Take(2).ToList();
            return strms.Count == 1 && string.Equals(strms[0], strmPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void AppendBlock(StringBuilder sb, MediaProbeResult result, string nl)
    {
        if (result.DurationSeconds is > 0)
        {
            // Rounded to the minute as Jellyfin's own NFO saver does; durationinseconds below carries the exact value.
            var minutes = Convert.ToInt64(TimeSpan.FromSeconds(result.DurationSeconds.Value).TotalMinutes);
            Line(sb, nl, 1, "runtime", Num(minutes));
        }

        sb.Append("  <fileinfo>").Append(nl);
        sb.Append("    <streamdetails>").Append(nl);

        if (result.Video is { } video)
        {
            sb.Append("      <video>").Append(nl);
            Codec(sb, nl, video.Codec);
            Line(sb, nl, 4, "bitrate", Num(video.BitRate));
            Line(sb, nl, 4, "width", Num(video.Width));
            Line(sb, nl, 4, "height", Num(video.Height));
            if (!string.IsNullOrWhiteSpace(video.AspectRatio))
            {
                Line(sb, nl, 4, "aspect", video.AspectRatio);
                Line(sb, nl, 4, "aspectratio", video.AspectRatio);
            }

            if (video.FrameRate is > 0)
            {
                Line(sb, nl, 4, "framerate", Math.Round(video.FrameRate.Value, 3).ToString(CultureInfo.InvariantCulture));
            }

            Line(sb, nl, 4, "scantype", video.Interlaced ? "interlaced" : "progressive");
            if (result.DurationSeconds is > 0)
            {
                var span = TimeSpan.FromSeconds(result.DurationSeconds.Value);
                Line(sb, nl, 4, "duration", Num((long)Math.Floor(span.TotalMinutes)));
                Line(sb, nl, 4, "durationinseconds", Num((long)Math.Floor(span.TotalSeconds)));
            }

            Line(sb, nl, 4, "hdrtype", video.Hdr);
            sb.Append("      </video>").Append(nl);
        }

        foreach (var audio in result.Audio)
        {
            sb.Append("      <audio>").Append(nl);
            Codec(sb, nl, audio.Codec);
            Line(sb, nl, 4, "language", audio.Language);
            Line(sb, nl, 4, "channels", Num(audio.Channels));
            Line(sb, nl, 4, "samplingrate", Num(audio.SampleRate));
            Line(sb, nl, 4, "default", audio.IsDefault ? "True" : "False");
            Line(sb, nl, 4, "forced", audio.IsForced ? "True" : "False");
            sb.Append("      </audio>").Append(nl);
        }

        foreach (var subtitle in result.Subtitles)
        {
            sb.Append("      <subtitle>").Append(nl);
            Codec(sb, nl, subtitle.Codec);
            Line(sb, nl, 4, "language", subtitle.Language);
            Line(sb, nl, 4, "default", subtitle.IsDefault ? "True" : "False");
            Line(sb, nl, 4, "forced", subtitle.IsForced ? "True" : "False");
            sb.Append("      </subtitle>").Append(nl);
        }

        sb.Append("    </streamdetails>").Append(nl);
        sb.Append("  </fileinfo>").Append(nl);
    }

    private static void Codec(StringBuilder sb, string nl, string? codec)
    {
        Line(sb, nl, 4, "codec", codec);
        Line(sb, nl, 4, "micodec", codec);
    }

    private static void Line(StringBuilder sb, string nl, int depth, string element, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        sb.Append(' ', depth * 2).Append('<').Append(element).Append('>')
            .Append(Escape(value.Trim()))
            .Append("</").Append(element).Append('>').Append(nl);
    }

    private static string? Num(long? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static string? Num(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static string Escape(string value)
    {
        var clean = InvalidXmlChars.Replace(value, string.Empty);
        return clean.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }
}
