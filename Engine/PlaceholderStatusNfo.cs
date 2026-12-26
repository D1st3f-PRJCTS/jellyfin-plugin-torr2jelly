using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// The state of a placeholder ("still searching since…, why not yet") in its .nfo, where every client shows it: the
/// first line of <c>&lt;plot&gt;</c>, above the item's description, and a tag to filter by. Jellyfin reads both into
/// the item and, with the NFO saver, writes them back unchanged, so the line survives Jellyfin's own saves; a refresh
/// that replaces all metadata drops it, and the next check of the placeholder writes it again.
/// </summary>
public static class PlaceholderStatusNfo
{
    /// <summary>The tag of every placeholder that is waiting.</summary>
    public const string Tag = "Torr2Jelly: чекає";

    /// <summary>How the state line starts: the plugin recognises (and replaces) its own line by it.</summary>
    public const string Marker = "⏳ Torr2Jelly:";

    /// <summary>
    /// The .nfo with <paramref name="status"/> as the first line of its plot and the tag set, or null when there is
    /// nothing to change (or the text is no readable .nfo). The rest of the plot stays; when there is none,
    /// <paramref name="overview"/> (the description from TMDb) is put below the line, since a plot in the .nfo takes
    /// the place of TMDb's description in Jellyfin.
    /// </summary>
    public static string? Apply(string? nfoXml, string status, string? overview)
    {
        var doc = Parse(nfoXml);
        if (doc?.Root == null || string.IsNullOrWhiteSpace(status))
        {
            return null;
        }

        var root = doc.Root;
        var plot = root.Element("plot");
        var wanted = ComposePlot(plot?.Value, status, overview);
        var hasTag = root.Elements("tag").Any(t => t.Value.Trim() == Tag);
        if (plot != null && plot.Value == wanted && hasTag)
        {
            return null;
        }

        if (plot == null)
        {
            root.Add(new XElement("plot", wanted));
        }
        else
        {
            plot.Value = wanted;
        }

        if (!hasTag)
        {
            root.Add(new XElement("tag", Tag));
        }

        return Write(doc);
    }

    /// <summary>The .nfo without the plugin's state line and tag, or null when it has neither.</summary>
    public static string? Clear(string? nfoXml)
    {
        var doc = Parse(nfoXml);
        if (doc?.Root == null)
        {
            return null;
        }

        var changed = false;
        var plot = doc.Root.Element("plot");
        if (plot != null && HasStatus(plot.Value))
        {
            plot.Value = WithoutStatus(plot.Value);
            changed = true;
        }

        foreach (var tag in doc.Root.Elements("tag").Where(t => t.Value.Trim() == Tag).ToList())
        {
            tag.Remove();
            changed = true;
        }

        return changed ? Write(doc) : null;
    }

    /// <summary>
    /// A description with <paramref name="status"/> as its first line: the rest of <paramref name="current"/> stays
    /// below it, or, when there is none, <paramref name="overview"/>.
    /// </summary>
    public static string ComposePlot(string? current, string status, string? overview)
    {
        var rest = WithoutStatus(current);
        if (rest.Length == 0)
        {
            rest = (overview ?? string.Empty).Trim();
        }

        var line = Marker + " " + status.Trim();
        return rest.Length == 0 ? line : line + "\n\n" + rest;
    }

    /// <summary>Whether a description carries the plugin's state line.</summary>
    public static bool HasStatusLine(string? text) => HasStatus(text);

    /// <summary>A description without the plugin's state line.</summary>
    public static string StripStatus(string? plot) => WithoutStatus(plot);

    /// <summary>The state line the .nfo carries now (without the marker), or null.</summary>
    public static string? Read(string? nfoXml)
    {
        var plot = Parse(nfoXml)?.Root?.Element("plot")?.Value;
        var line = plot?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(Marker, StringComparison.Ordinal));
        return line?[Marker.Length..].Trim();
    }

    private static bool HasStatus(string? plot) =>
        plot != null && plot.Split('\n').Any(l => l.TrimStart().StartsWith(Marker, StringComparison.Ordinal));

    private static string WithoutStatus(string? plot) =>
        string.Join("\n", (plot ?? string.Empty).Replace("\r\n", "\n").Split('\n')
            .Where(l => !l.TrimStart().StartsWith(Marker, StringComparison.Ordinal))).Trim();

    private static XDocument? Parse(string? nfoXml)
    {
        if (string.IsNullOrWhiteSpace(nfoXml))
        {
            return null;
        }

        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(nfoXml.TrimStart('\uFEFF')), settings);
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return null; // not the .nfo it should be: left alone
        }
    }

    private static string Write(XDocument doc)
    {
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = doc.Declaration == null };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
        {
            doc.Save(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
