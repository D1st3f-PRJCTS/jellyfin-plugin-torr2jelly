using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;

/// <summary>
/// The release-name parser and the title normaliser on a table of names written the way the Ukrainian trackers and the
/// scene write them. Every title here is made up (or a well-known one used as a pattern); the real names of a library
/// live only in the private corpus (see tools/corpus/README.md).
/// </summary>
public static class ParserCorpusTests
{
    public static Task RunAsync(Action<bool, string> check)
    {
        SeasonHints(check);
        FileEpisodes(check);
        Titles(check);
        Normalizer(check);
        Verifier(check);
        Coverage(check);
        return Task.CompletedTask;
    }

    // ---- what a release name says about its seasons (audit S4, S5)
    private static void SeasonHints(Action<bool, string> check)
    {
        foreach (var (title, seasons, last) in new (string, int[], int?)[]
        {
            ("Тіньова гавань (S1) / Shadow Harbor (S1) (2019) WEB-DL Ukr/Eng | Sub Ukr/Eng", new[] { 1 }, null),
            ("Iron Valley S02 2026 NF WEB-DL 1080p-GRPX", new[] { 2 }, null),
            ("Glass Orchard (S3) (2026) WEB-DL 1080p 2xUkr/Eng | Sub Ukr/Eng (S3)", new[] { 3 }, null),
            ("Quiet.Rivers.S01E07.2026.ATVP.WEB-DL.2160p.DV.HDR10+-GRPX.mkv", new[] { 1 }, 7),
            ("Northbound (S1-2) (2022-2023) WEBRip-AVC Ukr/Eng | sub Eng (S1-2)", new[] { 1, 2 }, null),
            ("Тихе місто (Сезон 2, серії 1-5 з 8) / Quiet Town (Season 2) (2024) WEB-DL 1080p", new[] { 2 }, 5),
            ("Квіткова вулиця 2 сезон (2024) WEB-DL", new[] { 2 }, null),
            ("Квіткова вулиця (Сезони 1, 3) (2024)", new[] { 1, 3 }, null),
            ("Квіткова вулиця (Сезон 1, 8 серій) (2024)", new[] { 1 }, 8),
            ("Flower Street Seasons 1 to 3 Complete 1080p", new[] { 1, 2, 3 }, null),
            ("Flower Street Seasons 1-3 Complete", new[] { 1, 2, 3 }, null),
            ("Long Road S01-S03 1080p BDRip", new[] { 1, 2, 3 }, null),
            ("Long Road 1-3 сезони (2010-2013)", new[] { 1, 2, 3 }, null),
            ("Long Road S02.E05 1080p", new[] { 2 }, 5),
            ("Аніме-серіал (S1E1-220 of 220) / Anime Series (S1E1-220) (2002-2007) DVDRip Ukr/Jap", new[] { 1 }, 220),
            ("Show (2 сезон) 6 з 10 WEB-DLRip", new[] { 2 }, 6),
            ("Show S02E01-07 1080p", new[] { 2 }, 7),
            ("Show Ｓ０２Ｅ０３ 1080p", new[] { 2 }, 3),
            ("Show Season ٢ episode ٣", Array.Empty<int>(), null),
            ("Some Movie 2019 1080p BluRay", Array.Empty<int>(), null),
            ("Season of the Witch (2011) BDRip", Array.Empty<int>(), null),
            ("Сезон дощів (2020) WEB-DL", Array.Empty<int>(), null),
        })
        {
            var tag = SeasonTag.Parse(title);
            check(tag.Seasons.SequenceEqual(seasons) && tag.LastEpisode == last,
                $"parser: season hint of '{title}' is [{string.Join(",", tag.Seasons)}] last {tag.LastEpisode?.ToString() ?? "-"}");
        }
    }

