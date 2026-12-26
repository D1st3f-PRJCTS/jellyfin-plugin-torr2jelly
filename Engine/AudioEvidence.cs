using System.Collections;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// What is known about the audio languages of one .strm file, for one language (the preferred one). Sources, strongest
/// first: the Kodi <c>&lt;streamdetails&gt;</c> of its .nfo (written by a probe of the file, or by Jellyfin's NFO saver),
/// the audio streams Jellyfin recorded (after a playback or a probe), then the release name. A .strm file that nobody
/// probed and whose release name says nothing is unknown: never taken for "lacks the language".
/// </summary>
internal static class AudioEvidence
{
    private const long MaxNfoBytes = 1024 * 1024;

    public enum Verdict
    {
        Unknown,

        /// <summary>A track is in the language.</summary>
        Has,

        /// <summary>The tracks have languages and none is the language.</summary>
        Lacks
    }

    /// <summary>The verdict and where it came from ("nfo", "streams", "release_name", or empty).</summary>
    public readonly record struct Result(Verdict Verdict, string Source);

    /// <summary>
    /// <paramref name="item"/>: the file's library item, when known. <paramref name="releaseTitle"/>: the torrent's
    /// name in TorrServer, when known. <paramref name="addedWithoutLanguage"/>: the plugin itself took this file from a
    /// release whose name did not name <paramref name="language"/>. Unknown for an empty or unknown language.
    /// </summary>
    public static Result Judge(string strmPath, BaseItem? item, string? releaseTitle, bool addedWithoutLanguage, string language)
    {
        if (Search.AudioLanguages.Find(language) == null)
        {
            return new Result(Verdict.Unknown, string.Empty);
        }

        var nfo = Decide(NfoAudio(strmPath), language);
        if (nfo != Verdict.Unknown)
        {
            return new Result(nfo, "nfo");
        }

        var streams = Decide(StreamAudio(item), language);
        if (streams != Verdict.Unknown)
        {
            return new Result(streams, "streams");
        }

        if (Search.AudioLanguages.HasAudio(releaseTitle, language))
        {
            return new Result(Verdict.Has, "release_name");
        }

        return addedWithoutLanguage ? new Result(Verdict.Lacks, "release_name") : new Result(Verdict.Unknown, string.Empty);
    }

    /// <summary>
    /// Has when a track is in <paramref name="language"/> (by its language, or by a title like "Укр. дубляж"); lacks when
    /// the tracks have languages and none is it; unknown when there are no tracks or none has a language.
    /// </summary>
    internal static Verdict Decide(IEnumerable<(string? Language, string? Title)> tracks, string language)
    {
        var any = false;
        var anyLanguage = false;
        foreach (var (trackLanguage, title) in tracks)
        {
            any = true;
            if (Search.AudioLanguages.TrackIs(trackLanguage, title, language))
            {
                return Verdict.Has;
            }

            anyLanguage |= !Search.AudioLanguages.Undetermined.Contains((trackLanguage ?? string.Empty).Trim());
        }

        return any && anyLanguage ? Verdict.Lacks : Verdict.Unknown;
    }

    /// <summary>The audio tracks listed in the .nfo next to <paramref name="strmPath"/> (Kodi <c>fileinfo/streamdetails/audio</c>).</summary>
    internal static List<(string? Language, string? Title)> NfoAudio(string strmPath)
    {
        // The file's own .nfo first; when it has no audio tracks (or there is none), a movie folder with a single video
        // keeps them in movie.nfo (the probe and Jellyfin's NFO saver write there). A folder with versions does not: its
        // movie.nfo describes one of them, and another version must not get that one's tracks.
        var own = ReadNfoAudio(Path.ChangeExtension(strmPath, ".nfo"));
        if (own.Count > 0)
        {
            return own;
        }

        var folder = Path.GetDirectoryName(strmPath);
        return folder != null && SingleVideo(folder) ? ReadNfoAudio(Path.Combine(folder, "movie.nfo")) : own;
    }

    // Whether a folder holds exactly one stream .strm (placeholders do not count).
    private static bool SingleVideo(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*.strm")
                .Where(path => !IsPlaceholder(path))
                .Take(2).Count() == 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsPlaceholder(string strmPath)
    {
        try
        {
            using var reader = new StreamReader(strmPath);
            var line = reader.ReadLine() ?? string.Empty;
            return line.Contains(StrmEngine.PlaceholderMarker, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<(string? Language, string? Title)> ReadNfoAudio(string nfo)
    {
        var list = new List<(string?, string?)>();
        if (!File.Exists(nfo))
        {
            return list;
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
