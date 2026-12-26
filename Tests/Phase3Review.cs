using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Phase 3, review round: the memory of downloaded .torrent files, other folders of a series, separate audio, states.</summary>
public static partial class Phase3Tests
{
    public static async Task RunReviewAsync(Action<bool, string> check)
    {
        GrabMemoryUnit(check);
        await GrabNewEpisodes(check);
        await GrabUpgrade(check);
        await GrabMovie(check);
        await SiblingFolders(check);
        await ExternalAudioTests(check);
        await RunReview2Async(check);
        await RunGrabsAsync(check);
    }

    private static TorrentGrabMemory Memory(SeriesFixture f, Func<DateTime>? clock = null)
        => new(f.AppPaths, NullLogger<TorrentGrabMemory>.Instance) { Clock = clock ?? (() => f.Now) };

    private static UkrUpgradeService.LibraryEntry SeriesEntry(string dir) => new(Guid.NewGuid(), true, "Show", "Show", 2024, dir, null, 4242, 77);

    private static IEnumerable<string> StrmPaths(SeriesFixture f, string? only = null)
        => f.Strm().Where(kv => only == null || kv.Key.Contains(only)).Select(kv => Path.Combine(f.SeriesDir, kv.Key));

    // ---------------------------------------------------------------- the memory itself
    private static void GrabMemoryUnit(Action<bool, string> check)
    {
        using var f = new SeriesFixture();
        var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var memory = Memory(f, () => now);
        var release = new TorrentSearchResult { DownloadUrl = "http://indexer.test/download/x", Size = 5000, Title = "t" };
        var meta = TorrentMetadata.Read(Fixture.Variant())!;
        check(memory.Recall(release) == null, "grabs: nothing is known before a download");
        var named = new TorrentSearchResult { Indexer = "Idx", Title = " Film 2020 ", DownloadUrl = "http://indexer.test/download/x?link=a", Size = 5000 };
        check(TorrentGrabMemory.RawKeyOf(named) == "name:Idx\u001fFilm 2020|5000" && TorrentGrabMemory.RawKeyOf(new TorrentSearchResult { Indexer = "Idx", DownloadUrl = "http://i.test/d", Size = 1 }) == null, "grabs: without an id the key is the indexer, the name and the size; no name, no id: no key");
        check(TorrentGrabMemory.RawKeyOf(new TorrentSearchResult { Indexer = "Other", Title = "Film 2020", Size = 5000 }) != TorrentGrabMemory.RawKeyOf(named) && TorrentGrabMemory.RawKeyOf(new TorrentSearchResult { Indexer = "Idx", Title = "Film 2020", Size = 5001 }) != TorrentGrabMemory.RawKeyOf(named) && TorrentGrabMemory.RawKeyOf(new TorrentSearchResult { Indexer = "Idx", Title = "Film 2020", DownloadUrl = "http://other/link", Size = 5000 }) == TorrentGrabMemory.RawKeyOf(named), "grabs: another indexer or size is another release; the link does not matter");
        var withId = new TorrentSearchResult { Id = " guid-1 ", Indexer = "Idx", DownloadUrl = "http://indexer.test/download/x?link=aaa", Size = 5000 };
        check(TorrentGrabMemory.RawKeyOf(withId) == "id:Idx\u001fguid-1|5000", "grabs: with a stable id the key is the indexer, the id and the size");
        check(TorrentGrabMemory.RawKeyOf(new TorrentSearchResult { Id = "guid-1", Indexer = "Other", Size = 5000 }) != TorrentGrabMemory.RawKeyOf(withId), "grabs: the same id of another indexer is another release");
        check(TorrentGrabMemory.RawKeyOf(new TorrentSearchResult { Id = "g", Indexer = "Idx", IdIsGenerated = true, Title = "T", DownloadUrl = "http://i.test/d", Size = 7 }) == "name:Idx\u001fT|7", "grabs: a made-up id stands aside for the name");
        check(TorrentGrabMemory.RawKeyOf(new TorrentSearchResult { Id = "g", Indexer = "Idx", IdIsGenerated = true, DownloadUrl = "http://i.test/d", Size = 7 }) == null, "grabs: a made-up id and no name: no key");
        var hashed = TorrentGrabMemory.KeyOf(named);
        check(hashed != null && hashed.Length == 64 && hashed.All(c => char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c)) && hashed == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(TorrentGrabMemory.RawKeyOf(named)!))).ToLowerInvariant(), "grabs: the key is the lowercase SHA-256 hex of the raw key");
        check(TorrentGrabMemory.KeyOf(new TorrentSearchResult { Indexer = "Idx", DownloadUrl = "http://i.test/d", Size = 1 }) == null && TorrentGrabMemory.KeyOf(new TorrentSearchResult { Indexer = "Idx", Title = " Film 2020", Size = 5000, DownloadUrl = "x" }) == hashed, "grabs: no raw key, no key; the same raw key gives the same key");
        var idA = new TorrentSearchResult { Id = "guid-1", Indexer = "Idx", DownloadUrl = "http://indexer.test/download/x?link=aaa", Size = 5000 };
        var idB = new TorrentSearchResult { Id = "guid-1", Indexer = "Idx", DownloadUrl = "http://indexer.test/download/x?link=bbb", Size = 5000 };
        memory.Remember(idA, TorrentMetadata.Read(Fixture.Variant())!, "ambiguous_files");
        check(memory.Recall(idB)?.Rejection == "ambiguous_files", "grabs: another link for the same id is the same release");
        check(memory.Recall(new TorrentSearchResult { Id = "guid-1", Indexer = "Idx", DownloadUrl = idA.DownloadUrl, Size = 5001 }) == null, "grabs: the same id with another size is another release");
        TorrentSearchResult.IsProxiedLink("http://prowlarr:9696/12/download?link=abc&file=x");

        memory.Remember(release, meta, "too_large", mainBytes: 123);
        var known = memory.Recall(release)!;
        check(known.Rejection == null && known.MainBytes == 123 && known.Hash == TorrentHash.Normalize(meta.Hash), "grabs: a settings-dependent refusal is not kept, only the facts");
        memory.Remember(release, meta, "ambiguous_files", mainBytes: 123);
        known = memory.Recall(release)!;
        check(known.Rejection == "ambiguous_files" && known.RejectionFor("imdb:tt1") == "ambiguous_files" && known.RejectionFor(null) == "ambiguous_files", "grabs: a lasting refusal holds for every title");
        check(memory.Recall(new TorrentSearchResult { DownloadUrl = release.DownloadUrl, Size = 5001 }) == null, "grabs: the same link with another size is another release");

        var again = Memory(f, () => now);
        check(again.Recall(release)?.Rejection == "ambiguous_files" && File.Exists(Path.Combine(f.AppPaths.DataPath, "torr2jelly-grabs.json")), "grabs: the memory is written to disk and read by another instance");
        now = now.AddDays(29);
        check(Memory(f, () => now).Recall(release) != null, "grabs: a record lives for 30 days");
        now = now.AddDays(2);
        check(memory.Recall(release) == null && Memory(f, () => now).Recall(release) == null, "grabs: and is gone after that");

        now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        memory.Remember(release, meta, "file_title_mismatch", subject: TorrentGrabMemory.SubjectOf("tt0700603", 603));
        known = memory.Recall(release)!;
        check(known.RejectionFor("imdb:tt0700603") == "file_title_mismatch" && known.RejectionFor("IMDB:TT0700603") == "file_title_mismatch", "grabs: a title refusal holds for the same title (case aside)");
        check(known.RejectionFor("imdb:tt0000001") == null && known.RejectionFor(null) == null && known.RejectionFor("tmdb:603") == null, "grabs: a title refusal is ignored for any other title");
        check(TorrentGrabMemory.SubjectOf(" TT1 ", 5) == "imdb:tt1" && TorrentGrabMemory.SubjectOf(null, 7) == "tmdb:7" && TorrentGrabMemory.SubjectOf(" ", 0) == null, "grabs: the subject is the imdb id, else the tmdb id");

        var episodes = TorrentMetadata.Read(MultiFile("Show", ("Show.S02E01.mkv", 1000), ("Show.S02E02.mkv", 3000)))!;
        var pack = new TorrentSearchResult { DownloadUrl = "http://indexer.test/download/pack", Size = 9, Title = "pack" };
        memory.Remember(pack, episodes, null, episodes: true);
        var rec = memory.Recall(pack)!;
        check(rec.HasEpisodes && rec.EpisodeSet().SetEquals(new[] { (2, 1), (2, 2) }) && rec.EpisodeBytes(new[] { (2, 1), (2, 2) }) == 2000 && rec.EpisodeBytes(new[] { (2, 9) }) == null, "grabs: the episodes inside and their sizes are remembered");
        check(!memory.Recall(release)!.HasEpisodes, "grabs: a movie record has no episodes");

        var external = TorrentMetadata.Read(MultiFile("P", ("Film.mkv", 1000), ("Film.UKR.mka", 50)))!;
        var ext = new TorrentSearchResult { DownloadUrl = "http://indexer.test/download/ext", Size = 9, Title = "ext" };
        memory.Remember(ext, external, null, 1000);
        check(memory.Recall(ext)!.ExternalUkrainianFile!.EndsWith("Film.UKR.mka"), "grabs: a separate Ukrainian audio file is remembered");

        TorrentMetadata Files(params string[] paths) => TorrentMetadata.Read(MultiFile("P", paths.Select(p => (p, 10)).ToArray()))!;
        check(ExternalAudio.UkrainianTrackFile(Files("A.mkv", "A.eng.mka")) == null && ExternalAudio.UkrainianTrackFile(Files("A.mkv", "Dua.mka")) == null, "external audio: another language, or 'ua' inside a word, is not Ukrainian");
        check(ExternalAudio.UkrainianTrackFile(Files("A.mkv", "Audio/Українська.ac3"))!.EndsWith("Українська.ac3") && ExternalAudio.UkrainianTrackFile(Files("A.mkv", "A.UA.dts")) != null, "external audio: Ukrainian words in the path of an audio file");
        check(ExternalAudio.UkrainianTrackFile(Files("A.UKR.mkv", "A.srt")) == null, "external audio: a video file or subtitles named UKR are no separate audio");
    }

    // ---------------------------------------------------------------- new episodes
    private static async Task GrabNewEpisodes(Action<bool, string> check)
    {
        const string Claims = "Show S02E01-03 720p UKR";

        // a refusal by the files is not downloaded again
        using (var f = new SeriesFixture())
        {
            var svc = f.NewService(grabs: Memory(f));
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", Claims, 2, 1, 2); // the name claims E03, the files hold E01-02
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 1 && svc.Status().Single().Candidates.Single(c => c.Title == Claims).Rejection == "no_wanted_episodes", "grabs/episodes: the first run downloads the .torrent and finds nothing wanted");
            await svc.RunAsync(true, null, default);
            var c = svc.Status().Single().Candidates.Single(c => c.Title == Claims);
            check(f.Downloads == 1 && c.Rejection == "no_wanted_episodes" && c.RejectionDetail == "перевірено раніше", "grabs/episodes: the next run does not download it again and says it was checked before");

            f.Offers.Clear();
            f.Offer("B", Claims, 2, 1, 2, size: 2000); // the tracker updated the release: another size
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 2, "grabs/episodes: the same link with another size is downloaded again");
        }

        // already held, by the hash from memory
        using (var f = new SeriesFixture())
        {
            var svc = f.NewService(grabs: Memory(f));
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            var hash = f.Offer("C", Claims, 2, 1, 2, withHash: false);
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 1, "grabs/episodes: a release without an info-hash is downloaded once");
            f.Server[hash] = ("Show manual", new());
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 1 && svc.Status().Single().Candidates.Single(c => c.Title == Claims).Rejection == "already_held", "grabs/episodes: a torrent that TorrServer holds now is already_held from memory, no download");
        }

        // the profile is judged again on the remembered sizes
        using (var f = new SeriesFixture())
        {
            f.EpisodeLength = 700L * 1024 * 1024;
            f.Config.QualityMaxEpisodeSizeMb = 500;
            var svc = f.NewService(grabs: Memory(f));
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", Claims, 2, 1, 3);
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 1 && svc.Status().Single().Candidates.Single().Rejection == "too_large", "grabs/episodes: too large by the files after one download");
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 1 && svc.Status().Single().Candidates.Single().Rejection == "too_large", "grabs/episodes: too large again from memory, no download");
            f.Config.QualityMaxEpisodeSizeMb = 1000;
            await svc.RunAsync(true, null, default);
            var state = svc.Status().Single();
            check(f.Downloads == 2 && state.Candidates.Single().Picked, "grabs/episodes: a raised limit re-judges the remembered size: taken, with one more download");
        }

        // a newly missing episode makes the remembered release worth a download
        using (var f = new SeriesFixture())
        {
            var svc = f.NewService(grabs: Memory(f));
            await f.Have("A", "Show S02E01-02 1080p UKR", 2, 1, 2);
            f.Air(2, 3);
            f.Offer("B", "Show S02E05-06 720p UKR", 2, 5, 6);
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 1 && svc.Status().Single().Candidates.Single().Rejection == "no_wanted_episodes", "grabs/episodes: a release with only later episodes is not wanted yet");
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 1, "grabs/episodes: and is not downloaded again while nothing it holds is wanted");
            f.Air(2, 5);
            await svc.RunAsync(true, null, default);
            check(f.Downloads == 2 && svc.Status().Single().Candidates.Any(c => c.Picked), "grabs/episodes: once an episode it holds is wanted, the remembered release is downloaded and taken");
        }
    }

    // ---------------------------------------------------------------- the Ukrainian-audio switch
    private static async Task GrabUpgrade(Action<bool, string> check)
    {
        const string Claims = "Show S02E01-02 1080p UKR";
        UkrUpgradeService Stage(SeriesFixture f, TorrentGrabMemory grabs)
        {
            var svc = f.NewUpgrade(grabs: grabs);
            svc.ListLibrary = () => new[] { SeriesEntry(f.SeriesDir) };
            svc.NoteAddedWithoutUkrainian(StrmPaths(f), "Show S02E01-02 1080p");
            return svc;
        }

        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            var svc = Stage(f, Memory(f));
            f.Offer("N", Claims, 2, 5, 6); // claims the season's first episodes, holds later ones
            await svc.RunAsync(true, default);
            check(f.Downloads == 1 && svc.Status().Single().Candidates.Single().Rejection == "no_wanted_episodes", "grabs/upgrade: a Ukrainian-named release without the wanted episodes is refused after one download");
            await svc.RunAsync(true, default);
            var c = svc.Status().Single().Candidates.Single();
            check(f.Downloads == 1 && c.Rejection == "no_wanted_episodes" && c.RejectionDetail == "перевірено раніше", "grabs/upgrade: the next run does not download it again");
            f.Offers.Clear();
            f.Offer("N", Claims, 2, 5, 6, size: 4242);
            await svc.RunAsync(true, default);
            check(f.Downloads == 2, "grabs/upgrade: another size is another download");
        }

        // at most MaxGrabsPerRun downloads a run
        using (var f = new SeriesFixture())
        {
            await f.Have("A", "Show S02E01-02 1080p", 2, 1, 2);
            var svc = Stage(f, Memory(f));
            svc.MaxGrabsPerRun = 2;
            foreach (var seed in new[] { "N1", "N2", "N3" }) f.Offer(seed, Claims, 2, 5, 6);
            await svc.RunAsync(true, default);
            var entry = svc.Status().Single();
            check(f.Downloads == 2 && entry.State == "waiting" && entry.Message!.Contains("вичерпано ліміт завантажень") && entry.NextCheckUtc == f.Now.AddHours(1), "grabs/upgrade: after MaxGrabsPerRun downloads the run stops, says so and retries in an hour");
            check(new UkrUpgradeService(f.Engine, null!, f.Client, null!, f, null!, f.AppPaths, NullLogger<UkrUpgradeService>.Instance).MaxGrabsPerRun == 10, "grabs/upgrade: the default limit is 10 a run");
            await svc.RunAsync(true, default);
            check(f.Downloads == 3 && !svc.Status().Single().Message!.Contains("вичерпано"), "grabs/upgrade: the next run downloads only what it has not seen");
        }
    }

    // ---------------------------------------------------------------- a movie add
    private static async Task GrabMovie(Action<bool, string> check)
    {
        var two = MultiFile("Pack", ("The.Quiver.1999.mkv", 900000000), ("The.Quiver.1999.Extended.mkv", 900000000));
        using (var f = new Fixture())
        {
            using var scratch = new TempDir();
            var grabs = new TorrentGrabMemory(f.Paths, NullLogger<TorrentGrabMemory>.Instance);
            var svc = f.NewService(grabs: grabs);
            f.UseTorrent(two);
            var first = await svc.AddAsync(603, default);
            check(f.Downloads == 1 && first.Rejections.Contains("ambiguous_files"), "grabs/movie: two movie files are refused after one download");
            var second = await svc.AddAsync(603, default);
            var c = second.Candidates.Single(x => x.Rejection == "ambiguous_files");
            check(f.Downloads == 1 && c.RejectionDetail == "перевірено раніше" && second.Rejections.Contains("ambiguous_files"), "grabs/movie: the second add does not download it again");
        }

        TorrentSearchResult Same(Fixture fx, long size = 900000000) => new() { Id = fx.Metadata.Hash, Indexer = "Test", DownloadUrl = "http://indexer.test/download/fixture", Size = size };

        // a title refusal holds only for its own movie
        using (var f = new Fixture())
        {
            var grabs = new TorrentGrabMemory(f.Paths, NullLogger<TorrentGrabMemory>.Instance);
            grabs.Remember(Same(f), f.Metadata, "file_title_mismatch", 900000000, subject: TorrentGrabMemory.SubjectOf("tt0000001", 1));
            var result = await f.NewService(grabs: grabs).AddAsync(603, default);
            check(f.Downloads == 1 && result.Status == "stream", "grabs/movie: a file_title_mismatch remembered for another movie is ignored; the release is downloaded and taken");
        }

        using (var f = new Fixture())
        {
            var grabs = new TorrentGrabMemory(f.Paths, NullLogger<TorrentGrabMemory>.Instance);
            grabs.Remember(Same(f), f.Metadata, "file_title_mismatch", 900000000, subject: TorrentGrabMemory.SubjectOf("tt0700603", 603));
            var result = await f.NewService(grabs: grabs).AddAsync(603, default);
            check(f.Downloads == 0 && result.Status == "placeholder" && result.Candidates.Any(c => c.Rejection == "file_title_mismatch" && c.RejectionDetail == "перевірено раніше"), "grabs/movie: the same refusal remembered for this movie holds without a download");
        }

        using (var f = new Fixture())
        {
            var grabs = new TorrentGrabMemory(f.Paths, NullLogger<TorrentGrabMemory>.Instance);
            grabs.Remember(Same(f), f.Metadata, "ambiguous_files", 900000000, subject: TorrentGrabMemory.SubjectOf("tt0000001", 1));
            var result = await f.NewService(grabs: grabs).AddAsync(603, default);
            check(f.Downloads == 0 && result.Rejections.Contains("ambiguous_files"), "grabs/movie: the other lasting refusals hold whatever the movie");
        }

        using (var f = new Fixture())
        {
            var grabs = new TorrentGrabMemory(f.Paths, NullLogger<TorrentGrabMemory>.Instance);
            grabs.Remember(Same(f), f.Metadata, null, 900000000);
            f.Present = true; // TorrServer holds it already
            var result = await f.NewService(grabs: grabs).AddAsync(603, default);
            check(f.Downloads == 0 && result.Rejections.Contains("torrent_already_present"), "grabs/movie: a remembered hash that TorrServer holds is torrent_already_present, no download");
        }

        using (var f = new Fixture())
        {
            var grabs = new TorrentGrabMemory(f.Paths, NullLogger<TorrentGrabMemory>.Instance);
            grabs.Remember(Same(f), f.Metadata, null, 900000000);
            Plugin.Instance!.Configuration.QualityMaxMovieSizeMb = 100;
            var result = await f.NewService(grabs: grabs).AddAsync(603, default);
            Plugin.Instance.Configuration.QualityMaxMovieSizeMb = 0;
            check(f.Downloads == 0 && result.Rejections.Contains("too_large"), "grabs/movie: the remembered file size is judged by the current profile, no download");
        }
    }

}
