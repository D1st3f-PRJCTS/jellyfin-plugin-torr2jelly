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

        // A collection (several movies in one folder) keeps one NFO per movie, as before.
        var pack = LibFixture.Torrent(LibFixture.Hash("nfo-writer-pack"), "Synthetic Duology 2001-2002", "Movies", (1, "Pack/Alpha.2001.mkv"), (2, "Pack/Beta.2002.mkv"));
        var p = await f.Engine.SyncTorrentAsync(pack, "Movies", forceCategory: true);
        var packNfos = p.CreatedStrmFiles.Select(s => Path.ChangeExtension(s, ".nfo")).ToList();
        check(p.Success && p.CreatedStrmFiles.Count == 2 && packNfos.All(File.Exists), "nfo writer: each movie of a collection keeps an NFO of its own");
    }
}
