using Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>
/// The movie NFO the plugin writes: only movie.nfo for a folder with one movie (Jellyfin reads it before any other), an
/// existing one is never replaced (it may be Jellyfin's NFO saver's), only the ids it lacks are added. Made-up titles.
/// </summary>
public static class NfoWriterTests
{
    private const string Rich = "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <plot><![CDATA[A synthetic plot.]]></plot>\n  <title>Lumen</title>\n  <actor>\n    <name>Someone Made Up</name>\n  </actor>\n</movie>\n";

    public static async Task RunAsync(Action<bool, string> check)
    {
        Ids(check);
        await Writing(check);
    }

    private static void Ids(Action<bool, string> check)
    {
        var added = MovieNfoIds.AddMissing(Rich, 990030, "tt0990030");
        check(added != null && added.StartsWith(Rich[..Rich.LastIndexOf("</movie>", StringComparison.Ordinal)], StringComparison.Ordinal) &&
              added.Contains("  <uniqueid type=\"tmdb\">990030</uniqueid>\n  <tmdbid>990030</tmdbid>\n  <uniqueid type=\"imdb\">tt0990030</uniqueid>\n  <imdbid>tt0990030</imdbid>\n</movie>\n", StringComparison.Ordinal),
            "nfo ids: the missing ids go in before </movie>, everything before stays as it was");
        var withOther = Rich.Replace("</movie>", "  <uniqueid type=\"tmdb\" default=\"true\">111</uniqueid>\n  <imdbid>tt0000111</imdbid>\n</movie>", StringComparison.Ordinal);
        check(MovieNfoIds.AddMissing(withOther, 990030, "tt0990030") == null, "nfo ids: ids the file has (even other ones) are never replaced or doubled");
        var crlf = Rich.Replace("\n", "\r\n", StringComparison.Ordinal);
        check(MovieNfoIds.AddMissing(crlf, 990030, null) is { } c && c.Contains("<tmdbid>990030</tmdbid>\r\n</movie>", StringComparison.Ordinal) && !c.Contains("imdb", StringComparison.Ordinal),
            "nfo ids: the file's line ends are kept; an unknown id is not written");
        // Comments: an id or a closing tag inside one does not count, and the comment stays as it was.
        var commented = "<movie>\n  <title>Lumen</title>\n  <!-- <tmdbid>5</tmdbid> -->\n</movie>\n<!-- </movie> written by some tool -->\n";
        check(MovieNfoIds.AddMissing(commented, 990030, null) is { } withComment && withComment.Contains("  <tmdbid>990030</tmdbid>\n</movie>\n<!-- </movie> written by some tool -->", StringComparison.Ordinal) &&
              withComment.Contains("<!-- <tmdbid>5</tmdbid> -->", StringComparison.Ordinal),
            "nfo ids: ids and the closing tag count only outside comments; comments stay as they were");
        check(MovieNfoIds.IsUtf8(Rich) && MovieNfoIds.IsUtf8("<?xml version=\"1.0\" encoding=\"UTF8\"?><movie/>") && !MovieNfoIds.IsUtf8("<?xml version=\"1.0\" encoding=\"windows-1251\"?><movie/>") &&
              !MovieNfoIds.IsUtf8("<movie><title>\uFFFD\uFFFD</title></movie>"),
            "nfo ids: a file is written back only when it is UTF-8 (no other declared encoding, nothing undecodable)");
        check(MovieNfoIds.HasFileInfo("<movie><fileinfo><streamdetails/></fileinfo></movie>") && !MovieNfoIds.HasFileInfo(Rich) && !MovieNfoIds.HasFileInfo("<movie><!-- <fileinfo> --></movie>"),
            "nfo ids: an existing <fileinfo> is recognised (not inside a comment)");
        check(MovieNfoIds.AddMissing("<episodedetails><title>x</title></episodedetails>", 1, null) == null && MovieNfoIds.AddMissing("<movie/>", 1, null) == null &&
              MovieNfoIds.AddMissing(Rich, null, null) == null && MovieNfoIds.AddMissing(Rich, null, "not-an-id") == null && MovieNfoIds.AddMissing(null, 1, null) == null,
            "nfo ids: no movie NFO, nothing to close, or nothing known: nothing to add");
    }

