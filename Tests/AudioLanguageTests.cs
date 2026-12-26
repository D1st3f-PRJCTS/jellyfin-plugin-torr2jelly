using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Search.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

/// <summary>
/// The preferred audio language (instead of a hard-wired Ukrainian): the language list, the profile, the settings and their
/// migration, the audio evidence (including movie.nfo) and the separate audio files. Synthetic data only.
/// </summary>
public static class AudioLanguageTests
{
    private sealed class Dir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "t2j-audio-" + Guid.NewGuid().ToString("N"));
        public Dir() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        Names(check);
        Profile(check);
        Settings(check);
        Nfo(check);
        Evidence(check);
        External(check);
        Dto(check);
        await Service(check);
        await Notes(check);
        Titles(check);
        await Languages(check);
    }

    private static void Names(Action<bool, string> check)
    {
        static string J(IEnumerable<string> codes) => string.Join(",", codes);
        var a = AudioLanguages.FromName("Example Show 2xUkr/Eng | Sub Ukr/Eng");
        check(J(a.Audio) == "uk,en" && J(a.Subtitles) == "uk,en", "names: '2xUkr/Eng | Sub Ukr/Eng' lists audio uk,en and subtitles uk,en");
        var b = AudioLanguages.FromName("Example Show 1080p Ukr.Eng.Sub.Ukr.Eng");
        check(J(b.Audio) == "uk,en" && J(b.Subtitles) == "uk,en", "names: 'Ukr.Eng.Sub.Ukr.Eng' is audio uk,en and subtitles uk,en");
        var es = AudioLanguages.FromName("Example Show 1080p Eng Sub Ukr");
        check(J(es.Audio) == "en" && J(es.Subtitles) == "uk", "names: 'Eng Sub Ukr' is audio en, subtitles uk");
        var ues = AudioLanguages.FromName("Example Show 1080p Ukr, Eng Sub");
        check(J(ues.Audio) == "uk" && J(ues.Subtitles) == "en", "names: in 'Ukr, Eng Sub' only the language right before 'Sub' is subtitles (Eng); Ukr stays audio");
        check(AudioLanguages.FromName("Example Show 1080p UKR Sub").Audio.Count == 0, "names: 'UKR Sub' alone is subtitles only");
        var c = AudioLanguages.FromName("Example Show [UKR_ENG] 1080p");
        check(c.Audio.Contains("uk") && c.Audio.Contains("en") && c.Subtitles.Count == 0, "names: '[UKR_ENG]' is audio");
        var d = AudioLanguages.FromName("Example Show 1080p UKR Sub");
        check(d.Audio.Count == 0 && J(d.Subtitles) == "uk", "names: 'UKR Sub' is subtitles only");
        check(AudioLanguages.FromName("It Remains Nobody (2020) 1080p").Audio.Count == 0 && AudioLanguages.FromName("Die Lantern (2019) 1080p").Audio.Count == 0, "names: 'It' and 'Die' as title words are not Italian or German");
        check(J(AudioLanguages.FromName("Sample Movie 2020 Ger/Fre 1080p").Audio) == "de,fr", "names: 'Ger/Fre' is German and French");
        var e = AudioLanguages.FromName("Example Show 1080p українські субтитри");
        check(e.Audio.Count == 0 && e.Subtitles.Contains("uk"), "names: Ukrainian subtitles in words are subtitles");
        check(AudioLanguages.FromName(null).Audio.Count == 0 && AudioLanguages.FromName("").Subtitles.Count == 0 && AudioLanguages.FromName(new string('x', 3000)).Audio.Count == 0, "names: nothing, empty and absurdly long names list nothing");
        check(AudioLanguages.HasAudio("Example Show 1080p UKR", "uk") && !AudioLanguages.HasAudio("Example Show 1080p UKR", "en") && !AudioLanguages.HasAudio("Example Show 1080p UKR", "") && !AudioLanguages.HasAudio("Example Show 1080p Sub UKR", "uk"), "names: HasAudio is audio of that language only");
        check(AudioLanguages.HasAudio("Example Show 1080p Ukr/UA", "uk"), "names: 'ua' counts for Ukrainian");

        check(AudioLanguages.Normalize("UKR") == "uk" && AudioLanguages.Normalize("Ukrainian") == "uk" && AudioLanguages.Normalize(" en ") == "en" && AudioLanguages.Normalize("xx") == "" && AudioLanguages.Normalize(null) == "", "normalize: codes and names, unknown and empty give an empty code");
        check(AudioLanguages.TrackIs("ukr", null, "uk") && AudioLanguages.TrackIs("uk", null, "uk") && AudioLanguages.TrackIs("eng", null, "en") && !AudioLanguages.TrackIs("eng", null, "uk"), "track: language codes");
        check(AudioLanguages.TrackIs("und", "Укр. дубляж", "uk") && AudioLanguages.TrackIs(null, "English 5.1", "en") && !AudioLanguages.TrackIs("und", "Commentary", "en") && !AudioLanguages.TrackIs("ukr", null, ""), "track: words in the track's title, and no language means no match");
        check(AudioLanguages.NameOf("uk") == "українська" && AudioLanguages.LabelOf("uk") == "UKR" && AudioLanguages.LabelOf("en") == "ENG" && AudioLanguages.LabelOf("xx") == "XX", "labels: names and short labels");
        check(new[] { "uk", "en", "pl", "de", "fr", "es", "it", "ja", "ko", "zh", "cs", "pt", "tr", "ru" }.All(code => AudioLanguages.All.Any(l => l.Code == code)), "the languages the plugin lists");
    }

    private static TorrentSearchResult Rel(string title) => new() { Title = title, Size = 1_000_000_000, Seeders = 5, DownloadUrl = "http://x/y", IsFreeleech = true };

    private static QualityProfile P(Action<PluginConfiguration> set)
    {
        var cfg = new PluginConfiguration();
        set(cfg);
        return QualityProfile.FromConfig(cfg);
    }

    private static void Profile(Action<bool, string> check)
    {
        var none = P(c => c.PreferredAudioMode = "required");
        check(none.AudioLanguage == "" && !none.RequiresLanguage, "profile: no language set, 'required' requires nothing");
        check(none.Evaluate(Rel("Sample Movie 1080p"), false).Accepted && none.Evaluate(Rel("Sample Movie 1080p"), false, forceLanguage: true).Accepted, "profile: and refuses nothing, forced or not");
        double Score(QualityProfile p, string title) { var r = Rel(title); return p.Score(r, ReleaseLabels.Parse(r)); }
        check(Score(none, "Sample Movie 1080p UKR") == Score(none, "Sample Movie 1080p"), "profile: Ukrainian audio gives no advantage without a language");

        var en = P(c => { c.PreferredAudioLanguage = "en"; c.PreferredAudioMode = "required"; });
        check(en.AudioLanguage == "en" && en.RequiresLanguage, "profile: en + required requires English");
        var lacking = en.Evaluate(Rel("Sample Movie 1080p UKR"), false);
        check(!lacking.Accepted && lacking.Rejection == "no_preferred_audio" && lacking.Detail == null, "profile: a release without ENG is refused (no_preferred_audio)");
        var subs = en.Evaluate(Rel("Sample Movie 1080p UKR Sub Eng"), false);
        check(subs.Rejection == "no_preferred_audio" && subs.Detail != null && subs.Detail.Contains("лише субтитри"), "profile: English subtitles only: refused, and the detail says so");
        check(en.Evaluate(Rel("Sample Movie 1080p UKR/ENG"), false).Accepted && !en.Evaluate(Rel("Sample Movie 1080p UKR"), false).Accepted, "profile: a release with ENG audio is accepted");

        var prefer = P(c => c.PreferredAudioLanguage = "en");
        check(prefer.Evaluate(Rel("Sample Movie 1080p UKR"), false).Accepted, "profile: en + preferred refuses nothing");
        check(Score(prefer, "Sample Movie 1080p ENG") - Score(prefer, "Sample Movie 1080p UKR") >= 100, "profile: +100 for the preferred language");
        check(prefer.HasPreferredAudio(ReleaseLabels.Parse("Sample Movie 1080p ENG")) && !prefer.HasPreferredAudio(ReleaseLabels.Parse("Sample Movie 1080p UKR")) && !prefer.HasPreferredAudio(null) && !none.HasPreferredAudio(ReleaseLabels.Parse("Sample Movie 1080p ENG")), "profile: HasPreferredAudio");
        check(Score(prefer, "Sample Movie 1080p UKR") == Score(prefer, "Sample Movie 1080p"), "profile: another language than the preferred one adds nothing");

        var bare = en.WithoutLanguage();
        check(bare.AudioLanguage == "" && !bare.RequiresLanguage && bare.Evaluate(Rel("Sample Movie 1080p UKR"), false).Accepted, "profile: WithoutLanguage drops the language");
        check(QualityProfile.FromConfig(new PluginConfiguration { PreferredAudioLanguage = "xx" }).AudioLanguage == "", "profile: an unknown language in the settings is none");
    }

    private static void Settings(Action<bool, string> check)
    {
        var defaults = new PluginConfiguration();
        check(defaults.PreferredAudioLanguage == "" && defaults.PreferredAudioMode == "preferred" && defaults.AudioSettingsVersion == 0, "settings: no language by default");

        PluginConfiguration? Merge(PluginConfiguration cur, string json)
            => SettingsMerger.TryMerge(cur, JsonDocument.Parse(json).RootElement, out var merged, out _) ? merged : null;
        var cur = new PluginConfiguration();
        check(Merge(cur, "{\"PreferredAudioLanguage\":\"UK\"}")!.PreferredAudioLanguage == "uk", "settings: 'UK' becomes uk");
        check(Merge(cur, "{\"PreferredAudioLanguage\":\"xx\"}")!.PreferredAudioLanguage == "", "settings: an unknown language becomes empty");
        check(Merge(cur, "{\"PreferredAudioMode\":\" REQUIRED \"}")!.PreferredAudioMode == "required" && Merge(cur, "{\"PreferredAudioMode\":\"bogus\"}")!.PreferredAudioMode == "preferred", "settings: the mode is one of preferred / required");
        check(Merge(cur, "{\"AudioUpgradeMaxPerRun\":0}")!.AudioUpgradeMaxPerRun == 1 && Merge(cur, "{\"AudioUpgradeMaxPerRun\":999}")!.AudioUpgradeMaxPerRun == 50 && Merge(cur, "{\"AudioUpgradeMaxPerRun\":7}")!.AudioUpgradeMaxPerRun == 7, "settings: AudioUpgradeMaxPerRun is 1..50");
        var migrated = new PluginConfiguration { AudioSettingsVersion = 1 };
        check(Merge(migrated, "{\"AudioSettingsVersion\":0}")!.AudioSettingsVersion == 1 && Merge(cur, "{\"AudioSettingsVersion\":5}")!.AudioSettingsVersion == 0, "settings: the client cannot change the settings version");

        // the migration, every branch
        PluginConfiguration Old(Action<PluginConfiguration> set) { var c = new PluginConfiguration(); set(c); Plugin.MigrateAudioSettings(c); return c; }
        var req = Old(c => c.QualityUkrainianAudio = "required");
        check(req.PreferredAudioLanguage == "uk" && req.PreferredAudioMode == "required" && req.AudioSettingsVersion == PluginConfiguration.CurrentAudioSettingsVersion, "migration: a deliberate 'required' becomes uk + required");
        check(Old(c => c.QualityUkrainianAudio = "REQUIRED ").PreferredAudioLanguage == "uk", "migration: 'required' is read trimmed and case-free");
        foreach (var word in new[] { "preferred", "any", "", "bogus" })
        {
            var m = Old(c => c.QualityUkrainianAudio = word);
            check(m.PreferredAudioLanguage == "" && m.PreferredAudioMode == "preferred" && m.AudioSettingsVersion == 1, "migration: '" + word + "' becomes no language");
        }

        var upgrade = Old(c => { c.UkrUpgradeEnabled = true; c.UkrUpgradeMaxPerRun = 9; c.NotifyUkrUpgrade = false; });
        check(upgrade.AudioUpgradeEnabled && upgrade.AudioUpgradeMaxPerRun == 9 && !upgrade.NotifyAudioUpgrade, "migration: the upgrade settings and the notification switch are copied");
        var upgradeOff = Old(c => { c.UkrUpgradeEnabled = false; c.UkrUpgradeMaxPerRun = 3; c.NotifyUkrUpgrade = true; });
        check(!upgradeOff.AudioUpgradeEnabled && upgradeOff.AudioUpgradeMaxPerRun == 3 && upgradeOff.NotifyAudioUpgrade, "migration: and copied the other way");
        var already = new PluginConfiguration { PreferredAudioLanguage = "en", QualityUkrainianAudio = "required" };
        Plugin.MigrateAudioSettings(already);
        check(already.PreferredAudioLanguage == "en", "migration: a language that is already set is not overwritten");
    }

    private static void Strm(string path, string link = "aaaa") => File.WriteAllText(path, "http://torrserver.test/stream?link=" + new string(link[0], 40) + "&index=1&play\n");

    private static string Nfo(params string[] languages) =>
        "<movie><fileinfo><streamdetails>" + string.Concat(languages.Select(l => "<audio><language>" + l + "</language></audio>")) + "</streamdetails></fileinfo></movie>";

    private static void Nfo(Action<bool, string> check)
    {
        using var dir = new Dir();
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(dir.Path, name)).FullName;

        // a folder with one video: its own .nfo lists nothing, movie.nfo does
        var one = Folder("one");
        Strm(Path.Combine(one, "Example Movie (2020).strm"));
        File.WriteAllText(Path.Combine(one, "Example Movie (2020).nfo"), "<movie><title>Example Movie</title></movie>");
        File.WriteAllText(Path.Combine(one, "movie.nfo"), Nfo("eng"));
        var tracks = AudioEvidence.NfoAudio(Path.Combine(one, "Example Movie (2020).strm"));
        check(tracks.Count == 1 && tracks[0].Language == "eng", "nfo: an .nfo without audio and a single video: the tracks come from movie.nfo");

        // no .nfo of its own at all
        var bare = Folder("bare");
        Strm(Path.Combine(bare, "Example Movie (2021).strm"));
        File.WriteAllText(Path.Combine(bare, "movie.nfo"), Nfo("ukr", "eng"));
        check(AudioEvidence.NfoAudio(Path.Combine(bare, "Example Movie (2021).strm")).Count == 2, "nfo: no own .nfo and a single video: movie.nfo");

        // the own .nfo with audio wins
        var own = Folder("own");
        Strm(Path.Combine(own, "Example Movie (2022).strm"));
        File.WriteAllText(Path.Combine(own, "Example Movie (2022).nfo"), Nfo("ukr"));
        File.WriteAllText(Path.Combine(own, "movie.nfo"), Nfo("eng"));
        var ownTracks = AudioEvidence.NfoAudio(Path.Combine(own, "Example Movie (2022).strm"));
        check(ownTracks.Count == 1 && ownTracks[0].Language == "ukr", "nfo: the file's own .nfo with audio outranks movie.nfo");

        // versions: never
        var versions = Folder("versions");
        Strm(Path.Combine(versions, "Example Movie (2023).strm"), "aaaa");
        Strm(Path.Combine(versions, "Example Movie (2023) - 720p.strm"), "bbbb");
        File.WriteAllText(Path.Combine(versions, "Example Movie (2023).nfo"), "<movie/>");
        File.WriteAllText(Path.Combine(versions, "movie.nfo"), Nfo("eng"));
        check(AudioEvidence.NfoAudio(Path.Combine(versions, "Example Movie (2023).strm")).Count == 0 && AudioEvidence.NfoAudio(Path.Combine(versions, "Example Movie (2023) - 720p.strm")).Count == 0, "nfo: a folder with versions never falls back to movie.nfo");

        // a placeholder next to the video is not a second video
        var placeholder = Folder("placeholder");
        Strm(Path.Combine(placeholder, "Example Movie (2024).strm"));
        File.WriteAllText(Path.Combine(placeholder, "Other Movie (2024).strm"), "http://torrserver.test/t2j-placeholder?imdb=tt0000001\n");
        File.WriteAllText(Path.Combine(placeholder, "movie.nfo"), Nfo("eng"));
        check(AudioEvidence.NfoAudio(Path.Combine(placeholder, "Example Movie (2024).strm")).Count == 1, "nfo: a placeholder next to the single video does not count as a second video");

        // two real videos next to a placeholder: still versions
        var mixed = Folder("mixed");
        Strm(Path.Combine(mixed, "A.strm"), "aaaa");
        Strm(Path.Combine(mixed, "B.strm"), "bbbb");
        File.WriteAllText(Path.Combine(mixed, "C.strm"), "http://torrserver.test/t2j-placeholder?imdb=tt0000002\n");
        File.WriteAllText(Path.Combine(mixed, "movie.nfo"), Nfo("eng"));
        check(AudioEvidence.NfoAudio(Path.Combine(mixed, "A.strm")).Count == 0, "nfo: two videos and a placeholder are still versions");

        check(AudioEvidence.NfoAudio(Path.Combine(dir.Path, "nowhere", "X.strm")).Count == 0, "nfo: a missing folder says nothing");
    }

    private static void Evidence(Action<bool, string> check)
    {
        using var dir = new Dir();
        var strm = Path.Combine(dir.Path, "S01E01.strm");
        Strm(strm);
        check(AudioEvidence.Judge(strm, null, "Show 1080p UKR", true, "").Verdict == AudioEvidence.Verdict.Unknown && AudioEvidence.Judge(strm, null, "Show 1080p UKR", true, "xx").Verdict == AudioEvidence.Verdict.Unknown, "judge: an empty or unknown language is Unknown whatever else is known");

        File.WriteAllText(Path.ChangeExtension(strm, ".nfo"), Nfo("eng"));
        var en = AudioEvidence.Judge(strm, null, null, false, "en");
        check(en.Verdict == AudioEvidence.Verdict.Has && en.Source == "nfo", "judge: a track 'eng' has English");
        File.WriteAllText(Path.ChangeExtension(strm, ".nfo"), Nfo("ukr"));
        var lacks = AudioEvidence.Judge(strm, null, "Show 1080p ENG", false, "en");
        check(lacks.Verdict == AudioEvidence.Verdict.Lacks && lacks.Source == "nfo", "judge: only 'ukr' lacks English, whatever the release name says");
        File.Delete(Path.ChangeExtension(strm, ".nfo"));
        var named = AudioEvidence.Judge(strm, null, "Show 1080p Eng", false, "en");
        check(named.Verdict == AudioEvidence.Verdict.Has && named.Source == "release_name", "judge: the release name 'Eng' has English (release_name)");
        check(AudioEvidence.Judge(strm, null, "Show 1080p UKR", true, "en").Verdict == AudioEvidence.Verdict.Lacks, "judge: the mark and a name without the language lack it");
        check(AudioEvidence.Judge(strm, null, "Show 1080p", false, "en").Verdict == AudioEvidence.Verdict.Unknown, "judge: nothing known is Unknown");
        check(AudioEvidence.Decide(new (string?, string?)[] { ("eng", null) }, "en") == AudioEvidence.Verdict.Has && AudioEvidence.Decide(new (string?, string?)[] { ("ukr", null), ("und", null) }, "en") == AudioEvidence.Verdict.Lacks && AudioEvidence.Decide(new (string?, string?)[] { ("und", null) }, "en") == AudioEvidence.Verdict.Unknown, "decide: has, lacks and unknown");
    }

    private static byte[] MultiFile(string name, params (string Path, int Length)[] files)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (path, length) in files) sb.Append("d6:lengthi").Append(length).Append("e4:pathl").Append(string.Concat(path.Split('/').Select(c => c.Length + ":" + c))).Append("ee");
        return System.Text.Encoding.UTF8.GetBytes("d4:infod5:filesl" + sb + "e4:name" + name.Length + ":" + name + "ee");
    }

    private static TorrentMetadata Files(params string[] paths)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var path in paths) sb.Append("d6:lengthi10e4:pathl").Append(string.Concat(path.Split('/').Select(c => c.Length + ":" + c))).Append("ee");
        return TorrentMetadata.Read(System.Text.Encoding.UTF8.GetBytes("d4:infod5:filesl" + sb + "e4:name1:Pee"))!;
    }

    private static void External(Action<bool, string> check)
    {
        var en = Files("A.mkv", "Audio/A.Eng.mka");
        check(ExternalAudio.TrackFile(en, "en")!.EndsWith("Audio/A.Eng.mka") && ExternalAudio.TrackFile(en, "uk") == null && ExternalAudio.TrackFile(en, "") == null && ExternalAudio.TrackFile(en, null) == null, "external audio: 'Eng.mka' is English, not Ukrainian, and no language finds nothing");
        var both = Files("A.mkv", "A.Eng.mka", "A.Ukr.ac3", "A.mkv.srt");
        var all = ExternalAudio.TrackFiles(both);
        check(all != null && all["en"].EndsWith("A.Eng.mka") && all["uk"].EndsWith("A.Ukr.ac3") && all.Count == 2, "external audio: TrackFiles maps each language to its file");
        check(ExternalAudio.TrackFiles(Files("A.mkv")) == null, "external audio: no separate audio, no map");
        check(ExternalAudio.Detail("A.Eng.mka", "en").Contains("ENG") && ExternalAudio.Detail("A.Eng.mka", "en").Contains(".mka"), "external audio: the detail names the language and the file type");

        var legacy = new TorrentGrabMemory.GrabRecord { ExternalUkrainianFile = "Film.UKR.mka" };
        check(legacy.ExternalFileFor("uk") == "Film.UKR.mka" && legacy.ExternalFileFor("en") == null && legacy.ExternalFileFor("") == null, "grab record: the 1.10 field is the Ukrainian file, and no other language's");
        var modern = new TorrentGrabMemory.GrabRecord { ExternalAudioFiles = new() { ["en"] = "Film.Eng.mka" }, ExternalUkrainianFile = "Film.UKR.mka" };
        check(modern.ExternalFileFor("en") == "Film.Eng.mka" && modern.ExternalFileFor("uk") == null, "grab record: with the new map the old field is ignored");
    }

    private static void Dto(Action<bool, string> check)
    {
        var labels = ReleaseLabels.Parse("Example Show 2xUkr/Eng | Sub Ukr 1080p WEB-DL", 0);
        var json = JsonSerializer.Serialize(labels);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        check(root.GetProperty("AudioLanguages").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "uk", "en" }) && root.GetProperty("SubtitleLanguages").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "uk" }), "labels json: AudioLanguages and SubtitleLanguages");