    // ---- the season and episode of a file (audit S2, S5)
    private static void FileEpisodes(Action<bool, string> check)
    {
        foreach (var (path, season, episode, end, absolute) in new (string, int, int?, int?, bool)[]
        {
            ("Show S2/Show.S02E05.mkv", 2, 5, null, false),
            ("Show.S02.E05.The.Title.mkv", 2, 5, null, false),
            ("Show S02 E05 1080p.mkv", 2, 5, null, false),
            ("Show/2 сезон/01.mkv", 2, null, null, false),
            ("Сезон 1/Епізод 05.mkv", 1, 5, null, false),
            ("Show/Сезон 3/05 серія.mkv", 3, 5, null, false),
            ("Show/Season 2/Episode 07.mkv", 2, 7, null, false),
            ("Show/Season.2/Show.Episode.3.mkv", 2, 3, null, false),
            ("Show/Season02/e04.mkv", 2, 4, null, false),
            ("Show (Season 1) (2014) BDRip/[s01e03] A Title.avi", 1, 3, null, false),
            ("Show (S01E01) (2022) WEB-DL 1080p.mkv", 1, 1, null, false),
            ("Show S01E01-E03.mkv", 1, 1, 3, false),
            ("Show S01E01-720p.mkv", 1, 1, null, false),
            ("Show 1x05.mkv", 1, 5, null, false),
            ("Show Season 4/Show.S04E10.Finale.mkv", 4, 10, null, false),
            ("Show/Season 01/Show - S01E10 [a1b2c3d4].strm", 1, 10, null, false),
            ("Show/Season 03/Show - S03E04-E05.strm", 3, 4, 5, false),
            ("Show.2nd.Season/03 серія.mkv", 2, 3, null, false),
            ("Show.S０２E０５.mkv", 2, 5, null, false),
            ("Anime (2002-2007) DVDRip/Anime 001 - Opening Day.avi", 1, 1, null, true),
            ("[GroupX] Anime Series - 05 [1080p].mkv", 1, 5, null, true),
            ("Anime Series - 105v2.mkv", 1, 105, null, true),
        })
        {
            var info = EpisodeMatcher.ParseEpisodeInfo(path, 0);
            var ok = info.SeasonNumber == season
                && (episode == null ? !info.HasEpisodeNumber : info.HasEpisodeNumber && info.EpisodeNumber == episode)
                && info.EndEpisodeNumber == end && info.IsAbsolute == absolute;
            check(ok, $"parser: '{path}' is S{info.SeasonNumber}E{info.EpisodeNumber}{(info.EndEpisodeNumber is { } e ? "-" + e : "")}{(info.IsAbsolute ? " (absolute)" : "")}");
        }

        // Digits of other scripts never throw, they are just not numbers.
        var arabic = EpisodeMatcher.ParseEpisodeInfo("Show S٠١E٠٢.mkv", 0);
        check(!arabic.HasEpisodeNumber, "parser: Arabic-Indic digits are not read as an episode (and do not throw)");
        check(EpisodeMatcher.ParseEpisodeInfo("Show/Specials/Making of.mkv", 0).SeasonNumber == 0, "parser: a Specials folder is season 0");

        // Numbering by order is natural: 1, 2, 10 (not 1, 10, 2), and episode words are read: "05 серія".
        var plan = LayoutPlanner.PlanShowEpisodes(new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration(), "/lib/Show (2024)",
            LayoutPlanner.ShowTokens("Show", null, 2024, "Show"),
            new[] { "Show/1.mkv", "Show/10.mkv", "Show/2.mkv" }.Select((p, i) => new TorrTorrentFile { Id = i + 1, Path = p }).ToList(),
            new string('a', 40), "http://ts", _ => false);
        check(plan.Single(p => p.FileId == 2).Path.EndsWith("Show - S01E03.strm", StringComparison.Ordinal) &&
              plan.Single(p => p.FileId == 3).Path.EndsWith("Show - S01E02.strm", StringComparison.Ordinal),
            "parser: files numbered by their order count 1, 2, 10 naturally");
        var words = LayoutPlanner.PlanShowEpisodes(new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration(), "/lib/Show (2024)",
            LayoutPlanner.ShowTokens("Show", null, 2024, "Show"),
            new[] { "1 серія.mkv", "10 серія.mkv", "11 серія.mkv", "2 серія.mkv" }.Select((p, i) => new TorrTorrentFile { Id = i + 1, Path = p }).ToList(),
            new string('a', 40), "http://ts", _ => false);
        check(words.Select(p => Path.GetFileName(p.Path)).OrderBy(n => n).SequenceEqual(new[] { "Show - S01E01.strm", "Show - S01E02.strm", "Show - S01E10.strm", "Show - S01E11.strm" }),
            "parser: '1, 10, 11, 2 серія' become E01, E10, E11, E02");

        // A pack of absolutely numbered files is a show; one such file alone may be a movie.
        check(EpisodeMatcher.IsShowRelease("Anime Pack DVDRip", new[] { "Anime 001 - A.avi", "Anime 002 - B.avi" }), "parser: an absolutely numbered pack is a show");
        check(!EpisodeMatcher.IsShowRelease("The 300 Movie (2006)", new[] { "300 - Rise of a Movie (2006).mkv" }), "parser: one file with a number is not a show");
        check(EpisodeMatcher.IsShowRelease("Квіткова вулиця 2 сезон (2024)"), "parser: '2 сезон' marks a show");
        check(!EpisodeMatcher.IsShowRelease("Сезон дощів (2020)"), "parser: 'Сезон дощів' is not a show");
    }

