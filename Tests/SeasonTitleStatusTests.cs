using System.Xml.Linq;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// A season released as a title of its own (renumbered by the season map), and the state of a placeholder in its .nfo
/// and on its item. Made-up titles.
/// </summary>
public static class SeasonTitleStatusTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        SeasonTitleRules(check);
        await SeasonTitleServiceTests(check);
        EpisodeCountingTests(check);
        StatusNfoRules(check);
        ItemRefresherTests(check);
        await UpdateNfoRules(check);
        await MoviePlaceholderStatus(check);
        await SeriesPlaceholderStatus(check);
    }

    private static TorrentSearchResult R(string title, int? tmdb = null, int? tvdb = null, string? imdb = null)
        => new() { Title = title, TmdbId = tmdb, TvdbId = tvdb, ImdbId = imdb, DownloadUrl = "http://indexer.test/download/x" };

    // ---------------------------------------------------------------- the rules of SeasonTitle
    private static void SeasonTitleRules(Action<bool, string> check)
    {
        var info = new TmdbSeasonInfo("Other Worlds", 2021, 3);
        var english = SeasonTitle.For(2, info, new[] { "Other Worlds" }, new[] { "Synthetic Show" });
        check(english != null && english.Season == 2 && english.Year == 2021 && english.EpisodeCount == 3 && english.Names.SequenceEqual(new[] { "Other Worlds" }) && english.SeasonMap.Count == 1 && english.SeasonMap[1] == 2, "season title: season 2 with its own name, year and length");

        check(SeasonTitle.For(1, info, new[] { "Other Worlds" }, new[] { "Synthetic Show" }) == null && SeasonTitle.For(0, info, new[] { "Other Worlds" }, new[] { "Synthetic Show" }) == null, "season title: the first season is never one");
        check(SeasonTitle.For(2, new TmdbSeasonInfo("Other Worlds", null, 3), new[] { "Other Worlds" }, new[] { "Synthetic Show" }) == null && SeasonTitle.For(2, null, new[] { "Other Worlds" }, new[] { "Synthetic Show" }) == null, "season title: no air year, no season title");
        check(SeasonTitle.For(2, info, new[] { "Season 2", "Сезон 2", "Specials", "Synthetic Show", " ", null }, new[] { "Synthetic Show" }) == null, "season title: only generic names (Season 2, Сезон 2, Specials, the series' own title): none");
        check(SeasonTitle.For(2, info, new[] { "Other Worlds" }, new string?[] { null, " " }) == null, "season title: without a series name nothing can be matched");
        var mixed = SeasonTitle.For(2, info, new[] { "Сезон 2", "Інші світи", "other worlds", "Other Worlds" }, new[] { "Synthetic Show" });
        check(mixed != null && mixed.Names.SequenceEqual(new[] { "Інші світи", "other worlds" }), "season title: generic names drop out, the rest stay, once each (case aside)");

        var match = english!;
        check(match.Matches(R("Synthetic Show: Other Worlds (2021) S01 1080p"), 4242, 77, out var d1) && d1 == null, "season title: «Series: Name (year) S01» is the season");
        check(match.Matches(R("Synthetic Show Other Worlds 2021 S01E01-03 WEB-DL"), 4242, 77, out _), "season title: without the colon and the brackets too");
        var ukr = SeasonTitle.For(2, info, new[] { "Інші світи", "Other Worlds" }, new[] { "Вигаданий серіал", "Synthetic Show" })!;
        check(ukr.Matches(R("Вигаданий серіал: Інші світи / Synthetic Show: Other Worlds (Сезон 1) (2021)"), 4242, 77, out _), "season title: a Ukrainian and English title with «(Сезон 1)» is the season");
        check(ukr.Matches(R("Synthetic Show: Other Worlds (2021) S01"), 4242, 77, out _) && ukr.Matches(R("Вигаданий серіал Інші світи 2021 S01"), 4242, 77, out _), "season title: either language alone");

        check(!match.Matches(R("Synthetic Show: Other Worlds S01 1080p"), 4242, 77, out var noYear) && noYear != null && noYear.Contains("2021"), "season title: no year in the name: refused, the detail names the year");
        check(!match.Matches(R("Other Worlds (2021) S01 1080p"), 4242, 77, out var noSeries) && noSeries == null, "season title: the season's name without the series' title is no such release, no detail");
        check(!match.Matches(R("Synthetic Show S01 (2021) 1080p"), 4242, 77, out var plain) && plain == null, "season title: the series' title alone is no such release");
        check(!match.Matches(R("Synthetic Show: Other Worlds (2021) S01", tmdb: 999), 4242, 77, out var otherTmdb) && otherTmdb != null && otherTmdb.Contains("999"), "season title: another TMDb id: refused with the ids");
        check(!match.Matches(R("Synthetic Show: Other Worlds (2021) S01", tvdb: 5), 4242, 77, out var otherTvdb) && otherTvdb != null && otherTvdb.Contains("TVDB"), "season title: another TVDB id: refused with the ids");
        check(match.Matches(R("Synthetic Show: Other Worlds (2021) S01", tmdb: 4242, tvdb: 77, imdb: "tt9999999"), 4242, 77, out _), "season title: the same ids pass, and another IMDb id too (IMDb lists such a season as a title of its own)");
        check(match.Matches(R("Synthetic Show: Other Worlds (2021) S01", tvdb: 5), 4242, null, out _), "season title: a TVDB id is judged only when the series has one");
        check(!match.Matches(R("Synthetic Show: Other Worlds (2021) S02"), 4242, 77, out var s2) && s2 != null && s2.Contains("S02"), "season title: S02 in the name: refused");
        check(!match.Matches(R("Synthetic Show: Other Worlds (2021) S01E01-12"), 4242, 77, out var tooMany) && tooMany != null && tooMany.Contains("E12") && tooMany.Contains('3'), "season title: more episodes than the season has: refused");
        check(match.Matches(R("Synthetic Show: Other Worlds (2021) S01E01-03"), 4242, 77, out _), "season title: exactly the season's length passes");
        check(!match.Matches(R("Totally Different: Other Worlds (2021) S01"), 4242, 77, out _), "season title: another series' title");

        var shows = new[] { "Show.S01E01.mkv", "Show.S01E02.mkv", "Show.S01E03.mkv" };
        check(match.CheckFiles(shows) == null, "season title files: season one only: fine");
        check(match.CheckFiles(new[] { "Show S01/Show.S01E01.mkv", "Show S01/Show.S01E02.mkv" }) == null, "season title files: in a folder: fine");
        check(match.CheckFiles(new[] { "Show.S01E01.mkv", "Show.S02E01.mkv" }) is { } mixedFiles && mixedFiles.Contains("S02"), "season title files: S01 and S02 in the files: a reason");
        check(match.CheckFiles(new[] { "Show.S01E01.mkv", "Show.S01E02-E05.mkv" }) is { } longFiles && longFiles.Contains("E05"), "season title files: more episodes than the season: a reason");
        check(match.CheckFiles(Array.Empty<string>()) == "немає відеофайлів", "season title files: no video file: a reason");
    }

    // ---------------------------------------------------------------- NewEpisodesService with a season of its own title
    private static List<object> Seasons(string season2Name, int? year)
        => new() { new { season_number = 1, name = "Season 1", air_date = "2020-01-05", episode_count = 3 }, new { season_number = 2, name = season2Name, air_date = year == null ? null : year + "-03-03", episode_count = 3 } };

    private static async Task<SeriesFixture> Stage(int? year = 2021, string language = "uk")
    {
        var f = new SeriesFixture();
        f.Config.DefaultLanguage = language;
        f.TmdbSeasonsByLanguage["uk-UA"] = Seasons("Сезон 2", year);
        f.TmdbSeasonsByLanguage["en-US"] = Seasons("Other Worlds", year);
        await f.Have("A", "Show S01E01-03 1080p UKR", 1, 1, 3);
        f.Air(2, 3);
        return f;
    }

    private static async Task SeasonTitleServiceTests(Action<bool, string> check)
    {
        const string Titled = "Show: Other Worlds (2021) S01E01-03 1080p UKR";

        // TMDb: names, years, lengths
        using (var f = await Stage())
        {
            var state = await f.Tmdb.GetSeriesStateAsync(4242);
            check(state.Seasons.Count == 2 && state.Seasons[2].Name == "Сезон 2" && state.Seasons[2].Year == 2021 && state.Seasons[2].EpisodeCount == 3 && state.Seasons[1].Year == 2020 && !state.Seasons.ContainsKey(0), "tmdb: the regular seasons with name, air year and length");
            var english = await f.Tmdb.GetSeasonNamesAsync(4242, "en-US");
            check(english.Count == 2 && english[2] == "Other Worlds" && english[1] == "Season 1" && !english.ContainsKey(0), "tmdb: the season names in another language");
        }

        using (var f = new SeriesFixture())
        {
            f.TmdbSeasons = new() { new { season_number = 1, name = "S", air_date = "", episode_count = 2 }, new { season_number = 2, name = "S2", air_date = "x", episode_count = 2 }, new { season_number = 3, name = "S3", episode_count = 2 } };
            f.TmdbOverview = "Вигадана історія.";
            var state = await f.Tmdb.GetSeriesStateAsync(4242);
            check(state.Seasons.Values.All(s => s.Year == null) && state.Overview == "Вигадана історія.", "tmdb: a missing or unreadable air date is no year; the overview is read");
        }

        // the season is added renumbered
        using (var f = await Stage())
        {
            var svc = f.NewService(grabs: Memory2(f));
            var before = f.Strm();
            var hash = f.Offer("N", Titled, 1, 1, 3);
            var report = await svc.RunAsync(true, null, default);
            var after = f.Strm();
            var season2 = after.Where(kv => kv.Key.Contains("Season 02")).ToList();
            check(report.Added == 3 && season2.Count == 3 && season2.All(kv => TorrentHash.Equal(kv.Value, hash)) && Enumerable.Range(1, 3).All(n => season2.Any(kv => kv.Key.Contains($"S02E{n:D2}"))), "season title: the files are written as Season 02, S02E01-S02E03");
            check(before.All(kv => after.TryGetValue(kv.Key, out var h) && h == kv.Value) && !after.Any(kv => TorrentHash.Equal(kv.Value, hash) && kv.Key.Contains("Season 01")), "season title: season 1 of the library is not touched");
            check(f.Engine.GetManifestEntry(hash)?.SeasonMap is { Count: 1 } map && map[1] == 2, "season title: the manifest entry carries the season map {1: 2}");
            var state = svc.Status().Single();
            check(state.State == "added" && state.LastAdded == "S02E01, S02E02, S02E03" && state.Missing.Count == 0 && state.Message!.Contains("S01 → S02") && state.Message.Contains("Other Worlds"), "season title: the state says what was added and how it was renumbered");
            check(state.Candidates.Any(c => c.Picked && c.Title == Titled), "season title: the release is the picked candidate");
            check(f.Searches.Any(q => q.Contains("Show Other Worlds")), "season title: the trackers were asked for «series + season name»");
            var downloads = f.Downloads; var uploads = f.Uploads;
            f.Now = f.Now.AddDays(1);
            await svc.RunAsync(true, null, default);
            check(f.Downloads == downloads && f.Uploads == uploads && f.Strm().Count == 6 && svc.Status().Single().State is "complete" or "added", "season title: the next run adds nothing and writes nothing twice");
        }

        // English names: asked once a day
        using (var f = await Stage())
        {
            var svc = f.NewService();
            f.Offer("N", Titled, 1, 1, 3);
            await svc.RunAsync(true, null, default);
            var first = f.EnglishNameCalls;
            check(first >= 1, "season title: the English names come from TMDb when the language is Ukrainian");
            f.Offers.Clear();
            f.Air(2, 4); // a missing episode: searched again
            f.Now = f.Now.AddHours(2);
            await svc.RunAsync(true, null, default);
            var second = f.EnglishNameCalls;
            f.Now = f.Now.AddHours(25);
            await svc.RunAsync(true, null, default);
            check(second - first == 0 && f.EnglishNameCalls - second >= 1, "season title: a repeated search within 24 h uses the cache, a day later asks again");
        }

        // with the English language no second lookup is needed
        using (var f = await Stage(language: "en"))
        {
            var svc = f.NewService();
            f.Offer("N", Titled, 1, 1, 3);
            await svc.RunAsync(true, null, default);
            check(svc.Status().Single().Candidates.Any(c => c.Picked) && f.Strm().Count(kv => kv.Key.Contains("Season 02")) == 3, "season title: with English as the language the season name from the series' own answer is enough");
        }

        // a failing English lookup leaves the configured names
        using (var f = await Stage())
        {
            f.TmdbSeasonsByLanguage["uk-UA"] = Seasons("Other Worlds", 2021);
            f.TmdbSeasonsByLanguage.Remove("en-US");
            var svc = f.NewService();
            f.Offer("N", Titled, 1, 1, 3);
            await svc.RunAsync(true, null, default);
            check(svc.Status().Single().Candidates.Any(c => c.Picked), "season title: a season name in the configured language alone is enough");
        }

        // refusals
        using (var f = await Stage(year: null))
        {
            var svc = f.NewService();
            f.Offer("N", "Show: Other Worlds S01E01-03 1080p UKR", 1, 1, 3);
            await svc.RunAsync(true, null, default);
            check(f.Strm().Count == 3 && !f.Searches.Any(q => q.Contains("Other Worlds")), "season title: TMDb gives the season no year: it is no title of its own, not searched by it");
        }

        using (var f = await Stage())
        {
            var svc = f.NewService();
            f.Offer("N", "Show: Other Worlds S01E01-03 1080p UKR", 1, 1, 3); // no year
            await svc.RunAsync(true, null, default);
            var c = svc.Status().Single().Candidates.Single();
            check(c.Rejection == "season_numbering" && c.RejectionDetail!.Contains("2021") && f.Strm().Count == 3 && f.Downloads == 0, "season title: a release without the season's year is season_numbering, with the reason, no download");
        }

        using (var f = await Stage())
        {
            var svc = f.NewService();
            f.OfferFiles("M", Titled, new (string, long)[] { ("Show.S01E01.mkv", 1000), ("Show.S01E02.mkv", 1000), ("Show.S02E01.mkv", 1000) });
            await svc.RunAsync(true, null, default);
            var c = svc.Status().Single().Candidates.Single();
            check(c.Rejection == "season_numbering" && c.RejectionDetail!.Contains("S02") && f.Downloads == 1 && f.Strm().Count == 3 && f.Uploads == 0, "season title: files with S01 and S02 are refused after the download as season_numbering, nothing written");
        }

        using (var f = await Stage())
        {
            var svc = f.NewService();
            f.Offer("N", "Show S01E01-03 1080p UKR", 1, 1, 3);
            await svc.RunAsync(true, null, default);
            var c = svc.Status().Single().Candidates.Single();
            check(c.Rejection == "wrong_season" && f.Strm().Count == 3, "season title: a release under the series' own title takes the usual way: wrong_season");
        }

        using (var f = await Stage())
        {
            var svc = f.NewService();
            f.Offer("N", "Show: Other Worlds (2021) S01E01-12 1080p UKR", 1, 1, 3);
            await svc.RunAsync(true, null, default);
            check(svc.Status().Single().Candidates.Single().Rejection == "season_numbering" && f.Strm().Count == 3, "season title: a release with more episodes than the season has: season_numbering");
        }

        using (var f = await Stage())
        {
            var svc = f.NewService();
            f.Offer("N", Titled, 1, 1, 3, tvdb: 5);
            await svc.RunAsync(true, null, default);
            check(svc.Status().Single().Candidates.Single().Rejection != null && f.Strm().Count == 3, "season title: another TVDB id: not taken");
        }

        // the tracker's updated copy replaces the earlier one in place, keeping the map
        using (var f = await Stage())
        {
            var svc = f.NewService();
            f.Air(2, 2);
            var first = f.Offer("N", "Show: Other Worlds (2021) S01E01-02 1080p UKR", 1, 1, 2);
            await svc.RunAsync(true, null, default);
            var firstFiles = f.Strm().Where(kv => kv.Key.Contains("Season 02")).Select(kv => kv.Key).ToList();
            check(firstFiles.Count == 2 && f.Engine.GetManifestEntry(first)?.SeasonMap?[1] == 2, "season title update: the first copy brings S02E01-02");
            f.Air(2, 3);
            f.Offers.Clear();
            var second = f.Offer("N2", "Show: Other Worlds (2021) S01E01-03 1080p UKR", 1, 1, 3);
            f.Now = f.Now.AddDays(1);
            await svc.RunAsync(true, null, default);
            var season2 = f.Strm().Where(kv => kv.Key.Contains("Season 02")).ToList();
            check(season2.Count == 3 && season2.All(kv => TorrentHash.Equal(kv.Value, second)) && firstFiles.All(p => season2.Any(kv => kv.Key == p)), "season title update: the updated copy supplies all three, the first two keep their file names");
            check(f.Engine.GetManifestEntry(second)?.SeasonMap is { } map && map[1] == 2 && f.Engine.GetManifestEntry(first) == null && !f.Server.ContainsKey(first), "season title update: the new entry has the map, the old torrent is gone");
            check(svc.Status().Single().Message!.Contains("оновлено") && f.Strm().Count(kv => kv.Key.Contains("Season 01")) == 3, "season title update: the state says it was updated; season 1 is untouched");
        }
    }

    private static TorrentGrabMemory Memory2(SeriesFixture f) => new(f.Paths, NullLogger<TorrentGrabMemory>.Instance) { Clock = () => f.Now };

    // ---------------------------------------------------------------- counting through the core
    private static TorrentMetadata Meta(params (string Path, long Length)[] files)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (path, length) in files)
        {
            var parts = path.Split('/');
            sb.Append("d6:lengthi").Append(length).Append("e4:pathl");
            foreach (var part in parts) sb.Append(System.Text.Encoding.UTF8.GetByteCount(part)).Append(':').Append(part);
            sb.Append("ee");
        }

        return TorrentMetadata.Read(System.Text.Encoding.UTF8.GetBytes("d4:infod5:filesl" + sb + "e4:name4:Pack12:piece lengthi16384e6:pieces0:ee"))!;
    }

    private static void EpisodeCountingTests(Action<bool, string> check)
    {
        var plain = Meta(("Show.S01E01.mkv", 1000), ("Show.S01E02.mkv", 3000), ("Show.S01E03.mkv", 5000), ("Show.S01E03.srt", 10));
        var map = new Dictionary<int, int> { [1] = 2 };
        check(NewEpisodesService.EpisodesInside(plain).SetEquals(new[] { (1, 1), (1, 2), (1, 3) }), "counting: the episodes inside, subtitles ignored");
        check(NewEpisodesService.EpisodesInside(plain, map).SetEquals(new[] { (2, 1), (2, 2), (2, 3) }), "counting: with a season map the series' numbers");
        check(NewEpisodesService.EpisodesInside(plain, new Dictionary<int, int> { [5] = 6 }).SetEquals(new[] { (1, 1), (1, 2), (1, 3) }), "counting: a map of another season changes nothing");

        var multi = Meta(("Show.S01E01-E02.mkv", 4000), ("Show.S01E03.mkv", 5000));
        check(NewEpisodesService.EpisodesInside(multi, map).SetEquals(new[] { (2, 1), (2, 2), (2, 3) }), "counting: a double episode counts both");

        // the same episodes as the library names them
        var paths = new[] { "Pack/Show - 10.mkv", "Pack/Show - 2.mkv", "Pack/Show - 1.mkv" };
        var natural = Meta(paths.Select(p => (p, 1000L)).ToArray());
        var expected = LayoutPlanner.EpisodesOf(NewEpisodesService.VideoPaths(natural)).SelectMany(e => Enumerable.Range(e.Episode, e.LastEpisode - e.Episode + 1).Select(n => (e.Season, n))).ToHashSet();
        check(NewEpisodesService.EpisodesInside(natural).SetEquals(expected) && expected.Count == 3, "counting: the same set as the library layout, in natural order of the file names");

        check(NewEpisodesService.EpisodeBytes(plain, new HashSet<(int, int)> { (1, 1), (1, 3) }) == 3000, "bytes: the average of the files of the wanted episodes");
        check(NewEpisodesService.EpisodeBytes(plain, new HashSet<(int, int)> { (2, 1), (2, 3) }, map) == 3000, "bytes: the same through the season map");
        check(NewEpisodesService.EpisodeBytes(plain, new HashSet<(int, int)> { (1, 1) }, map) == null && NewEpisodesService.EpisodeBytes(plain, new HashSet<(int, int)> { (2, 1) }) == null, "bytes: an episode that is not in these numbers is not counted");
        check(NewEpisodesService.EpisodeBytes(multi, new HashSet<(int, int)> { (1, 1) }) == 2000 && NewEpisodesService.EpisodeBytes(multi, new HashSet<(int, int)> { (1, 1), (1, 3) }) == 3500, "bytes: a double episode is shared between its episodes");
    }

    // ---------------------------------------------------------------- PlaceholderStatusNfo
    private const string Marker = PlaceholderStatusNfo.Marker;

    private static void StatusNfoRules(Action<bool, string> check)
    {
        var bare = "<movie><title>Synthetic Movie</title></movie>";
        var applied = PlaceholderStatusNfo.Apply(bare, "шукаємо роздачу.", "Вигаданий опис.");
        var doc = XDocument.Parse(applied!);
        check(doc.Root!.Element("plot")!.Value == Marker + " шукаємо роздачу.\n\nВигаданий опис." && doc.Root.Elements("tag").Count(t => t.Value == PlaceholderStatusNfo.Tag) == 1 && doc.Root.Element("title")!.Value == "Synthetic Movie", "nfo status: no plot: the line and TMDb's overview below it, the tag, the rest kept");
        check(PlaceholderStatusNfo.Apply(bare, "шукаємо роздачу.", null) is { } noOverview && XDocument.Parse(noOverview).Root!.Element("plot")!.Value == Marker + " шукаємо роздачу.", "nfo status: no plot and no overview: the line alone");

        var own = "<movie><plot>Власний опис.\nДругий рядок.</plot></movie>";
        var withOwn = PlaceholderStatusNfo.Apply(own, "перша.", "Опис з TMDb.")!;
        check(XDocument.Parse(withOwn).Root!.Element("plot")!.Value == Marker + " перша.\n\nВласний опис.\nДругий рядок.", "nfo status: an existing plot stays under the line, TMDb's overview is not used");

        var replaced = PlaceholderStatusNfo.Apply(withOwn, "друга.", null)!;
        check(XDocument.Parse(replaced).Root!.Element("plot")!.Value == Marker + " друга.\n\nВласний опис.\nДругий рядок." && XDocument.Parse(replaced).Root!.Elements("tag").Count() == 1, "nfo status: the old line is replaced, never doubled; one tag");
        check(PlaceholderStatusNfo.Apply(replaced, "друга.", "x") == null, "nfo status: nothing changes: null");
        check(PlaceholderStatusNfo.Apply("<movie><plot>" + Marker + " a.</plot><tag>Torr2Jelly: чекає</tag><tag>Інший</tag></movie>", "a.", null) == null, "nfo status: a line and tag already there (other tags too): null");
        check(PlaceholderStatusNfo.Apply("<movie><plot>" + Marker + " a.</plot></movie>", "a.", null) is { } tagOnly && tagOnly.Contains(PlaceholderStatusNfo.Tag), "nfo status: the line without the tag: the tag is added");

        check(PlaceholderStatusNfo.Read(replaced) == "друга." && PlaceholderStatusNfo.Read(bare) == null && PlaceholderStatusNfo.Read(null) == null && PlaceholderStatusNfo.Read("<movie") == null, "nfo status: Read gives the line without the marker, or null");
        check(PlaceholderStatusNfo.ComposePlot("Опис", "стан", null) == Marker + " стан\n\nОпис" && PlaceholderStatusNfo.ComposePlot(Marker + " старий\n\nОпис", "новий", "x") == Marker + " новий\n\nОпис" && PlaceholderStatusNfo.ComposePlot(null, "стан", "О") == Marker + " стан\n\nО" && PlaceholderStatusNfo.ComposePlot("", "стан", " ") == Marker + " стан", "nfo status: ComposePlot");
        check(PlaceholderStatusNfo.StripStatus(Marker + " a\r\n\r\nОпис\r\n") == "Опис" && PlaceholderStatusNfo.StripStatus(null) == "" && PlaceholderStatusNfo.StripStatus("Опис") == "Опис", "nfo status: StripStatus leaves only the description");

        var cleared = PlaceholderStatusNfo.Clear(replaced)!;
        var clearedDoc = XDocument.Parse(cleared);
        check(clearedDoc.Root!.Element("plot")!.Value == "Власний опис.\nДругий рядок." && !clearedDoc.Root.Elements("tag").Any(), "nfo status: Clear takes out the line and the tag, the description stays");
        check(PlaceholderStatusNfo.Clear(cleared) == null && PlaceholderStatusNfo.Clear(bare) == null, "nfo status: nothing to clear: null");
        check(PlaceholderStatusNfo.Clear("<movie><tag>Інший</tag></movie>") == null, "nfo status: another tag is not ours");
        check(XDocument.Parse(PlaceholderStatusNfo.Clear(PlaceholderStatusNfo.Apply(bare, "x", null)!)!).Root!.Element("plot")?.Value == "", "nfo status: apply then clear leaves an empty plot, no line");

        // safety
        check(PlaceholderStatusNfo.Apply("<movie><title>x</title>", "s", null) == null && PlaceholderStatusNfo.Apply("not xml", "s", null) == null && PlaceholderStatusNfo.Apply("", "s", null) == null && PlaceholderStatusNfo.Apply(null, "s", null) == null, "nfo status: a broken or missing .nfo is left alone");
        check(PlaceholderStatusNfo.Clear("<movie><plot>" + Marker + " x</plot>") == null && PlaceholderStatusNfo.Clear("") == null && PlaceholderStatusNfo.Clear(null) == null, "nfo status: Clear leaves a broken .nfo alone too");
        check(PlaceholderStatusNfo.Apply(bare, "  ", null) == null, "nfo status: a blank state writes nothing");
        var dtd = "<!DOCTYPE movie [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><movie><plot>&x;</plot></movie>";
        check(PlaceholderStatusNfo.Apply(dtd, "s", null) == null && PlaceholderStatusNfo.Read(dtd) == null && PlaceholderStatusNfo.Clear(dtd) == null, "nfo status: a DTD is refused, nothing is resolved");
        var bom = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<movie><title>Synthetic Movie</title></movie>";
        var fromBom = PlaceholderStatusNfo.Apply(bom, "s", null);
        check(fromBom != null && !fromBom.StartsWith('\uFEFF') && fromBom.Contains("Synthetic Movie") && fromBom.Contains("<?xml") && PlaceholderStatusNfo.Read(bom) == null, "nfo status: a BOM is read, the written text has none; the declaration stays");
        check(PlaceholderStatusNfo.Apply("<?xml version=\"1.0\"?>\n<tvshow><title>A &amp; B</title></tvshow>", "s", null)!.Contains("A &amp; B"), "nfo status: the rest of the document is kept as it was (escapes)");
    }

    // ---------------------------------------------------------------- ItemRefresher
    private static void ItemRefresherTests(Action<bool, string> check)
    {
        var saved = new List<MediaBrowser.Controller.Entities.BaseItem>();
        var refresher = new ItemRefresher(System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>(), NullLogger<ItemRefresher>.Instance)
        {
            Save = (item, _) => { saved.Add(item); return Task.CompletedTask; }
        };
        var found = new Dictionary<string, MediaBrowser.Controller.Entities.BaseItem>();
        refresher.FindItem = (path, _) => found.GetValueOrDefault(path);
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = "/m/x.strm" };
        found["/m/x.strm"] = movie;

        check(!refresher.ApplyStatusAsync("/m/none.strm", false, "стан", null, default).GetAwaiter().GetResult() && saved.Count == 0, "refresher: no item at the path: false, nothing saved");
        check(refresher.ApplyStatusAsync("/m/x.strm", false, "шукаємо.", "Опис TMDb.", default).GetAwaiter().GetResult() && movie.Overview == Marker + " шукаємо.\n\nОпис TMDb." && movie.Tags.Contains(PlaceholderStatusNfo.Tag) && saved.Count == 1, "refresher: the overview and the tag are set, the item saved");
        check(!refresher.ApplyStatusAsync("/m/x.strm", false, "шукаємо.", "Опис TMDb.", default).GetAwaiter().GetResult() && saved.Count == 1, "refresher: nothing changed: false, no save");
        check(refresher.ApplyStatusAsync("/m/x.strm", false, "інакше.", "Опис TMDb.", default).GetAwaiter().GetResult() && movie.Overview == Marker + " інакше.\n\nОпис TMDb." && movie.Tags.Count(t => t == PlaceholderStatusNfo.Tag) == 1 && saved.Count == 2, "refresher: a new state replaces the line, one tag");
        check(refresher.ApplyStatusAsync("/m/x.strm", false, null, null, default).GetAwaiter().GetResult() && movie.Overview == "Опис TMDb." && !movie.Tags.Contains(PlaceholderStatusNfo.Tag) && saved.Count == 3, "refresher: no status: the line and the tag come off, the description stays");
        check(!refresher.ApplyStatusAsync("/m/x.strm", false, null, null, default).GetAwaiter().GetResult() && saved.Count == 3, "refresher: nothing to take off: false");

        var other = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = "/m/y.strm", Overview = null, Tags = new[] { "Власний" } };
        found["/m/y.strm"] = other;
        check(refresher.ApplyStatusAsync("/m/y.strm", false, "x.", null, default).GetAwaiter().GetResult() && other.Overview == Marker + " x." && other.Tags.SequenceEqual(new[] { "Власний", PlaceholderStatusNfo.Tag }), "refresher: other tags are kept");
        check(refresher.ApplyStatusAsync("/m/y.strm", false, null, null, default).GetAwaiter().GetResult() && other.Overview == null && other.Tags.SequenceEqual(new[] { "Власний" }), "refresher: and kept when it comes off; an empty description is none");

        var failing = new ItemRefresher(System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>(), NullLogger<ItemRefresher>.Instance)
        {
            FindItem = (_, _) => throw new InvalidOperationException("library failed")
        };
        check(!failing.ApplyStatusAsync("/m/x.strm", false, "x", null, default).GetAwaiter().GetResult(), "refresher: a failing library is no error, only false");
        var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var cancelling = new ItemRefresher(System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>(), NullLogger<ItemRefresher>.Instance)
        {
            FindItem = (_, _) => throw new OperationCanceledException(cancelled.Token)
        };
        var threw = false;
        try { cancelling.ApplyStatusAsync("/m/x.strm", false, "x", null, cancelled.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { threw = true; }
        check(threw, "refresher: a cancellation is passed on");
    }

    // ---------------------------------------------------------------- UpdateNfoAsync
    private static async Task UpdateNfoRules(Action<bool, string> check)
    {
        using (var f = new Fixture())
        {
            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "Synthetic Movie", 2020, "tt0000001", null);
            var folder = created.Folder!;
            var nfo = Path.Combine(folder, "movie.nfo");
            check(await f.Engine.UpdateNfoAsync(nfo, c => (c ?? "<movie/>").Replace("<movie", "<movie").Replace("</movie>", "<tag>t</tag></movie>"), default) && File.ReadAllText(nfo).Contains("<tag>t</tag>"), "update nfo: the folder of a movie placeholder: written");

            var inside = Path.Combine(f.Root, "movies", "Movies Elsewhere");
            check(!await f.Engine.UpdateNfoAsync(Path.Combine(f.Root, "outside-library", "movie.nfo"), _ => "<movie/>", default) && !File.Exists(Path.Combine(f.Root, "outside-library", "movie.nfo")), "update nfo: a folder outside the category roots: refused");
            var categoryRoot = Path.GetDirectoryName(folder)!;
            check(!await f.Engine.UpdateNfoAsync(Path.Combine(categoryRoot, "movie.nfo"), _ => "<movie/>", default) && !File.Exists(Path.Combine(categoryRoot, "movie.nfo")), "update nfo: the category root itself: refused");
            var empty = Path.Combine(categoryRoot, "Empty Folder (2019)");
            Directory.CreateDirectory(empty);
            check(!await f.Engine.UpdateNfoAsync(Path.Combine(empty, "movie.nfo"), _ => "<movie/>", default) && !File.Exists(Path.Combine(empty, "movie.nfo")), "update nfo: a folder with no placeholder and no manifest entry: refused");
            check(!await f.Engine.UpdateNfoAsync(Path.Combine(folder, "movie.txt"), _ => "x", default), "update nfo: only .nfo files");
            check(!await f.Engine.UpdateNfoAsync(Path.Combine(folder, "missing-folder", "movie.nfo"), _ => "<movie/>", default), "update nfo: a folder that does not exist is not made");
        }

        using (var f = new SeriesFixture())
        {
            var created = await f.Engine.CreateSeriesPlaceholderAsync("Shows", "Show", 2024, null, 77, 4242);
            var folder = created.Folder!;
            var season = Directory.GetDirectories(folder).FirstOrDefault();
            check(await f.Engine.UpdateNfoAsync(Path.Combine(folder, "tvshow.nfo"), _ => "<tvshow><title>Show</title></tvshow>", default), "update nfo: the series placeholder's folder: written");
            check(season != null && await f.Engine.UpdateNfoAsync(Path.Combine(season, "season.nfo"), _ => "<season/>", default), "update nfo: its season folder (the placeholder is one level down): written");
            var plain = Path.Combine(Path.GetDirectoryName(folder)!, "Plain (2018)");
            Directory.CreateDirectory(Path.Combine(plain, "Season 01"));
            check(!await f.Engine.UpdateNfoAsync(Path.Combine(plain, "tvshow.nfo"), _ => "<tvshow/>", default) && !await f.Engine.UpdateNfoAsync(Path.Combine(plain, "Season 01", "season.nfo"), _ => "<season/>", default), "update nfo: a series folder without a placeholder or a torrent: refused");
            await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
            check(await f.Engine.UpdateNfoAsync(Path.Combine(f.SeriesDir, "tvshow.nfo"), _ => "<tvshow><title>Real</title></tvshow>", default), "update nfo: a folder of a real torrent: still written");
        }
    }

    // ---------------------------------------------------------------- the movie placeholder's line
    private static ItemRefresher Refresher(Dictionary<string, MediaBrowser.Controller.Entities.BaseItem> items, List<string> finds, List<MediaBrowser.Controller.Entities.BaseItem> saved)
        => new(System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>(), NullLogger<ItemRefresher>.Instance)
        {
            FindItem = (path, _) => { lock (finds) finds.Add(path); return items.GetValueOrDefault(path); },
            Save = (item, _) => { saved.Add(item); return Task.CompletedTask; }
        };

    private static async Task MoviePlaceholderStatus(Action<bool, string> check)
    {
        // the lines themselves
        var since = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var date = since.ToLocalTime().ToString("dd.MM.yyyy");
        check(PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "waiting", WaitingSinceUtc = since, Message = "нема релізу" }) == $"шукаємо роздачу з {date}: нема релізу.", "movie line: waiting, with the date and the reason");
        check(PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "waiting" }) == "шукаємо роздачу." && PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "waiting", Message = " " }) == "шукаємо роздачу.", "movie line: waiting, nothing else known");
        check(PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "error", Message = "ids" }) == "автопошук не вдається: ids." && PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "no_id", Message = "TMDb не знає" }) == "автопошук не вдається: TMDb не знає." && PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "error" }) == "автопошук не вдається.", "movie line: error and no_id");
        check(PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "added" }) == null && PlaceholderMoviesService.StatusLine(new MovieWatchDto { State = "exists" }) == null, "movie line: added and exists have none");

        using (var f = new Fixture())
        {
            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Quiver", 1999, "tt0700603", null);
            var nfo = Path.Combine(created.Folder!, "movie.nfo");
            var strm = Directory.GetFiles(created.Folder!, "*.strm").Single();
            var items = new Dictionary<string, MediaBrowser.Controller.Entities.BaseItem> { [strm] = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Path = strm } };
            var finds = new List<string>(); var saved = new List<MediaBrowser.Controller.Entities.BaseItem>();
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, f.Paths, NullLogger<PlaceholderMoviesService>.Instance, refresher: Refresher(items, finds, saved)) { SearchDelay = TimeSpan.Zero, Clock = () => now };
            f.FindReturnsQuiver = true;
            f.MissingIds = true; // only releases without ids: not proof enough: it keeps waiting
            await service.RunAsync(true, default);
            var line = PlaceholderStatusNfo.Read(File.ReadAllText(nfo));
            check(line != null && line.StartsWith("шукаємо роздачу з ") && line.EndsWith('.') && File.ReadAllText(nfo).Contains(PlaceholderStatusNfo.Tag), "movie status: after the check movie.nfo says it is searching, with the tag");
            check(XDocument.Parse(File.ReadAllText(nfo)).Root!.Element("plot")!.Value.Contains("Опис"), "movie status: TMDb's overview is below the line");
            var item = items[strm];
            check(finds.Single() == strm && item.Overview!.StartsWith(Marker) && item.Tags.Contains(PlaceholderStatusNfo.Tag) && saved.Count == 1, "movie status: the Jellyfin item of the placeholder .strm got it too");

            // unchanged: the file is not written again
            File.SetLastWriteTimeUtc(nfo, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var text = File.ReadAllText(nfo);
            now = now.AddDays(2);
            await service.RunAsync(true, default);
            check(File.ReadAllText(nfo) == text && File.GetLastWriteTimeUtc(nfo).Year == 2001, "movie status: the same state: the .nfo is not rewritten");
            check(saved.Count == 1, "movie status: nor is the item saved again");

            // filled: the line goes, the item is not touched
            f.MissingIds = false;
            now = now.AddDays(2);
            var findsBefore = finds.Count;
            await service.RunAsync(true, default);
            check(service.Status().Single().State == "added", "movie status: the placeholder was filled");
            var after = File.Exists(nfo) ? File.ReadAllText(nfo) : "";
            check(!after.Contains(Marker) && !after.Contains(PlaceholderStatusNfo.Tag), "movie status: a filled placeholder's .nfo has no line and no tag");
            check(finds.Count == findsBefore && saved.Count == 1, "movie status: the item of a filled placeholder is not looked up (it is a new item)");
        }

        // no id: the line says the search cannot work
        using (var f = new Fixture())
        {
            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Quiver", 1999, "tt0700603", null);
            var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, f.Paths, NullLogger<PlaceholderMoviesService>.Instance) { SearchDelay = TimeSpan.Zero };
            await service.RunAsync(true, default); // TMDb does not know the IMDb id
            check(service.Status().Single().State == "no_id" && PlaceholderStatusNfo.Read(File.ReadAllText(Path.Combine(created.Folder!, "movie.nfo")))!.StartsWith("автопошук не вдається: TMDb не знає"), "movie status: no_id is on the placeholder's .nfo (no refresher needed)");
        }
    }

    // ---------------------------------------------------------------- the series placeholder's line
    private static async Task SeriesPlaceholderStatus(Action<bool, string> check)
    {
        var since = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var date = since.ToLocalTime().ToString("dd.MM.yyyy");
        check(NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "missing", MissingSinceUtc = since, Message = "ще немає" }) == $"шукаємо роздачу з {date}: ще немає." && NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "added" }) == "шукаємо роздачу." && NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "missing" }) == "шукаємо роздачу.", "series line: missing / added");
        check(NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "placeholder" }) == "автопошук для заглушок серіалів вимкнено в налаштуваннях." && NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "disabled" }) == "стеження за серіалом вимкнено." && NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "complete" }) == "ще не вийшло жодної серії.", "series line: placeholder, disabled, complete");
        check(NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "error", Message = "TMDb" }) == "автопошук не вдається: TMDb." && NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "no_id" }) == "автопошук не вдається." && NewEpisodesService.StatusLine(new EpisodeWatchDto { State = "other" }) == null, "series line: error and no_id; an unknown state has none");

        using (var f = new SeriesFixture())
        {
            f.TmdbOverview = "Вигадана історія серіалу.";
            var created = await f.Engine.CreateSeriesPlaceholderAsync("Shows", "Show", 2024, null, 77, 4242);
            var nfo = Path.Combine(created.Folder!, "tvshow.nfo");
            check(PathEq(created.Folder!, f.SeriesDir), "series status: the placeholder is in the library item's folder");
            var seasonFolder = Directory.GetDirectories(created.Folder!).Single();
            var strm = Directory.GetFiles(seasonFolder, "*.strm").FirstOrDefault();
            var items = new Dictionary<string, MediaBrowser.Controller.Entities.BaseItem> { [f.SeriesDir] = new MediaBrowser.Controller.Entities.TV.Series { Id = Guid.NewGuid(), Path = f.SeriesDir, Name = "Show" } };
            var finds = new List<string>(); var saved = new List<MediaBrowser.Controller.Entities.BaseItem>();
            var svc = f.NewService(refresher: Refresher(items, finds, saved));
            await svc.RunAsync(true, null, default);
            var state = svc.Status().Single();
            var text = File.ReadAllText(nfo);
            check(state.State == "placeholder" && PlaceholderStatusNfo.Read(text) == "автопошук для заглушок серіалів вимкнено в налаштуваннях." && text.Contains(PlaceholderStatusNfo.Tag), "series status: a series that is only a placeholder says so in tvshow.nfo");
            check(XDocument.Parse(text).Root!.Element("plot")!.Value.EndsWith("Вигадана історія серіалу."), "series status: with TMDb's overview under the line when the .nfo has no plot");
            var item = items[f.SeriesDir];
            check(finds.Contains(f.SeriesDir) && item.Overview!.StartsWith(Marker) && item.Tags.Contains(PlaceholderStatusNfo.Tag) && saved.Count == 1, "series status: the series item got the line and the tag (looked up as a folder)");

            File.SetLastWriteTimeUtc(nfo, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            f.Now = f.Now.AddDays(30);
            await svc.RunAsync(true, null, default);
            check(File.GetLastWriteTimeUtc(nfo).Year == 2001 && saved.Count == 1, "series status: the same state: neither the .nfo nor the item is written again");

            // real episodes arrive: the line and the tag are taken out
            await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
            f.Now = f.Now.AddDays(30);
            await svc.RunAsync(true, null, default);
            var cleared = File.ReadAllText(nfo);
            check(!cleared.Contains(Marker) && !cleared.Contains(PlaceholderStatusNfo.Tag), "series status: a series with real episodes: the .nfo has no line and no tag");
            check(!item.Overview!.Contains(Marker) && !item.Tags.Contains(PlaceholderStatusNfo.Tag) && saved.Count == 2 && item.Overview == "Вигадана історія серіалу.", "series status: and the item has none either, its description stays");
        }

        // a plot of its own stays; the overview of TMDb is not put in
        using (var f = new SeriesFixture())
        {
            f.TmdbOverview = "Вигадана історія серіалу.";
            var created = await f.Engine.CreateSeriesPlaceholderAsync("Shows", "Show", 2024, null, 77, 4242);
            var nfo = Path.Combine(created.Folder!, "tvshow.nfo");
            await f.Engine.UpdateNfoAsync(nfo, c => PlaceholderStatusNfo.StripStatus(null) == "" ? XDocument.Parse(c!).Root!.Element("plot") == null ? c!.Replace("</tvshow>", "<plot>Власний опис.</plot></tvshow>") : c : c, default);
            check(File.ReadAllText(nfo).Contains("Власний опис."), "series status: staged: the .nfo has a plot of its own");
            var svc = f.NewService();
            await svc.RunAsync(true, null, default);
            var plot = XDocument.Parse(File.ReadAllText(nfo)).Root!.Element("plot")!.Value;
            check(plot.StartsWith(Marker) && plot.EndsWith("Власний опис.") && !plot.Contains("Вигадана"), "series status: the plot of its own stays under the line, TMDb's overview is not used");
        }
    }

    private static bool PathEq(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('/'), Path.GetFullPath(b).TrimEnd('/'), StringComparison.Ordinal);
}