    private static async Task Writing(Action<bool, string> check)
    {
        using var f = new LibFixture();
        var hash = LibFixture.Hash("nfo-writer");
        var movie = LibFixture.Torrent(hash, "Lumen.2018.1080p.WEB-DL", "Movies", (1, "Lumen.2018.1080p.mkv"));
        var r = await f.Engine.SyncTorrentAsync(movie, "Movies", tmdbId: 990030, imdbId: "tt0990030", forceCategory: true);
        var dir = Path.Combine(f.Media, "movies", "Lumen (2018)");
        var movieNfo = Path.Combine(dir, "movie.nfo");
        var nfos = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.nfo").Select(Path.GetFileName).ToList() : new List<string?>();
        check(r.Success && nfos.SequenceEqual(new[] { "movie.nfo" }) && File.ReadAllText(movieNfo).Contains("990030", StringComparison.Ordinal) && File.ReadAllText(movieNfo).Contains("tt0990030", StringComparison.Ordinal),
            "nfo writer: a new movie gets its movie.nfo with the ids, and no <folder>.nfo next to it (" + string.Join(", ", nfos) + ")");

        // Jellyfin's NFO saver has written its own movie.nfo (plot, cast, no ids yet): the ids go in, nothing else changes.
        File.WriteAllText(movieNfo, Rich);
        await f.Engine.SyncTorrentAsync(movie, "Movies", tmdbId: 990030, imdbId: "tt0990030", forceCategory: true);
        var merged = File.ReadAllText(movieNfo);
        check(merged.StartsWith(Rich[..Rich.LastIndexOf("</movie>", StringComparison.Ordinal)], StringComparison.Ordinal) && merged.Contains("<tmdbid>990030</tmdbid>", StringComparison.Ordinal) &&
              merged.Contains("<imdbid>tt0990030</imdbid>", StringComparison.Ordinal) && merged.Contains("Someone Made Up", StringComparison.Ordinal),
            "nfo writer: an existing movie.nfo keeps its plot and cast; only the ids it lacked are added");
        var bytes = File.ReadAllBytes(movieNfo);
        var stamp = File.GetLastWriteTimeUtc(movieNfo);
        await f.Engine.SyncTorrentAsync(movie, "Movies", tmdbId: 990030, imdbId: "tt0990030", forceCategory: true);
        await f.Engine.SyncTorrentAsync(movie, "Movies", forceCategory: true);
        check(File.ReadAllBytes(movieNfo).SequenceEqual(bytes) && File.GetLastWriteTimeUtc(movieNfo) == stamp, "nfo writer: the next syncs, with ids or without, do not touch it again");

        // A movie.nfo that names other ids is the user's or Jellyfin's choice: never replaced.
        var other = Rich.Replace("</movie>", "  <uniqueid type=\"tmdb\" default=\"true\">111</uniqueid>\n  <uniqueid type=\"imdb\">tt0000111</uniqueid>\n</movie>", StringComparison.Ordinal);
        File.WriteAllText(movieNfo, other);
        await f.Engine.SyncTorrentAsync(movie, "Movies", tmdbId: 990030, imdbId: "tt0990030", forceCategory: true);
        check(File.ReadAllText(movieNfo) == other, "nfo writer: a movie.nfo with other ids is left as it is");

        // Files the plugin could not write back exactly are left alone: too large for an NFO, another encoding declared,
        // bytes that are not UTF-8.
        var huge = Rich.Replace("</movie>", "  <!-- " + new string('x', 1024 * 1024 + 10) + " -->\n</movie>", StringComparison.Ordinal);
        var cp1251 = System.Text.Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"windows-1251\"?>\n<movie>\n  <title>") .Concat(new byte[] { 0xCB, 0xFE, 0xEC, 0xE5, 0xED })
            .Concat(System.Text.Encoding.ASCII.GetBytes("</title>\n</movie>\n")).ToArray();
        var undeclared = new byte[] { 0x3C, 0x6D, 0x6F, 0x76, 0x69, 0x65, 0x3E, 0xCB, 0xFE, 0xEC, 0xE5, 0xED, 0x3C, 0x2F, 0x6D, 0x6F, 0x76, 0x69, 0x65, 0x3E, 0x0A };
        foreach (var (name, content) in new[] { ("too large", System.Text.Encoding.UTF8.GetBytes(huge)), ("windows-1251", cp1251), ("not UTF-8", undeclared) })
        {
            File.WriteAllBytes(movieNfo, content);
            await f.Engine.SyncTorrentAsync(movie, "Movies", tmdbId: 990030, imdbId: "tt0990030", forceCategory: true);
            check(File.ReadAllBytes(movieNfo).SequenceEqual(content), $"nfo writer: a movie.nfo the plugin cannot write back exactly is left alone ({name})");
        }

        // A collection (several movies in one folder) keeps one NFO per movie, as before.
        var pack = LibFixture.Torrent(LibFixture.Hash("nfo-writer-pack"), "Synthetic Duology 2001-2002", "Movies", (1, "Pack/Alpha.2001.mkv"), (2, "Pack/Beta.2002.mkv"));
        var p = await f.Engine.SyncTorrentAsync(pack, "Movies", forceCategory: true);
        var packNfos = p.CreatedStrmFiles.Select(s => Path.ChangeExtension(s, ".nfo")).ToList();
        check(p.Success && p.CreatedStrmFiles.Count == 2 && packNfos.All(File.Exists), "nfo writer: each movie of a collection keeps an NFO of its own");
    }
}
