using System.Collections;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// What is known about the audio languages of one .strm file. Sources, strongest first: the Kodi
/// <c>&lt;streamdetails&gt;</c> of its .nfo (written by a probe of the file), the audio streams Jellyfin recorded
/// (after a playback or a probe), then the release name. A .strm file that nobody probed and whose release name says
/// nothing is unknown: never taken for "no Ukrainian".
/// </summary>
internal static class AudioEvidence
{
    private const long MaxNfoBytes = 1024 * 1024;
    private static readonly string[] UkrainianCodes = { "ukr", "uk", "ukrainian", "українська", "украинский" };
    private static readonly string[] UkrainianWords = { "ukr", "укр", "ua ", "ua)", "(ua", "україн" };
    private static readonly string[] Undetermined = { "", "und", "unk", "mis", "mul", "zxx" };

    public enum Verdict
    {
        Unknown,
        Ukrainian,
        NotUkrainian
    }

    /// <summary>The verdict and where it came from ("nfo", "streams", "release_name", or empty).</summary>
    public readonly record struct Result(Verdict Verdict, string Source);

    /// <summary>
    /// <paramref name="item"/>: the file's library item, when known. <paramref name="releaseTitle"/>: the torrent's
    /// name in TorrServer, when known. <paramref name="addedWithoutUkrainian"/>: the plugin itself took this file from a
    /// release whose name named no Ukrainian audio.
    /// </summary>
    public static Result Judge(string strmPath, BaseItem? item, string? releaseTitle, bool addedWithoutUkrainian)
    {
        var fromNfo = NfoAudio(strmPath);
        var nfo = Decide(fromNfo.Select(a => (a.Language, a.Title)));
        if (nfo != Verdict.Unknown)
        {
            return new Result(nfo, "nfo");
        }

        var streams = Decide(StreamAudio(item));
        if (streams != Verdict.Unknown)
        {
            return new Result(streams, "streams");
        }

        if (!string.IsNullOrWhiteSpace(releaseTitle) && Search.MovieReleaseVerifier.HasUkrainianAudioHint(new Search.Models.TorrentSearchResult { Title = releaseTitle }))
        {
            return new Result(Verdict.Ukrainian, "release_name");
        }

        return addedWithoutUkrainian ? new Result(Verdict.NotUkrainian, "release_name") : new Result(Verdict.Unknown, string.Empty);
    }

    /// <summary>
    /// Ukrainian when a track is Ukrainian (by its language, or by a title like "Укр. дубляж"); not Ukrainian when
    /// the tracks have languages and none is; unknown when there are no tracks or none has a language.
    /// </summary>
    internal static Verdict Decide(IEnumerable<(string? Language, string? Title)> tracks)
    {
        var any = false;
        var anyLanguage = false;
        foreach (var (language, title) in tracks)
        {
            any = true;
            var code = (language ?? string.Empty).Trim().ToLowerInvariant();
            if (UkrainianCodes.Contains(code))
            {
                return Verdict.Ukrainian;
            }

            var name = " " + (title ?? string.Empty).ToLowerInvariant() + " ";
            if (UkrainianWords.Any(w => name.Contains(w, StringComparison.Ordinal)))
            {
                return Verdict.Ukrainian;
            }

            anyLanguage |= !Undetermined.Contains(code);
        }

        return any && anyLanguage ? Verdict.NotUkrainian : Verdict.Unknown;
    }

    /// <summary>The audio tracks listed in the .nfo next to <paramref name="strmPath"/> (Kodi <c>fileinfo/streamdetails/audio</c>).</summary>
    internal static List<(string? Language, string? Title)> NfoAudio(string strmPath)
    {
        var list = new List<(string?, string?)>();
        var nfo = Path.ChangeExtension(strmPath, ".nfo");
        if (!File.Exists(nfo))
        {
            // A movie folder with a single stream may keep it in movie.nfo.
            var folder = Path.GetDirectoryName(strmPath);
            var movieNfo = folder == null ? null : Path.Combine(folder, "movie.nfo");
            if (movieNfo == null || !File.Exists(movieNfo) || Directory.EnumerateFiles(folder!, "*.strm").Take(2).Count() != 1)
            {
                return list;
            }

            nfo = movieNfo;
        }

        try
        {
            if (new FileInfo(nfo).Length > MaxNfoBytes)
            {
                return list;
            }

            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true };
            using var reader = XmlReader.Create(nfo, settings);
            var doc = XDocument.Load(reader);
            foreach (var audio in doc.Descendants().Where(e => e.Name.LocalName.Equals("streamdetails", StringComparison.OrdinalIgnoreCase))
                .Elements().Where(e => e.Name.LocalName.Equals("audio", StringComparison.OrdinalIgnoreCase)))
            {
                string? Child(string name) => audio.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
                list.Add((Child("language"), Child("title")));
            }
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // An unreadable .nfo says nothing.
        }

        return list;
    }

    /// <summary>
    /// The audio streams Jellyfin knows for <paramref name="item"/>. <c>GetMediaStreams</c> changed its return type
    /// between releases, so it is called by reflection.
    /// </summary>
    internal static IEnumerable<(string? Language, string? Title)> StreamAudio(BaseItem? item)
    {
        if (item == null)
        {
            yield break;
        }

        IEnumerable? streams = null;
        try
        {
            var method = item.GetType().GetMethod("GetMediaStreams", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
            streams = method?.Invoke(item, null) as IEnumerable;
        }
        catch (Exception)
        {
            // The streams are an optional hint.
        }

        if (streams == null)
        {
            yield break;
        }

        foreach (var stream in streams.OfType<MediaStream>())
        {
            if (stream.Type == MediaStreamType.Audio)
            {
                yield return (stream.Language, stream.Title);
            }
        }
    }
}