#pragma warning disable CS0618
        check(root.GetProperty("Ukrainian").GetBoolean() && root.GetProperty("UkrainianSubtitles").GetBoolean() && labels.Ukrainian && labels.UkrainianSubtitles, "labels json: Ukrainian and UkrainianSubtitles are derived");
        var english = ReleaseLabels.Parse("Example Show 1080p Eng", 0);
        check(!english.Ukrainian && !english.UkrainianSubtitles && english.HasAudio("en") && !english.HasSubtitles("en"), "labels: an English release is not Ukrainian");
#pragma warning restore CS0618
        check(ReleaseLabels.Summary(labels, "uk").StartsWith("UKR · ") && !ReleaseLabels.Summary(labels, "uk").Contains("ENG") && !ReleaseLabels.Summary(labels, "").Contains("UKR"), "labels: Summary names only the preferred language, none without one");
    }

    private const string Plain = "The Quiver 1999 2160p Remux";

    private static string StatePath(Fixture f) => Path.Combine(f.Root, "data", "torr2jelly-audio.json");

    // A movie added from a release that lists no audio language; its probe (.nfo) found a Ukrainian track only.
    private static async Task<(Fixture F, string Strm, AudioUpgradeService Svc)> Stage(string language)
    {
        var f = new Fixture();
        Plugin.Instance!.Configuration.PreferredAudioLanguage = language;
        f.ReleaseTitle = Plain;
        var first = await f.Service.AddAsync(603, default);
        if (first.Status != "stream") throw new Exception("fixture: the first version was not added: " + first.Reason);
        var strm = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).Single();
        File.WriteAllText(Path.ChangeExtension(strm, ".nfo"), Nfo("ukr"));
        var svc = f.NewUpgrade();
        svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, strm, "tt0700603", 603, null) };
        svc.NoteAddedWithoutPreferredAudio(new[] { strm }, Plain);
        f.UseTorrent(Fixture.Variant());
        return (f, strm, svc);
    }

    private sealed class Rec : INotificationChannel
    {
        public List<Notification> Got = new();
        public string Name => "Rec";
        public bool IsConfigured(PluginConfiguration config) => true;
        public Task<string?> SendAsync(Notification n, PluginConfiguration config, CancellationToken ct) { lock (Got) Got.Add(n); return Task.FromResult<string?>(null); }
    }

    private static async Task Service(Action<bool, string> check)
    {
        // Every fixture makes its own plugin and configuration, so nothing needs putting back.
        {
            // no language: nothing is searched, nothing is added, nothing is written
            {
                var (f, strm, svc) = await Stage("");
                using (f)
                {
                    f.ReleaseTitle = "The Quiver 1999 1080p WEB-DL ENG";
                    var searches = f.Searches.Count; var downloads = f.Downloads; var uploads = f.Uploads;
                    var report = await svc.RunAsync(true, default);
                    check(report.Added == 0 && report.Searched == 0 && f.Searches.Count == searches && f.Downloads == downloads && f.Uploads == uploads, "audio upgrade: without a language the run searches nothing and downloads nothing");
                    check(Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).Length == 1 && svc.Status().Count == 0 && !File.Exists(StatePath(f)), "audio upgrade: and adds no version, keeps no state");
                    svc.NoteAddedWithoutPreferredAudio(new[] { strm }, Plain);
                    check(!File.Exists(StatePath(f)), "audio upgrade: noting a file without a language does nothing");
                }
            }

            // English: the movie has only a Ukrainian track, an English release is added as a version
            {
                var (f, strm, plain) = await Stage("en");
                using (f)
                {
                    var rec = new Rec();
                    var notifier = new Notifier(new[] { rec }, Microsoft.Extensions.Logging.Abstractions.NullLogger<Notifier>.Instance) { SendGap = TimeSpan.Zero };
                    await notifier.StartAsync(default);
                    var svc = f.NewUpgrade(null, notifier);
                    svc.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, strm, "tt0700603", 603, null) };
                    svc.NoteAddedWithoutPreferredAudio(new[] { strm }, Plain);
                    f.ReleaseTitle = "The Quiver 1999 1080p WEB-DL ENG";
                    var report = await svc.RunAsync(true, default);
                    for (var i = 0; i < 200 && !rec.Got.ToArray().Any(g => g.Kind == NotificationKind.AudioVersionAdded); i++) await Task.Delay(10);
                    var note = rec.Got.ToArray().SingleOrDefault(g => g.Kind == NotificationKind.AudioVersionAdded);
                    check(note != null && note.Text.Contains("🔊") && note.Text.Contains("англійська") && note.Text.Contains("The Quiver"), "audio upgrade: the notification names the language (🔊 … «англійська»)");
                    await notifier.StopAsync(default);
                    var entry = svc.Status().SingleOrDefault();
                    var strms = Directory.GetFiles(Path.GetDirectoryName(strm)!, "*.strm");
                    check(report.Added == 1 && entry is { State: "added", Language: "en" } && entry.ReleaseTitle == "The Quiver 1999 1080p WEB-DL ENG", "audio upgrade: a movie without English gets the English release (state added, language en)");
                    check(strms.Length == 2 && File.Exists(strm) && strms.Any(p => p != strm && Path.GetFileName(p).Contains("ENG")), "audio upgrade: a second .strm tagged ENG appears, the old one stays");
                    check(File.ReadAllText(StatePath(f)).Contains("\"Language\": \"en\"") || File.ReadAllText(StatePath(f)).Contains("\"Language\":\"en\""), "audio upgrade: the state is kept in torr2jelly-audio.json with its language");
                }
            }

            // a movie that already has the language is left alone
            {
                var (f, strm, svc) = await Stage("en");
                using (f)
                {
                    File.WriteAllText(Path.ChangeExtension(strm, ".nfo"), Nfo("ukr", "eng"));
                    f.ReleaseTitle = "The Quiver 1999 1080p WEB-DL ENG";
                    var report = await svc.RunAsync(true, default);
                    check(report.Added == 0 && Directory.GetFiles(Path.GetDirectoryName(strm)!, "*.strm").Length == 1, "audio upgrade: a movie that has an English track is not a target");
                }
            }

            // a change of language drops the state of the old one
            {
                var (f, strm, svc) = await Stage("uk");
                using (f)
                {
                    f.ReleaseTitle = "The Quiver 1999 1080p WEB-DL ENG";
                    File.WriteAllText(Path.ChangeExtension(strm, ".nfo"), Nfo("eng"));
                    await svc.RunAsync(true, default);
                    var waiting = svc.Status();
                    check(waiting.Count == 1 && waiting[0].State == "waiting" && waiting[0].Language == "uk", "audio upgrade: with uk the English-only movie waits for a Ukrainian release");
                    Plugin.Instance!.Configuration.PreferredAudioLanguage = "pl";
                    var restarted = f.NewUpgrade();
                    restarted.ListLibrary = () => new[] { new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, strm, "tt0700603", 603, null) };
                    await restarted.RunAsync(true, default);
                    check(restarted.Status().All(e => e.Language == "pl"), "audio upgrade: after a change of language no item of the old language is left");
                }
            }

            // the API and the scheduled task
            {
                var (f, strm, svc) = await Stage("");
                using (f)
                {
                    var cfg = Plugin.Instance!.Configuration;
                    cfg.AudioUpgradeEnabled = true;
                    var controller = new AudioUpgradeController(svc, Microsoft.Extensions.Logging.Abstractions.NullLogger<AudioUpgradeController>.Instance);
                    object Value(object body, string name) => body.GetType().GetProperty(name)!.GetValue(body)!;
                    var none = ((Microsoft.AspNetCore.Mvc.OkObjectResult)controller.Status().Result!).Value!;
                    check((bool)Value(none, "enabled") == false && (string)Value(none, "language") == "", "api: without a language the switch is on but 'enabled' is false");
                    cfg.PreferredAudioLanguage = "en";
                    var set = ((Microsoft.AspNetCore.Mvc.OkObjectResult)controller.Status().Result!).Value!;
                    check((bool)Value(set, "enabled") && (string)Value(set, "language") == "en", "api: with a language 'enabled' is true and the language is returned");
                    cfg.AudioUpgradeEnabled = false;
                    check((bool)Value(((Microsoft.AspNetCore.Mvc.OkObjectResult)controller.Status().Result!).Value!, "enabled") == false, "api: switched off, not enabled");
                    var routes = typeof(AudioUpgradeController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.RouteAttribute), false).Cast<Microsoft.AspNetCore.Mvc.RouteAttribute>().Select(r => r.Template).ToList();
                    check(routes.Contains("Plugins/Torr2Jelly/AudioUpgrade") && routes.Contains("Plugins/Torr2Jelly/UkrUpgrade"), "api: the AudioUpgrade route, and the old UkrUpgrade one for an old client");

                    var task = new Jellyfin.Plugin.Torr2Jelly.Tasks.AudioUpgradeScheduledTask(Microsoft.Extensions.Logging.Abstractions.NullLogger<Jellyfin.Plugin.Torr2Jelly.Tasks.AudioUpgradeScheduledTask>.Instance, svc);
                    check(task.Key == "Torr2JellyUkrUpgradeTask", "task: the key is the old one, so the schedule is kept");
                    f.ReleaseTitle = "The Quiver 1999 1080p WEB-DL ENG";
                    var searches = f.Searches.Count;
                    await task.ExecuteAsync(null!, default);
                    check(f.Searches.Count == searches, "task: switched off, it does nothing");
                    cfg.AudioUpgradeEnabled = true; cfg.PreferredAudioLanguage = "";
                    await task.ExecuteAsync(null!, default);
                    check(f.Searches.Count == searches, "task: with no language it does nothing");
                }
            }

            // the state of 1.10 is Ukrainian
            {
                var (f, strm, svc) = await Stage("uk");
                using (f)
                {
                    Directory.CreateDirectory(Path.Combine(f.Root, "data"));
                    File.WriteAllText(Path.Combine(f.Root, "data", "torr2jelly-ukr.json"), "{\"Items\":[{\"Key\":\"" + Path.GetDirectoryName(strm)!.Replace("\\", "\\\\") + "\",\"Name\":\"The Quiver\",\"State\":\"waiting\"}],\"Notes\":[]}");
                    if (File.Exists(StatePath(f))) File.Delete(StatePath(f));
                    var old = f.NewUpgrade();
                    var items = old.Status();
                    check(items.Count == 1 && items[0].Language == "uk" && items[0].State == "waiting", "audio upgrade: the 1.10 state file is read as Ukrainian");
                    Plugin.Instance!.Configuration.PreferredAudioLanguage = "en";
                    old.ListLibrary = () => Array.Empty<AudioUpgradeService.LibraryEntry>();
                    await old.RunAsync(true, default);
                    check(old.Status().Count == 0, "audio upgrade: and it does not carry over to another language");
                }
            }
        }
    }

    private static AudioUpgradeService.LibraryEntry Show(SeriesFixture f) => new(Guid.NewGuid(), true, "Show", "Show", 2024, f.SeriesDir, null, 4242, 77);

    // What the services note for the switch to the preferred language, with a language other than Ukrainian.
    private static async Task Notes(Action<bool, string> check)
    {
        // a movie add
        foreach (var (language, title, noted) in new[] { ("en", "The Quiver 1999 2160p Remux", 1), ("en", "The Quiver 1999 2160p Remux ENG", 0), ("", "The Quiver 1999 2160p Remux", 0) })
        {
            using var f = new Fixture();
            Plugin.Instance!.Configuration.PreferredAudioLanguage = language;
            var audio = f.NewUpgrade();
            audio.ListLibrary = () => Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories)
                .Select(p => new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, p, "tt0700603", 603, null)).Take(1).ToList();
            f.ReleaseTitle = title;
            var result = await f.NewService(null, audio).AddAsync(603, default);
            check(result.Status == "stream" && audio.Scan(new Dictionary<string, string>(), "en").Count == noted, $"notes/movie: language '{language}', release '{title}': " + (noted == 1 ? "noted for the switch" : "not noted"));
        }

        // a placeholder filled
        foreach (var (language, noted) in new[] { ("en", 1), ("", 0) })
        {
            using var f = new Fixture();
            Plugin.Instance!.Configuration.PreferredAudioLanguage = language;
            var audio = f.NewUpgrade();
            audio.ListLibrary = () => Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories)
                .Select(p => new AudioUpgradeService.LibraryEntry(Guid.NewGuid(), false, "The Quiver", "The Quiver", 1999, p, "tt0700603", 603, null)).Take(1).ToList();
            await f.Engine.CreateMoviePlaceholderAsync("Movies", "The Quiver", 1999, "tt0700603", null);
            f.ReleaseTitle = "The Quiver 1999 2160p Remux";
            f.FindReturnsQuiver = true;
            var tmdb = new TmdbClient(Microsoft.Extensions.Logging.Abstractions.NullLogger<TmdbClient>.Instance, f);
            var service = new PlaceholderMoviesService(tmdb, f.Engine, f.NewService(null, audio), f.Paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<PlaceholderMoviesService>.Instance, null, null, audio) { SearchDelay = TimeSpan.Zero };
            var report = await service.RunAsync(false, default);
            check(report.Added == 1 && audio.Scan(new Dictionary<string, string>(), "en").Count == noted, $"notes/placeholder: language '{language}': " + (noted == 1 ? "a release without ENG is noted" : "nothing is noted"));
        }

        // new episodes
        foreach (var (language, title, noted) in new[] { ("en", "Show S02E01-03 1080p", 1), ("en", "Show S02E01-03 1080p ENG", 0), ("", "Show S02E01-03 1080p", 0) })
        {
            using var f = new SeriesFixture();
            f.Config.PreferredAudioLanguage = language;
            var audio = f.NewUpgrade();
            await f.Have("A", "Show S02E01-02 1080p ENG", 2, 1, 2);
            audio.ListLibrary = () => new[] { Show(f) };
            f.Air(2, 3);
            f.Offer("B", title, 2, 1, 3);
            await f.NewService(ukr: audio).RunAsync(false, null, default);
            check(audio.Scan(new Dictionary<string, string>(), "en").Count == noted, $"notes/new episodes: language '{language}', release '{title}': " + (noted == 1 ? "noted for the switch" : "not noted"));
        }

        // a separate audio file in English: refused only when English is required
        foreach (var required in new[] { true, false })
        {
            using var f = new SeriesFixture();
            f.Config.PreferredAudioLanguage = "en";
            f.Config.PreferredAudioMode = required ? "required" : "preferred";
            await f.Have("A", "Show S02E01-02 1080p ENG", 2, 1, 2);
            f.Air(2, 3);
            f.OfferFiles("X", "Show S02E01-03 720p ENG", new[] { ("Show.S02E01.mkv", 1001L), ("Show.S02E02.mkv", 1002L), ("Show.S02E03.mkv", 1003L), ("Show.S02E03.ENG.mka", 50L) });
            var svc = f.NewService();
            await svc.RunAsync(true, null, default);
            var state = svc.Status().Single();
            check(required ? state.Candidates.Single().Rejection == "preferred_audio_external_only" && !state.Candidates.Any(c => c.Picked) && (state.Candidates.Single().RejectionDetail ?? "").Contains(".mka") : state.Candidates.Single().Picked,
                "external audio/new episodes: English " + (required ? "required refuses a release with ENG only as a separate file" : "merely preferred takes it"));
        }

        {
            using var f = new Fixture();
            Plugin.Instance!.Configuration.PreferredAudioLanguage = "en";
            Plugin.Instance!.Configuration.PreferredAudioMode = "required";
            f.ReleaseTitle = "The Quiver 1999 2160p Remux ENG";
            f.UseTorrent(MultiFile("Pack", ("The.Quiver.1999.mkv", 900000000), ("The.Quiver.1999.ENG.mka", 5000)));
            var result = await f.Service.AddAsync(603, default);
            check(result.Status == "placeholder" && result.Rejections.Contains("preferred_audio_external_only") && f.Uploads == 0, "external audio/movie: English required refuses an English audio file on its own");
        }

        // the notification switch
        {
            var c = new PluginConfiguration { NotifyAudioUpgrade = true };
            var notifier = new Notifier(new INotificationChannel[] { new Rec() }, Microsoft.Extensions.Logging.Abstractions.NullLogger<Notifier>.Instance);
            var on = notifier.IsWanted(NotificationKind.AudioVersionAdded, c);
            c.NotifyAudioUpgrade = false;
            var off = notifier.IsWanted(NotificationKind.AudioVersionAdded, c);
            check(on && !off && notifier.IsWanted(NotificationKind.EpisodeAdded, c), "notify: NotifyAudioUpgrade switches the audio version message");
        }
    }

    // Words of a title are not languages; tracks name a language by their field or by a word that begins like it.
    private static void Titles(Action<bool, string> check)
    {
        static string J(IEnumerable<string> codes) => string.Join(",", codes);
        foreach (var title in new[] { "The Italian Ledger (2003) 1080p BluRay", "Russian Lanterns S01 2019 WEB-DL", "Spit and Shine Polish (2019) 1080p", "The French Example (2021) WEB-DL", "Polish Brothers War" })
            check(AudioLanguages.FromName(title).Audio.Count == 0, $"titles: '{title}' names no language");
        check(J(AudioLanguages.FromName("The English Example (1996) BDRip 1080p Ukr").Audio) == "uk", "titles: only the Ukr after the technical part is audio");
        check(J(AudioLanguages.FromName("Example (2020) [Ukr_Eng]").Audio) == "uk,en", "titles: '[Ukr_Eng]' is a list");
        check(J(AudioLanguages.FromName("Example (2019) WEBRip 1080p Ger/Fre").Audio) == "de,fr", "titles: 'Ger/Fre' after the technical part");

        // the year starts the technical part; a Ukrainian "(Сезон N)" before it is not technical
        var toloka = AudioLanguages.FromName("Сумні ліхтарі (Сезон 1) / Russian Lanterns (Season 1) (2019) WEB-DL 1080p Eng | Sub Ukr");
        check(J(toloka.Audio) == "en" && J(toloka.Subtitles) == "uk", "titles: a word in the English title is no language, only the technical part counts");
        check(J(AudioLanguages.FromName("Sample Movie Ukr").Audio) == "uk", "titles: a short code at the very end is a language");
        check(J(AudioLanguages.FromName("Sample Movie (Ukr)").Audio) == "uk", "titles: '(Ukr)' is a language");
        check(J(AudioLanguages.FromName("Sample Movie [Ukr_Eng]").Audio) == "uk,en", "titles: '[Ukr_Eng]' alone in brackets");
        check(J(AudioLanguages.FromName("Sample Movie (2xUkr/Eng)").Audio) == "uk,en", "titles: '(2xUkr/Eng)' alone in brackets");
        check(AudioLanguages.FromName("Spit and Shine Polish").Audio.Count == 0, "titles: a full word at the end is no language");
        check(AudioLanguages.FromName("Example (Polish Story) 2020").Audio.Count == 0, "titles: brackets with more than languages are no language");
        check(J(AudioLanguages.FromName("Example Movie 2049 (2017) 1080p Eng").Audio) == "en", "titles: an earlier year does not matter");

        // the summary line
        var both = ReleaseLabels.Parse("Example Show 1080p 2xUkr/Eng", 0);
        check(ReleaseLabels.Summary(both, "en").StartsWith("ENG · ") && !ReleaseLabels.Summary(both, "en").Contains("UKR"), "summary: only the preferred language, English");
        var none = ReleaseLabels.Summary(both, "");
        check(!none.Contains("UKR") && !none.Contains("ENG") && none.Contains("1080p"), "summary: no preferred language, no language in the line");
        var subs = ReleaseLabels.Parse("Example Show 1080p Eng | Sub Ukr", 0);
        check(ReleaseLabels.Summary(subs, "uk").StartsWith("суб. UKR"), "summary: the language only in subtitles");

        // a title's word is no language of the profile
        var it = P(c => { c.PreferredAudioLanguage = "it"; c.PreferredAudioMode = "required"; });
        var italian = Rel("The Italian Ledger (2003) 1080p BluRay");
        var plain = Rel("Example Ledger Again (2003) 1080p BluRay");
        var rejected = it.Evaluate(italian, false);
        check(!rejected.Accepted && rejected.Rejection == "no_preferred_audio", "titles: 'required' refuses a release whose title only says Italian");
        check(it.Score(italian, ReleaseLabels.Parse(italian)) == it.Score(plain, ReleaseLabels.Parse(plain)) && !it.HasPreferredAudio(ReleaseLabels.Parse(italian)), "titles: and gives it no +100");

        // tracks
        check(!AudioLanguages.TrackIs("eng", "Dolby Digital 5.1", "it") && !AudioLanguages.TrackIs(null, "Dolby Digital 5.1", "it"), "track: 'Dolby Digital' is not Italian");
        check(!AudioLanguages.TrackIs(null, "(Revenge)", "en") && !AudioLanguages.TrackIs(null, "Apollo commentary", "pl"), "track: '(Revenge)' is not English, 'Apollo' is not Polish");
        check(!AudioLanguages.TrackIs("ukr", "English dub", "en") && AudioLanguages.TrackIs("und", "English", "en"), "track: a known language field decides alone; 'und' leaves it to the title");
        check(!AudioLanguages.TrackIs(null, "uaz", "uk") && AudioLanguages.TrackIs(null, "UA dub", "uk"), "track: 'uaz' is not Ukrainian, 'UA' as a word is");
        check(AudioEvidence.Decide(new (string?, string?)[] { ("eng", "Dolby Digital"), ("eng", "Dolby Digital 5.1") }, "it") == AudioEvidence.Verdict.Lacks, "evidence: 'Dolby Digital' tracks do not make Italian");
    }

    private static string Item(string key, string name, string state, string extra = "") =>
        "{\"Key\":\"" + key + "\",\"Name\":\"" + name + "\",\"State\":\"" + state + "\"" + extra + "}";

    // Each language keeps its own findings; nothing is listed while no language is set.
    private static async Task Languages(Action<bool, string> check)
    {
        foreach (var intermediate in new[] { false, true })
        {
            using var f = new Fixture();
            var cfg = Plugin.Instance!.Configuration;
            cfg.PreferredAudioLanguage = "uk";
            var dir = Path.Combine(f.Root, "data");
            Directory.CreateDirectory(dir);
            var ukItem = Item("/lib/Example", "Example", "attention", ",\"FailedHashes\":[\"" + new string('a', 40) + "\"]");
            var note = "{\"Path\":\"/lib/Example/e.strm\",\"ReleaseTitle\":\"Sample 1080p\",\"AtUtc\":\"2030-01-01T00:00:00Z\"}";
            File.WriteAllText(Path.Combine(dir, "torr2jelly-audio.json"), intermediate
                ? "{\"Items\":[" + ukItem + "],\"Notes\":[" + note + "]}"
                : "{\"Languages\":{\"uk\":{\"Items\":[" + ukItem + "],\"Notes\":[" + note + "]},\"en\":{\"Items\":[" + Item("/lib/Other", "Other", "waiting") + "],\"Notes\":[]}}}");
            var svc = f.NewUpgrade();
            svc.ListLibrary = () => Array.Empty<AudioUpgradeService.LibraryEntry>();
            var label = intermediate ? "the interim file format" : "the per-language file";
            var first = svc.Status();
            check(first.Count == 1 && first[0].Name == "Example" && first[0].State == "attention" && first[0].FailedHashes.Count == 1, $"languages: {label} is read as Ukrainian");

            cfg.PreferredAudioLanguage = "en";
            var other = svc.Status();
            check(intermediate ? other.Count == 0 : other.Count == 1 && other[0].Name == "Other", $"languages: {label}: English sees its own list");
            await svc.RunAsync(true, default);

            cfg.PreferredAudioLanguage = "uk";
            var back = svc.Status();
            check(back.Count == 1 && back[0].State == "attention" && back[0].FailedHashes.Count == 1, $"languages: {label}: attention and failed hashes survive uk -> en -> uk");
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "torr2jelly-audio.json")))!;
            check(json["Languages"]!["uk"]!["Notes"]!.AsArray().Count == 1, $"languages: {label}: the notes survive too");

            cfg.PreferredAudioLanguage = "";
            check(svc.Status().Count == 0 && svc.Reset(Guid.NewGuid(), null) == 0, $"languages: {label}: nothing is listed or reset without a language");
            var controller = new AudioUpgradeController(svc, Microsoft.Extensions.Logging.Abstractions.NullLogger<AudioUpgradeController>.Instance);
            var ok = (Microsoft.AspNetCore.Mvc.OkObjectResult)controller.Status().Result!;
            var items = (System.Collections.IEnumerable)ok.Value!.GetType().GetProperty("items")!.GetValue(ok.Value)!;
            check(!items.Cast<object>().Any() && typeof(AudioUpgradeController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.RouteAttribute), false).Length == 2, $"languages: {label}: the API lists nothing, on both routes");
        }

        // the interim single-list file that names its language
        foreach (var (named, expected) in new[] { ("en", "en"), (null, "uk") })
        {
            using var f = new Fixture();
            var cfg = Plugin.Instance!.Configuration;
            cfg.PreferredAudioLanguage = expected;
            var dir = Path.Combine(f.Root, "data");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "torr2jelly-audio.json"), "{" + (named == null ? "" : "\"Language\":\"" + named + "\",") + "\"Items\":[" + Item("/lib/Example", "Example", "waiting") + "],\"Notes\":[]}");
            var svc = f.NewUpgrade();
            svc.ListLibrary = () => Array.Empty<AudioUpgradeService.LibraryEntry>();
            check(svc.Status().Count == 1, $"languages: a single list {(named == null ? "without" : "with")} a language is read under '{expected}'");
            cfg.PreferredAudioLanguage = expected == "en" ? "uk" : "en";
            check(svc.Status().Count == 0, $"languages: and not under the other language ('{expected}' file)");
            cfg.PreferredAudioLanguage = expected;
            await svc.RunAsync(true, default);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "torr2jelly-audio.json")))!;
            check(json["Languages"]?[expected] != null, $"languages: a run keeps it in Languages['{expected}']");
        }

        // Capabilities
        foreach (var (setting, expected) in new[] { ("UK", "uk"), ("xx", ""), ("", "") })
        {
            using var f = new Fixture();
            Plugin.Instance!.Configuration.PreferredAudioLanguage = setting;
            foreach (var admin in new[] { true, false })
            {
                var c = new Torr2JellyUserApiController(Microsoft.Extensions.Logging.Abstractions.NullLogger<Torr2JellyUserApiController>.Instance, f.Client, f.Engine, f.Search,
                    System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Library.ILibraryManager, Proxy>(), new TorrentLinkResolver(Microsoft.Extensions.Logging.Abstractions.NullLogger<TorrentLinkResolver>.Instance, f));
                var identity = new System.Security.Claims.ClaimsIdentity(admin ? new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Administrator"), new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "admin") } : new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "bob") }, "test", System.Security.Claims.ClaimTypes.Name, System.Security.Claims.ClaimTypes.Role);
                c.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(identity) } };
                var value = ((Microsoft.AspNetCore.Mvc.OkObjectResult)c.GetCapabilities()).Value!;
                check((string)value.GetType().GetProperty("PreferredAudioLanguage")!.GetValue(value)! == expected, $"capabilities: '{setting}' is '{expected}' for " + (admin ? "an administrator" : "a user"));
            }
        }
    }
}
