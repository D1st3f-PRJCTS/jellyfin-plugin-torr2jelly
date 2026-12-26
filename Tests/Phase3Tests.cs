using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Phase 3: release labels, quality profile, pick diagnostics, audio evidence, upgrade, notifications, prewarm, settings.</summary>
public static partial class Phase3Tests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        LabelsAndProfile(check);
        PickRecorderTests(check);
        await DropScopeAndMovie(check);
        await SeriesDiagnostics(check);
        AudioEvidenceTests(check);
        await UpgradeTests(check);
        await NotificationTests(check);
        await PrewarmTests(check);
        FeatureSettingsTests(check);
        await RunExtraAsync(check);
        await RunReviewAsync(check);
    }

    private static TorrentSearchResult Rel(string title, long size = 0, int seeders = 5, string url = "")
        => new() { Title = title, Size = size, Seeders = seeders, DownloadUrl = url, IsFreeleech = true };

    private static ReleaseLabelsDto L(string title, long size = 0) => ReleaseLabels.Parse(title, size);

    // ---------------------------------------------------------------- 1, 2
    private static void LabelsAndProfile(Action<bool, string> check)
    {
        var ukr = L("Synthetic Movie (2020) BDRemux 1080p 2xUkr/Eng | Sub Ukr/Eng");
        check(ukr.Ukrainian && ukr.UkrainianSubtitles, "labels: UKR audio and UKR subtitles both present");
        var sub = L("The Quiver 1999 1080p Eng Sub Ukr");
        check(!sub.Ukrainian && sub.UkrainianSubtitles, "labels: only 'Sub Ukr' is subtitles, not audio");
        var none = L("The Quiver 1999 1080p Eng");
        check(!none.Ukrainian && !none.UkrainianSubtitles, "labels: no Ukrainian at all");
        check(!ReleaseLabels.Parse((string?)null).Ukrainian && ReleaseLabels.Parse("").Resolution == null, "labels: empty title gives empty labels");

        foreach (var (title, res) in new[] { ("Movie 2160p", "2160p"), ("Movie 4K UHD", "2160p"), ("Movie UHD", "2160p"), ("Movie 1080p", "1080p"),
                     ("Movie 1920x1080", "1080p"), ("Movie 720p", "720p"), ("Movie 1080i", "1080p"), ("Movie 2160p (+1080p)", "2160p"), ("Movie DVDRip", null!) })
        {
            check(L(title).Resolution == res, $"labels: resolution of '{title}' is {res ?? "unknown"}");
        }

        check(L("Movie 1080p HDRip").Hdr.Count == 0 && L("Movie 1080p HDRip").Source == "HDRip", "labels: HDRip is not HDR");
        check(L("Movie 2160p HDR").Hdr.SequenceEqual(new[] { "HDR" }), "labels: plain HDR");
        check(L("Movie 2160p DV").Hdr.SequenceEqual(new[] { "DV" }), "labels: DV");
        check(L("Movie 2160p DoVi HDR10").Hdr.SequenceEqual(new[] { "DV", "HDR10" }), "labels: DoVi + HDR10");
        check(L("Movie 2160p Dolby Vision").Hdr.Contains("DV"), "labels: 'Dolby Vision' is DV");
        check(L("Movie 2160p HDR10+").Hdr.SequenceEqual(new[] { "HDR10+" }), "labels: HDR10+ is not also HDR10 or HDR");
        check(L("Movie 2160p HLG").Hdr.SequenceEqual(new[] { "HLG" }), "labels: HLG");
        check(L("Movie 1080p DVDRip").Hdr.Count == 0 && L("Movie 1080p DVDRip").Source == "DVDRip", "labels: DVDRip is not DV");

        foreach (var (title, source) in new[] { ("M 1080p Remux", "Remux"), ("M 1080p BDRemux", "Remux"), ("M 1080p WEB-DL", "WEB-DL"), ("M 1080p WEBRip", "WEBRip"),
                     ("M 1080p BDRip", "BDRip"), ("M 1080p BluRay", "BluRay"), ("M 1080p CAM", "CAM"), ("M 1080p HDTV", "HDTV"), ("M 1080p", null!) })
        {
            check(L(title).Source == source, $"labels: source of '{title}' is {source ?? "unknown"}");
        }

        foreach (var (title, codec) in new[] { ("M HEVC", "HEVC"), ("M x265", "HEVC"), ("M H.265", "HEVC"), ("M AVC", "AVC"), ("M x264", "AVC"), ("M AV1", "AV1"), ("M 1080p", null!) })
        {
            check(L(title).Codec == codec, $"labels: codec of '{title}' is {codec ?? "unknown"}");
        }

        check(L("Show S02E01-07 1080p").EpisodeCount == 7, "labels: S02E01-07 is 7 episodes");
        check(L("Show S02E05 1080p").EpisodeCount == 1, "labels: S02E05 is 1 episode");
        check(L("Вигаданий серіал (Сезон 2, серії 1-5 з 8) WEB-DL 1080p").EpisodeCount == 5, "labels: 'серії 1-5 з 8' is 5 episodes");
        check(L("Show S01-S03 BDRip").EpisodeCount == null, "labels: a multi-season pack has no episode count");
        check(L("Show 1080p").EpisodeCount == null, "labels: no episode info, no count");
        var pack = L("Show S02E01-04 1080p", 4000);
        check(pack.EpisodeCount == 4 && pack.SizePerEpisode == 1000, "labels: SizePerEpisode = size / count");
        check(L("Show S02E01-04 1080p", 0).SizePerEpisode == null, "labels: no size, no per-episode size");

        check(ReleaseLabels.Summary(L("M 2160p HDR10 WEB-DL UKR"), "uk") == "UKR · 2160p · HDR10 · WEB-DL", "labels: Summary");
        check(ReleaseLabels.Summary(sub, "en").StartsWith("ENG · ") && ReleaseLabels.Summary(sub, "uk").StartsWith("суб. UKR"), "labels: Summary of subtitles-only");
        check(ReleaseLabels.Summary(null, "uk") == "" && ReleaseLabels.Summary(none, "en") == "ENG · 1080p" && ReleaseLabels.Summary(none, "") == "1080p" && ReleaseLabels.Summary(L("The Quiver 1999 1080p"), "uk") == "1080p", "labels: Summary of null / bare");

        // ---- QualityProfile
        QualityProfile P(Action<PluginConfiguration> set) { var c = new PluginConfiguration(); set(c); return QualityProfile.FromConfig(c); }
        var req = P(c => { c.PreferredAudioLanguage = "uk"; c.PreferredAudioMode = "required"; });
        var v = req.Evaluate(Rel("The Quiver 1999 1080p"), false);
        check(!v.Accepted && v.Rejection == "no_preferred_audio" && v.Detail == null, "profile: required rejects a release without UKR");
        v = req.Evaluate(Rel("The Quiver 1999 1080p Eng Sub Ukr"), false);
        check(v.Rejection == "no_preferred_audio" && v.Detail != null, "profile: required with only UKR subtitles says so");
        check(req.Evaluate(Rel("The Quiver 1999 1080p UKR"), false).Accepted, "profile: required accepts UKR");
        check(P(c => c.PreferredAudioLanguage = "uk").Evaluate(Rel("The Quiver 1080p"), false).Accepted && P(c => c.PreferredAudioLanguage = "uk").Evaluate(Rel("The Quiver 1080p"), false, forceLanguage: true).Rejection == "no_preferred_audio", "profile: forceLanguage demands the language whatever the mode says");
        check(P(c => { }).Evaluate(Rel("The Quiver 1080p"), false, forceLanguage: true).Accepted, "profile: with no language set, forceLanguage demands nothing");
        check(QualityProfile.FromConfig(null).AudioMode == "preferred" && QualityProfile.FromConfig(null).AudioLanguage == "", "profile: null config is the defaults");

        var cap = P(c => c.QualityMaxResolution = 1080);
        check(cap.Evaluate(Rel("M 2160p UKR"), false).Rejection == "resolution_too_high", "profile: 1080 cap rejects 2160p");
        check(cap.Evaluate(Rel("M 1080p UKR"), false).Accepted, "profile: 1080 cap accepts 1080p");
        check(cap.Evaluate(Rel("M UKR"), false).Accepted, "profile: a release with no resolution passes the cap");

        var dv = P(c => c.QualityRejectDolbyVisionWithoutHdr = true);
        check(dv.Evaluate(Rel("M 2160p DV"), false).Rejection == "dv_without_hdr", "profile: DV alone rejected");
        check(dv.Evaluate(Rel("M 2160p DV HDR10"), false).Accepted, "profile: DV + HDR10 accepted");
        check(P(c => { }).Evaluate(Rel("M 2160p DV"), false).Accepted, "profile: DV alone accepted when the switch is off");

        const long Mb = 1024L * 1024;
        var sizes = P(c => { c.QualityMaxMovieSizeMb = 1000; c.QualityMinMovieSizeMb = 100; c.QualityMaxEpisodeSizeMb = 500; });
        check(sizes.Evaluate(Rel("M 1080p", 2000 * Mb), false).Rejection == "too_large", "profile: movie over max is too_large");
        check(sizes.Evaluate(Rel("M 1080p", 50 * Mb), false).Rejection == "too_small", "profile: movie under min is too_small");
        check(sizes.Evaluate(Rel("M 1080p", 500 * Mb), false).Accepted, "profile: movie in range accepted");
        check(sizes.Evaluate(Rel("M 1080p"), false).Accepted, "profile: unknown movie size is not judged by name");
        check(sizes.Evaluate(Rel("Show S01E01-04 1080p", 4000 * Mb), true).Rejection == "too_large", "profile: episode max applied to SizePerEpisode (1000 MB > 500)");
        check(sizes.Evaluate(Rel("Show S01E01-04 1080p", 1000 * Mb), true).Accepted, "profile: episode of 250 MB accepted");
        check(sizes.Evaluate(Rel("Show S01E01-04 1080p", 40 * Mb), true).Accepted, "profile: min movie size never applies to episodes");
        check(sizes.CheckSize(2000 * Mb, false)?.Rejection == "too_large" && sizes.CheckSize(300 * Mb, false) == null && sizes.CheckSize(null, false) == null, "profile: CheckSize");
        check(sizes.CheckSize(600 * Mb, true)?.Rejection == "too_large" && sizes.CheckSize(10 * Mb, true) == null, "profile: CheckSize for episodes");

        double Sc(QualityProfile p, string title, int seeders = 5) { var r = Rel(title, 0, seeders); return p.Score(r, ReleaseLabels.Parse(r)); }
        var preferred = P(c => { c.PreferredAudioLanguage = "uk"; c.PreferredAudioMode = "preferred"; });
        check(Sc(preferred, "M 1080p UKR") > Sc(preferred, "M 2160p Remux", 100) + 50, "score: preferred UKR beats a better non-UKR release");
        var any = P(c => { c.PreferredAudioLanguage = ""; c.PreferredAudioMode = "preferred"; });
        check(Sc(any, "M 1080p UKR") == Sc(any, "M 1080p"), "score: 'any' gives UKR no bonus");
        check(Sc(P(c => c.QualityHdrPreference = "prefer"), "M 2160p HDR10") > Sc(P(c => c.QualityHdrPreference = "prefer"), "M 2160p"), "score: HDR preferred ranks HDR first");
        check(Sc(P(c => c.QualityHdrPreference = "avoid"), "M 2160p HDR10") < Sc(P(c => c.QualityHdrPreference = "avoid"), "M 2160p"), "score: HDR avoided ranks SDR first");
        check(Sc(preferred, "M 1080p CAM UKR") < Sc(preferred, "M 1080p WEB-DL UKR") - 40, "score: CAM is penalised");
        check(Sc(preferred, "M 2160p") > Sc(preferred, "M 1080p") && Sc(preferred, "M 1080p", 50) > Sc(preferred, "M 1080p", 1), "score: resolution and seeders raise it");
    }

    // ---------------------------------------------------------------- 3
    private static void PickRecorderTests(Action<bool, string> check)
    {
        var a = Rel("A", 1, 1, "http://x/a");
        var rec = new PickRecorder();
        rec.Accept(a, 50);
        rec.Reject(a, "too_large", "big");
        var e = rec.Find(a)!;
        check(e.Rejection == "too_large" && e.RejectionDetail == "big" && rec.Count == 1, "recorder: a later Reject overrides Accept");
        rec.Accept(a, 70);
        check(rec.Find(a)!.Rejection == null && rec.Find(a)!.Score == 70, "recorder: a later Accept clears the rejection");
        rec.Pick(a);
        rec.Reject(a, "write_failed");
        rec.Accept(a, 1);
        check(rec.Find(a)!.Picked && rec.Find(a)!.Rejection == null && rec.Find(a)!.Score == 70, "recorder: a pick is final");

        var r = new PickRecorder();
        var rejectedFar = Rel("far", 0, 9, "u:far"); r.Reject(rejectedFar, "title_mismatch");
        var rejectedNear = Rel("near", 0, 1, "u:near"); r.Reject(rejectedNear, "no_preferred_audio");
        var rejectedFiles = Rel("files", 0, 1, "u:files"); r.Reject(rejectedFiles, "hash_mismatch");
        var okLow = Rel("okLow", 0, 1, "u:okLow"); r.Accept(okLow, 10);
        var okHigh = Rel("okHigh", 0, 1, "u:okHigh"); r.Accept(okHigh, 90);
        var picked = Rel("picked", 0, 1, "u:picked"); r.Accept(picked, 5); r.Pick(picked);
        var (list, counts) = r.Build();
        check(list.Select(c => c.Title).SequenceEqual(new[] { "picked", "okHigh", "okLow", "files", "near", "far" }), "recorder: picked, then accepted by score, then refused by closeness");
        check(counts.Count == 3 && counts["title_mismatch"] == 1, "recorder: rejection counts");

        var many = new PickRecorder();
        for (var i = 0; i < 30; i++) many.Reject(Rel("r" + i, 0, 1, "u:" + i), i < 25 ? "title_mismatch" : "no_preferred_audio");
        var (shown, manyCounts) = many.Build();
        check(shown.Count == PickRecorder.MaxKept && PickRecorder.MaxKept == 20, "recorder: at most 20 are shown");
        check(manyCounts["title_mismatch"] == 25 && manyCounts["no_preferred_audio"] == 5, "recorder: counts include every release, not only the shown");
        check(shown.Take(5).All(c => c.Rejection == "no_preferred_audio"), "recorder: closest refusals are the ones kept");

        var dedup = new PickRecorder();
        dedup.Accept(Rel("same", 0, 2, "http://x/1"), 1);
        var copy = Rel("same", 0, 9, "http://x/1"); copy.IsFreeleech = false;
        dedup.Accept(copy, 2);
        check(dedup.Count == 1 && dedup.Build().Candidates[0].Seeders == 9, "recorder: dedup by DownloadUrl keeps the best seeders");
        dedup.Accept(Rel("other", 0, 1, "http://x/2"), 1);
        check(dedup.Count == 2, "recorder: another link is another release");
    }

    // ---------------------------------------------------------------- 4, 5
    private static async Task DropScopeAndMovie(Action<bool, string> check)
    {
        SearchDropScope.NoteNotFreeleech(new[] { Rel("outside") }); // nothing open: must not throw or leak
        using (var outer = SearchDropScope.Begin())
        {
            SearchDropScope.NoteNotFreeleech(new[] { Rel("o1") });
            using (var inner = SearchDropScope.Begin())
            {
                SearchDropScope.NoteNotFreeleech(new[] { Rel("i1") });
                check(inner.NotFreeleech.Select(r => r.Title).SequenceEqual(new[] { "i1" }), "drop scope: the inner scope keeps its own");
                check(inner.NotFreeleech[0].Labels != null, "drop scope: kept releases are labelled");
            }

            SearchDropScope.NoteNotFreeleech(new[] { Rel("o2") });
            check(outer.NotFreeleech.Select(r => r.Title).SequenceEqual(new[] { "o1", "o2" }), "drop scope: after the inner one closes the outer takes over again");
        }

        using (var after = SearchDropScope.Begin()) check(after.NotFreeleech.Count == 0, "drop scope: nothing kept from outside any scope");

        using (var f = new Fixture())
        {
            var config = Plugin.Instance!.Configuration;
            config.FreeleechOnly = true; f.ExtraNonFreeleech = true;
            var ids = new MediaSearchIds(false, "tt0700603", 603);
            using (var scope = SearchDropScope.Begin())
            {
                var found = await f.Search.SearchForItemAsync(ids, new[] { "The Quiver" }, 1999);
                check(found.All(r => r.IsFreeleech) && scope.NotFreeleech.Any(r => r.Title == "The Quiver 1999 1080p UKR" && !r.IsFreeleech), "drop scope: FreeleechOnly puts the dropped release into NotFreeleech");
            }

            var plain = await f.Search.SearchForItemAsync(ids, new[] { "The Quiver" }, 1999);
            check(plain.All(r => r.IsFreeleech), "drop scope: searching outside a scope still filters");
        }

        // ---- MovieDiscoveryService.AddAsync diagnostics
        var cfgOf = () => Plugin.Instance!.Configuration;
        using (var f = new Fixture())
        {
            var cfg = cfgOf();
            var result = await f.Service.AddAsync(603, default);
            var picked = result.Candidates.SingleOrDefault(c => c.Picked);
            check(result.Status == "stream" && picked != null && picked.Title == "The Quiver 1999 2160p Remux UKR" && picked.Labels?.Resolution == "2160p", "movie: the taken release is Picked with labels");
            check(result.Candidates.Count == 1 && result.RejectionCounts.Count == 0, "movie: candidates filled, no rejections");
        }

        using (var f = new Fixture())
        {
            var cfg = cfgOf();
            cfg.PreferredAudioLanguage = "uk"; cfg.PreferredAudioMode = "required";
            try
            {
                f.ReleaseTitle = "The Quiver 1999 2160p Remux";
                var result = await f.Service.AddAsync(603, default);
                check(result.Status == "placeholder" && result.Rejections.Contains("no_preferred_audio") && f.Uploads == 0, "movie: required UKR refuses a release without it");
                check(result.RejectionCounts.GetValueOrDefault("no_preferred_audio") >= 1 && result.Candidates.Any(c => c.Rejection == "no_preferred_audio" && !c.Picked), "movie: no_ukrainian is in candidates and counts");

                var tmdb = new TmdbClient(NullLogger<TmdbClient>.Instance, f);
                var paths = (MediaBrowser.Common.Configuration.IApplicationPaths)typeof(StrmEngine).GetField("_appPaths", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
                var service = new PlaceholderMoviesService(tmdb, f.Engine, f.Service, paths, NullLogger<PlaceholderMoviesService>.Instance) { SearchDelay = TimeSpan.Zero };
                f.FindReturnsQuiver = true;
                await service.RunAsync(false, default);
                var state = service.Status().Single();
                check(state.State == "waiting" && state.Message!.Contains("без озвучки бажаною мовою"), "movie: the placeholder service says the release lacks Ukrainian audio");
            }
            finally { cfg.PreferredAudioLanguage = ""; cfg.PreferredAudioMode = "preferred"; }
        }

        using (var f = new Fixture())
        {
            var cfg = cfgOf();
            cfg.FreeleechOnly = true; f.ExtraNonFreeleech = true;
            var result = await f.Service.AddAsync(603, default);
            var other = result.Candidates.SingleOrDefault(c => c.Title == "The Quiver 1999 1080p UKR");
            check(result.Status == "stream" && other is { Rejection: "not_freeleech", Picked: false } && result.Rejections.Contains("not_freeleech"), "movie: a non-freeleech release of the same movie is a not_freeleech candidate");
        }

        using (var f = new Fixture())
        {
            var cfg = cfgOf();
            cfg.QualityMaxMovieSizeMb = 100;
            try
            {
                f.ReleaseSize = 0; // the name and the indexer say nothing: the torrent's file (900 MB) decides
                var result = await f.Service.AddAsync(603, default);
                check(result.Status == "placeholder" && result.Rejections.Contains("too_large") && result.Candidates.Any(c => c.Rejection == "too_large"), "movie: size limit is applied to the file read from the .torrent");
                check(result.Candidates.First(c => c.Rejection == "too_large").RejectionDetail!.Contains("GB"), "movie: too_large carries a size detail");
            }
            finally { cfg.QualityMaxMovieSizeMb = 0; }
        }

        using (var f = new Fixture())
        {
            var cfg = cfgOf();
            cfg.QualityMaxResolution = 1080;
            try
            {
                var result = await f.Service.AddAsync(603, default);
                check(result.Rejections.Contains("resolution_too_high") && result.Status == "placeholder", "movie: resolution cap refuses 2160p by name");
            }
            finally { cfg.QualityMaxResolution = 0; }
        }
    }

    // ---------------------------------------------------------------- 11
    private static void FeatureSettingsTests(Action<bool, string> check)
    {
        PluginConfiguration? Merge(PluginConfiguration current, string json, out string? error)
        {
            var ok = SettingsMerger.TryMerge(current, JsonDocument.Parse(json).RootElement, out var merged, out error);
            return ok ? merged : null;
        }

        var cur = new PluginConfiguration();
        var m = Merge(cur, "{\"PreferredAudioMode\":\"bogus\",\"PreferredAudioLanguage\":\"xx\",\"QualityHdrPreference\":\"WHATEVER\"}", out _)!;
        check(m.PreferredAudioMode == "preferred" && m.PreferredAudioLanguage == "" && m.QualityHdrPreference == "any", "settings: unknown words fall back to defaults");
        m = Merge(cur, "{\"PreferredAudioMode\":\" REQUIRED \",\"PreferredAudioLanguage\":\" UK \",\"QualityHdrPreference\":\"Prefer\"}", out _)!;
        check(m.PreferredAudioMode == "required" && m.PreferredAudioLanguage == "uk" && m.QualityHdrPreference == "prefer", "settings: known words are trimmed and lowercased");
        check(Merge(cur, "{\"QualityMaxResolution\":1000}", out _)!.QualityMaxResolution == 720, "settings: max resolution 1000 becomes 720");
        check(Merge(cur, "{\"QualityMaxResolution\":2160}", out _)!.QualityMaxResolution == 2160 && Merge(cur, "{\"QualityMaxResolution\":-5}", out _)!.QualityMaxResolution == 0 && Merge(cur, "{\"QualityMaxResolution\":100}", out _)!.QualityMaxResolution == 480, "settings: resolution steps");
        check(Merge(cur, "{\"QualityMinMovieSizeMb\":5000,\"QualityMaxMovieSizeMb\":1000}", out var err) == null && err != null, "settings: min above max is an error");
        check(Merge(cur, "{\"QualityMinMovieSizeMb\":5000,\"QualityMaxMovieSizeMb\":0}", out _) != null, "settings: min with no max is fine");

        check(Merge(cur, "{\"TelegramBotToken\":\"not a token\"}", out err) == null && err!.Contains("token"), "settings: a malformed bot token is refused");
        check(Merge(cur, "{\"TelegramBotToken\":\"123456789:AAEabcdefghijklmnopqrstuvwxyz0123456\"}", out _) != null, "settings: a valid bot token is accepted");
        check(Merge(cur, "{\"TelegramChatId\":\"abc def\"}", out err) == null && err!.Contains("chat id"), "settings: a malformed chat id is refused");
        check(Merge(cur, "{\"TelegramChatId\":\"-1001234567890\"}", out _) != null && Merge(cur, "{\"TelegramChatId\":\"@my_channel\"}", out _) != null, "settings: numeric and @channel chat ids are accepted");

        var stored = new PluginConfiguration { TelegramBotToken = "legacy", TelegramChatId = "legacy chat" };
        check(Merge(stored, "{\"NotifyFailures\":false}", out _) is { } kept && !kept.NotifyFailures, "settings: an unchanged stored odd token/chat id does not block saving");
        check(Merge(stored, "{\"TelegramBotToken\":\"legacy2\"}", out _) == null, "settings: a changed odd token is refused");

        var p = Merge(cur, "{\"PrewarmMegabytes\":1,\"PrewarmAfterSeconds\":99999,\"AudioUpgradeMaxPerRun\":0,\"NotifyLowDiskSpaceGb\":-3}", out _)!;
        check(p.PrewarmMegabytes == 8 && p.PrewarmAfterSeconds == 3600 && p.AudioUpgradeMaxPerRun == 1 && p.NotifyLowDiskSpaceGb == 0, "settings: prewarm, upgrade and disk limits are clamped (low)");
        p = Merge(cur, "{\"PrewarmMegabytes\":999999,\"PrewarmAfterSeconds\":-1,\"AudioUpgradeMaxPerRun\":999}", out _)!;
        check(p.PrewarmMegabytes == 1024 && p.PrewarmAfterSeconds == 0 && p.AudioUpgradeMaxPerRun == 50, "settings: prewarm and upgrade limits are clamped (high)");
    }
}