    // ---- title, original title and year of a release name (audit S6)
    private static void Titles(Action<bool, string> check)
    {
        foreach (var (raw, title, original, year) in new (string, string, string?, int?)[]
        {
            ("Terminator 2 (1991) [Remastered 2017]", "Terminator 2", null, 1991),
            ("Terminator.2.1991.Remastered.2017.1080p", "Terminator 2", null, 1991),
            ("The Proper Gentlemen (2020) 1080p", "The Proper Gentlemen", null, 2020),
            ("Hellboy (2004) Director's Cut 1080p", "Hellboy", null, 2004),
            ("2001.A.Space.Odyssey.1968.1080p", "2001 A Space Odyssey", null, 1968),
            ("Blade.Runner.2049.2017.2160p", "Blade Runner 2049", null, 2017),
            ("1922 (2019) BDRip", "1922", null, 2019),
            ("2012", "2012", null, null),
            ("Тиха гавань / Quiet Harbor (2019) WEB-DL 1080p Ukr/Eng", "Тиха гавань", "Quiet Harbor", 2019),
            ("Тиха гавань (S1) / Quiet Harbor (S1) (2019) WEB-DL Ukr/Eng | Sub Ukr/Eng (S1)", "Тиха гавань", "Quiet Harbor", 2019),
            ("Мережа (1999) / The Net Grid (1999) BDRip", "Мережа", "The Net Grid", 1999),
            ("Quiet.Harbor.S01E07.2026.ATVP.WEB-DL.2160p.DV.HDR10+-GRPX", "Quiet Harbor", null, 2026),
            ("Iron Valley AKA Eisental S02 2026 NF WEB-DL 1080p-GRPX", "Iron Valley", null, 2026),
            ("Sweet Bee S01 2024 NOW WEB-DL 2160p", "Sweet Bee", null, 2024),
            ("Аніме-серіал (S1E1-220 of 220) / Anime Series (S1E1-220) (2002-2007) DVDRip", "Аніме-серіал", "Anime Series", 2002),
            ("Long Road (Сезон 1-8) (2010-2017) WEB-DL", "Long Road", null, 2010),
            ("Квіткова вулиця 2 сезон (2024) WEB-DL", "Квіткова вулиця", null, 2024),
            ("Some Movie [GroupX] 1080p", "Some Movie", null, null),
            ("Перша назва / Друга назва / Original Name (2007) BDRip 3xUkr/Eng | Sub Eng", "Перша назва", "Original Name", 2007),
            ("Темні гори / Темні долини (S2) / Dark Hills (S2) (2020) WEB-DL Ukr/Eng", "Темні гори", "Dark Hills", 2020),
        })
        {
            var (clean, orig, y) = TitleCleaner.CleanTitleAndExtractYear(raw);
            check(clean == title && orig == original && y == year, $"parser: '{raw}' → '{clean}' / '{orig}' ({y})");
        }
    }

    // ---- one normaliser (audit S3)
    private static void Normalizer(Action<bool, string> check)
    {
        check(TitleNormalizer.Same("Сімʼя Тестових", "Сім'я Тестових") && TitleNormalizer.Same("Сім’я Тестових", "Сімʼя Тестових"), "normaliser: ʼ, ' and ’ are the same apostrophe");
        check(TitleNormalizer.Normalize("Spider-Hero: New Day") == "spider hero new day", "normaliser: punctuation splits words");
        check(TitleNormalizer.Compact("DAN DA DEN") == TitleNormalizer.Compact("Dandaden"), "normaliser: the compact form ignores spacing");
        check(TitleNormalizer.Normalize("Ｆｕｌｌ Ｗｉｄｔｈ １２") == "full width 12", "normaliser: fullwidth letters and digits fold");
        check(SearchTitles.Match("Сімʼя Тестових (S1) (2020) WEB-DL", new[] { SearchTitles.Tokenize("Сім'я Тестових") }) == TitleMatch.Exact,
            "normaliser: a release with ʼ matches a title with '");
        check(SearchTitles.Match("Dandaden (S1) (2024) WEB-DL 1080p", new[] { SearchTitles.Tokenize("DAN DA DEN") }) == TitleMatch.Exact,
            "normaliser: 'Dandaden' matches 'DAN DA DEN'");
        check(SearchTitles.Match("DAN DA DEN (S1) (2024)", new[] { SearchTitles.Tokenize("Dandaden") }) == TitleMatch.Exact,
            "normaliser: 'DAN DA DEN' matches 'Dandaden'");
        check(SearchTitles.Match("I T Crowd (S1)", new[] { SearchTitles.Tokenize("It") }) == TitleMatch.None, "normaliser: a short title never matches by its compact form");
        check(PlaceholderTitleResolverNormalize("П'ять ночей у Тестовому") == PlaceholderTitleResolverNormalize("Пʼять ночей у тестовому"), "normaliser: the placeholder resolver compares the same way");
    }

    private static string PlaceholderTitleResolverNormalize(string title) =>
        (string)typeof(PlaceholderTitleResolver).GetMethod("Normalize", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { title })!;

    // ---- movie verification (audit S8)
    private static void Verifier(Action<bool, string> check)
    {
        var movie = new DiscoveryMovieDto { TmdbId = 1, Title = "Мережа", OriginalTitle = "The Net Grid", Year = 1999, Titles = new() { "The Net Grid", "Мережа" } };
        foreach (var (title, expected) in new[]
        {
            ("Мережа (1999) / The Net Grid (1999) BDRip 1080p", true),
            ("The Net Grid (1999) (Remastered 2021) 1080p", true),
            ("The Net Grid 1999 2000kbps 1080p", true),
            ("The Net Grid 1999 2021 Collection", false),
            ("The Net Grid Reloaded 1999 1080p", false),
        })
        {
            check(MovieReleaseVerifier.TitleMatches(movie, title, requireYear: true) == expected, "verifier: " + title);
        }

        var apostrophe = new DiscoveryMovieDto { TmdbId = 2, Title = "П'ять ночей у Тестовому", OriginalTitle = "Five Nights at Testers", Year = 2023, Titles = new() { "П'ять ночей у Тестовому" } };
        check(MovieReleaseVerifier.TitleMatches(apostrophe, "Пʼять ночей у Тестовому (2023) WEB-DL", requireYear: true), "verifier: the Ukrainian apostrophe matches");
        var release = new TorrentSearchResult { Title = "Some Show S02E05 1080p", TmdbId = 1, IsFreeleech = true, Seeders = 1 };
        check(MovieReleaseVerifier.CheckResult(movie, release) == "not_single_movie", "verifier: an episode is not a movie");
        release.Title = "Star Saga Episode 1 (1999) 1080p";
        movie.Titles = new() { "Star Saga Episode 1" };
        check(MovieReleaseVerifier.CheckResult(movie, release) != "not_single_movie", "verifier: 'Episode 1' in a movie title is still a movie");
    }

    // ---- anime numbering and search backoff (Naruto: 326 false "missing")
    private static void Coverage(Action<bool, string> check)
    {
        var tmdb = new TmdbSeriesState(1, "Anime", null, 2002, true, 5, 37, new Dictionary<int, int> { [1] = 57, [2] = 43, [3] = 41, [4] = 42, [5] = 37 });
        var pack = Enumerable.Range(1, 220).Select(e => new StrmEngine.SeriesEpisodeFile($"/s/Season 01/A - S01E{e:D3}.strm", 1, e, e, new string('a', 40), false)).ToList();
        check(EpisodeCoverage.LooksAbsolute(pack, tmdb) && EpisodeCoverage.AbsoluteCount(pack) == 220 && EpisodeCoverage.AiredTotal(tmdb) == 220,
            "coverage: 220 episodes in season 1 against 5 TMDb seasons is absolute numbering, and complete");
        var regular = Enumerable.Range(1, 12).Select(e => new StrmEngine.SeriesEpisodeFile($"/s/S - S01E{e:D2}.strm", 1, e, e, new string('a', 40), false)).ToList();
        var tenAndMore = new TmdbSeriesState(2, "S", null, 2020, false, 2, 3, new Dictionary<int, int> { [1] = 10, [2] = 8 });
        check(!EpisodeCoverage.LooksAbsolute(regular, tenAndMore), "coverage: two bonus episodes do not make a season absolute");
        var twoSeasons = regular.Concat(new[] { new StrmEngine.SeriesEpisodeFile("/s/S - S02E01.strm", 2, 1, 1, new string('a', 40), false) }).ToList();
        check(!EpisodeCoverage.LooksAbsolute(twoSeasons, tenAndMore), "coverage: a library with season 2 is not absolute");
        check(EpisodeCoverage.RetryAfter(TimeSpan.FromDays(1)) == TimeSpan.FromHours(6) && EpisodeCoverage.RetryAfter(TimeSpan.FromDays(10)) == TimeSpan.FromDays(1) &&
              EpisodeCoverage.RetryAfter(TimeSpan.FromDays(20)) == TimeSpan.FromDays(3) && EpisodeCoverage.RetryAfter(TimeSpan.FromDays(40)) == TimeSpan.FromDays(7) &&
              EpisodeCoverage.RetryAfter(TimeSpan.FromDays(90)) == TimeSpan.FromDays(14), "coverage: searches for missing episodes thin out 6 h → 1 → 3 → 7 → 14 days");
    }
}
