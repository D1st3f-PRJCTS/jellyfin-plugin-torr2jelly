using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Playback routing (PlaybackInfo rewrite), stream details NFO, media probe statics and cache, no-churn sync.</summary>
public static class PlaybackProbeTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";

    public static async Task RunAsync(Action<bool, string> check)
    {
        Routing(check);
        Rewrite(check);
        Nfo(check);
        JellyfinSaved(check);
        Targets(check);
        ProbeStatics(check);
        Cache(check);
        await NoChurnAsync(check);
        await StrmEventsAsync(check);
        AddTimeVeto(check);
        BackfillSelection(check);
        CacheFailures(check);
        MovieTargets(check);
        await NoEventAsync(check);
    }

    private static void Routing(Action<bool, string> check)
    {
        var id = Guid.Parse("0123456789abcdef0123456789abcdef");
        foreach (var path in new[]
        {
            "/Items/0123456789abcdef0123456789abcdef/PlaybackInfo",
            "/Items/01234567-89ab-cdef-0123-456789abcdef/PlaybackInfo",
            "/jellyfin/Items/0123456789abcdef0123456789abcdef/PlaybackInfo",
            "/Items/0123456789abcdef0123456789abcdef/PlaybackInfo/",
            "/items/0123456789ABCDEF0123456789ABCDEF/playbackinfo",
        })
        {
            check(PlaybackInfoRewriter.TryMatchPath(path, out var got) && got == id, "PlaybackInfo path matches: " + path);
        }

        foreach (var path in new[]
        {
            "/Items/0123456789abcdef0123456789abcdef",
            "/Items/0123456789abcdef0123456789abcdef/PlaybackInfoX",
            "/Videos/0123456789abcdef0123456789abcdef/stream",
            null, ""
        })
        {
            check(!PlaybackInfoRewriter.TryMatchPath(path, out _), "PlaybackInfo path does not match: " + (path ?? "null"));
        }

        check(PlaybackInfoRewriter.IsTorrServerStreamUrl($"http://torrserver:8090/stream?link={Hash}&index=3&play"), "TorrServer stream url (http)");
        check(PlaybackInfoRewriter.IsTorrServerStreamUrl($"https://torrserver:8090/stream?link={Hash}&index=3&play"), "TorrServer stream url (https)");
        check(PlaybackInfoRewriter.IsTorrServerStreamUrl($"http://torrserver:8090/stream?link={Hash}{Hash[..24]}&index=3&play"), "TorrServer stream url with a 64-hex hash");
        foreach (var url in new[]
        {
            "http://torrserver:8090/t2j-placeholder?imdb=tt123", $"http://torrserver:8090/play/{Hash}/1", "http://torrserver:8090/stream?index=3&play",
            "file:///x", null, ""
        })
        {
            check(!PlaybackInfoRewriter.IsTorrServerStreamUrl(url), "not a TorrServer stream url: " + (url ?? "null"));
        }

        var added = PlaybackInfoRewriter.ForceNoDirectPlay(new QueryString("?userId=u1&startTimeTicks=5"));
        check(added.Value!.Contains("enableDirectPlay=false") && added.Value.Contains("userId=u1") && added.Value.Contains("startTimeTicks=5"), "ForceNoDirectPlay adds the flag and keeps other params");
        var replaced = PlaybackInfoRewriter.ForceNoDirectPlay(new QueryString("?EnableDirectPlay=true&userId=u1"));
        check(replaced.Value!.Split('&').Count(p => p.StartsWith("enableDirectPlay", StringComparison.OrdinalIgnoreCase)) == 1 && replaced.Value.Contains("enableDirectPlay=false") && !replaced.Value.Contains("true"), "ForceNoDirectPlay replaces EnableDirectPlay=true (case-insensitive, one left)");
        check(PlaybackInfoRewriter.ForceNoDirectPlay(QueryString.Empty).Value == "?enableDirectPlay=false", "ForceNoDirectPlay on an empty query");

        check(!PlaybackInfoRewriter.ProxyThroughServer(new Version(10, 9, 11)) && !PlaybackInfoRewriter.ProxyThroughServer(new Version(10, 10, 7)), "10.9/10.10 do not proxy");
        check(PlaybackInfoRewriter.ProxyThroughServer(new Version(10, 11, 0)) && PlaybackInfoRewriter.ProxyThroughServer(new Version(10, 11, 11))
            && PlaybackInfoRewriter.ProxyThroughServer(new Version(12, 0, 0)) && PlaybackInfoRewriter.ProxyThroughServer(new Version(12, 4, 0)), "10.11+ and 12.x proxy");
        check(!PlaybackInfoRewriter.ProxyThroughServer(null), "unknown version does not proxy");
    }

    private static string Source(string path, string remote = "true", string protocol = "\"Http\"", string id = "s1")
        => "{\"Protocol\":" + protocol + ",\"Id\":\"" + id + "\",\"Path\":\"" + path + "\",\"IsRemote\":" + remote + ",\"SupportsDirectPlay\":true,\"RunTimeTicks\":36000000000,\"MediaStreams\":[{\"Codec\":\"ac3\",\"Language\":\"ukr\",\"Title\":\"Тестова озвучка\"}]}";

    private static void Rewrite(Action<bool, string> check)
    {
        var url = $"http://torrserver:8090/stream?link={Hash}&index=10&play";
        var json = "{\"MediaSources\":[" + Source(url) + "],\"PlaySessionId\":\"abc\"}";
        var bytes = PlaybackInfoRewriter.RewriteForProxy(Encoding.UTF8.GetBytes(json), out var count);
        check(bytes != null && count == 1, "RewriteForProxy rewrites one TorrServer source");
        var node = JsonNode.Parse(bytes!)!;
        var s = node["MediaSources"]![0]!;
        check(s["IsRemote"]!.GetValue<bool>() == false && s["Protocol"]!.GetValue<string>() == "File", "IsRemote=false, Protocol=File");
        check(s["Path"]!.GetValue<string>() == url && s["SupportsDirectPlay"]!.GetValue<bool>() && s["RunTimeTicks"]!.GetValue<long>() == 36000000000 && s["Id"]!.GetValue<string>() == "s1" && node["PlaySessionId"]!.GetValue<string>() == "abc", "other fields are kept");
        check(Encoding.UTF8.GetString(bytes!).Contains("Тестова озвучка"), "non-ASCII title is not escaped");

        var camel = "{\"mediaSources\":[{\"protocol\":\"Http\",\"path\":\"" + url + "\",\"isRemote\":true}]}";
        var camelOut = PlaybackInfoRewriter.RewriteForProxy(Encoding.UTF8.GetBytes(camel), out count);
        var cs = JsonNode.Parse(camelOut!)!["mediaSources"]![0]!;
        check(count == 1 && cs["isRemote"]!.GetValue<bool>() == false && cs["protocol"]!.GetValue<string>() == "File" && cs["IsRemote"] == null, "camelCase JSON keeps camelCase keys");

        var numeric = "{\"MediaSources\":[" + Source(url, protocol: "1") + "]}";
        var numOut = PlaybackInfoRewriter.RewriteForProxy(Encoding.UTF8.GetBytes(numeric), out _);
        check(JsonNode.Parse(numOut!)!["MediaSources"]![0]!["Protocol"]!.GetValue<int>() == 0, "numeric Protocol 1 becomes 0");

        check(PlaybackInfoRewriter.RewriteForProxy(Encoding.UTF8.GetBytes("{\"MediaSources\":[" + Source("http://cdn.example/video.mp4") + "]}"), out count) == null && count == 0, "a non-TorrServer source is untouched (null)");
        check(PlaybackInfoRewriter.RewriteForProxy(Encoding.UTF8.GetBytes("{\"MediaSources\":[" + Source(url, remote: "false", protocol: "\"File\"") + "]}"), out _) == null, "IsRemote=false source is untouched (null)");
        check(PlaybackInfoRewriter.RewriteForProxy(Encoding.UTF8.GetBytes("{\"PlaySessionId\":\"x\"}"), out _) == null, "no MediaSources gives null");

        var mixed = "{\"MediaSources\":[" + Source("http://cdn.example/video.mp4", id: "a") + "," + Source(url, id: "b") + "]}";
        var mixedOut = PlaybackInfoRewriter.RewriteForProxy(Encoding.UTF8.GetBytes(mixed), out count);
        var ms = JsonNode.Parse(mixedOut!)!["MediaSources"]!;
        check(count == 1 && ms[0]!["IsRemote"]!.GetValue<bool>() && ms[1]!["IsRemote"]!.GetValue<bool>() == false && ms[0]!["Protocol"]!.GetValue<string>() == "Http", "mixed list rewrites only the TorrServer source");
    }

    private static MediaProbeResult Details(double fps = 25, long seconds = 5400, string audioCodec = "ac3", string? lang = "ukr") => new()
    {
        DurationSeconds = seconds,
        Video = new ProbeVideoTrack { Codec = "hevc", Width = 3840, Height = 2160, FrameRate = fps, BitRate = 12345678, AspectRatio = "16:9", Hdr = "hdr10" },
        Audio = { new ProbeAudioTrack { Codec = audioCodec, Language = lang, Channels = 6, SampleRate = 48000, IsDefault = true } },
        Subtitles = { new ProbeSubtitleTrack { Codec = "subrip", Language = "eng" } }
    };

    private const string MovieXml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>\n<movie>\n  <originaltitle>X</originaltitle>\n  <year>2020</year>\n  <uniqueid type=\"tmdb\" default=\"true\">1</uniqueid>\n</movie>\n";

    private static void Nfo(Action<bool, string> check)
    {
        var d = Details();
        var merged = StreamDetailsNfo.Merge(MovieXml, d);
        var doc = XDocument.Parse(merged);
        check(doc.Root!.Name == "movie" && doc.Root.Element("runtime")!.Value == "90", "Merge: movie NFO gets <runtime> in minutes");
        var v = doc.Root.Element("fileinfo")!.Element("streamdetails")!.Element("video")!;
        check(v.Element("durationinseconds")!.Value == "5400" && v.Element("width")!.Value == "3840" && v.Element("height")!.Value == "2160" && v.Element("hdrtype")!.Value == "hdr10", "Merge: video duration/size/hdr");
        check(merged.IndexOf("<runtime>", StringComparison.Ordinal) < merged.LastIndexOf("</movie>", StringComparison.Ordinal) && merged.TrimEnd().EndsWith("</movie>") && merged.Contains("<originaltitle>X</originaltitle>"), "Merge: block before </movie>, rest kept");

        check(StreamDetailsNfo.Merge(merged, d) == merged, "Merge is idempotent");
        var old = MovieXml.Replace("</movie>", "  <runtime>5</runtime>\n  <fileinfo>\n    <streamdetails>\n      <video><codec>old</codec></video>\n    </streamdetails>\n  </fileinfo>\n</movie>");
        check(StreamDetailsNfo.Merge(old, d) == merged, "an old runtime/fileinfo block is replaced");
        var d2 = Details(seconds: 7200, audioCodec: "eac3");
        var m2 = StreamDetailsNfo.Merge(merged, d2);
        var x2 = XDocument.Parse(m2);
        check(m2 == StreamDetailsNfo.Merge(MovieXml, d2) && x2.Root!.Elements("fileinfo").Count() == 1 && x2.Root.Elements("runtime").Count() == 1 && x2.Root.Element("runtime")!.Value == "120", "a different result replaces, not duplicates");

        check(StreamDetailsNfo.Merge(MovieXml, null) == MovieXml, "Merge with null result is unchanged");
        check(StreamDetailsNfo.Merge(MovieXml, new MediaProbeResult()) == MovieXml, "Merge with a not-useful result is unchanged");
        var show = "<tvshow>\n  <title>S</title>\n</tvshow>\n";
        check(StreamDetailsNfo.Merge(show, d) == show, "a tvshow document is unchanged");
        var crlf = MovieXml.Replace("\n", "\r\n");
        var crlfOut = StreamDetailsNfo.Merge(crlf, d);
        check(!crlfOut.Replace("\r\n", "").Contains('\n') && crlfOut.Contains("<runtime>"), "CRLF input keeps CRLF");

        var prev = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("uk-UA");
            var uk = StreamDetailsNfo.Merge(MovieXml, Details(fps: 23.976, seconds: 12345));
            check(uk.Contains("<framerate>23.976</framerate>") && uk.Contains("<width>3840</width>") && uk.Contains("<bitrate>12345678</bitrate>") && uk.Contains("<durationinseconds>12345</durationinseconds>"), "uk-UA culture: dot decimals, no group separators");
        }
        finally { CultureInfo.CurrentCulture = prev; }

        var evil = Details(audioCodec: "a&b<c", lang: "u\u0001k\u0000r");
        var esc = StreamDetailsNfo.Merge(MovieXml, evil);
        var ok = true;
        XDocument? parsed = null;
        try { parsed = XDocument.Parse(esc); } catch { ok = false; }
        check(ok && esc.Contains("a&amp;b&lt;c") && parsed!.Descendants("audio").Elements("language").Any(e => e.Value == "ukr") , "escaping: & and < escaped, control chars dropped, output parses");

        var ep = StreamDetailsNfo.Merge("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>\n<episodedetails>\n  <title>Pilot</title>\n</episodedetails>\n", d);
        var epDoc = XDocument.Parse(ep);
        check(epDoc.Root!.Name == "episodedetails" && epDoc.Root.Element("runtime") != null && epDoc.Root.Element("fileinfo") != null && epDoc.Root.Element("title")!.Value == "Pilot", "episode NFO merge: runtime and fileinfo added, title kept");
        check(StreamDetailsNfo.Merge(ep, d) == ep, "an episode NFO merge is idempotent");
    }

    private static void JellyfinSaved(Action<bool, string> check)
    {
        const string Empty = "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<episodedetails>\n  <plot>\u0426\u0456\u043a\u0430\u0432\u0438\u0439 \u0441\u044e\u0436\u0435\u0442 &amp; \u0431\u0456\u043b\u044c\u0448\u0435</plot>\n  <title>Pilot</title>\n  <actor>\n    <name>Jane Doe</name>\n    <role>Lead</role>\n    <type>Actor</type>\n  </actor>\n  <episode>1</episode>\n  <season>1</season>\n  <fileinfo>\n    <streamdetails />\n  </fileinfo>\n</episodedetails>\n";
        const string Saved = "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<episodedetails>\n  <title>Pilot</title>\n  <fileinfo>\n    <streamdetails>\n      <video>\n        <codec>hevc</codec>\n        <width>1920</width>\n        <durationinseconds>3000</durationinseconds>\n      </video>\n      <audio>\n        <codec>ac3</codec>\n        <language>ukr</language>\n      </audio>\n    </streamdetails>\n  </fileinfo>\n</episodedetails>\n";

        check(!StreamDetailsNfo.HasStreamDetails(MovieXml), "HasStreamDetails: false without <fileinfo>");
        check(!StreamDetailsNfo.HasStreamDetails(Empty), "HasStreamDetails: false for Jellyfin's not-probed-yet shape");
        check(StreamDetailsNfo.HasStreamDetails(Saved), "HasStreamDetails: true for a Jellyfin-saved shape");
        check(StreamDetailsNfo.HasStreamDetails(StreamDetailsNfo.Merge(MovieXml, Details())), "HasStreamDetails: true for Merge output with a video");
        var durationOnly = StreamDetailsNfo.Merge(MovieXml, new MediaProbeResult { DurationSeconds = 5400 });
        check(durationOnly.Contains("<runtime>90</runtime>") && !StreamDetailsNfo.HasStreamDetails(durationOnly), "HasStreamDetails: false for Merge output with a duration only");

        var merged = StreamDetailsNfo.Merge(Empty, Details());
        var ok = true;
        XDocument? doc = null;
        try { doc = XDocument.Parse(merged); } catch { ok = false; }
        check(ok && doc!.Root!.Name == "episodedetails", "Merge on a Jellyfin-saved episode NFO parses as XML");
        check(ok && doc!.Root!.Elements("fileinfo").Count() == 1 && doc.Root.Element("fileinfo")!.Element("streamdetails")!.Element("video") != null && !merged.Contains("<streamdetails />"), "the empty fileinfo block is replaced, not duplicated");
        check(ok && doc!.Root!.Element("title")!.Value == "Pilot" && doc.Root.Element("actor")!.Element("name")!.Value == "Jane Doe" && doc.Root.Element("plot")!.Value.Contains('&') && doc.Root.Element("season")!.Value == "1", "title, actor, plot and ids are preserved");
        check(StreamDetailsNfo.Merge(merged, Details()) == merged, "merging the Jellyfin-saved episode NFO again is idempotent");
    }

    private static void Targets(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "t2j-targets-" + Guid.NewGuid().ToString("N"));
        try
        {
            // episode
            var ep = Path.Combine(root, "show", "Season 01"); Directory.CreateDirectory(ep);
            var epStrm = Path.Combine(ep, "Show - S01E01.strm"); File.WriteAllText(epStrm, "x");
            var t = StreamDetailsNfo.ResolveTargets(epStrm, true);
            check(t.Count == 0, "episode: a missing sidecar NFO is never created");
            File.WriteAllText(Path.Combine(ep, "Show - S01E01.nfo"), "<episodedetails/>");
            t = StreamDetailsNfo.ResolveTargets(epStrm, true);
            check(t.Count == 1 && t[0] == Path.Combine(ep, "Show - S01E01.nfo"), "episode: an existing sidecar NFO is the target");

            // movie, sidecar + twin movie.nfo
            var m = Path.Combine(root, "Film (2020)"); Directory.CreateDirectory(m);
            var strm = Path.Combine(m, "Film (2020).strm"); File.WriteAllText(strm, "x");
            var sidecar = Path.Combine(m, "Film (2020).nfo"); var movieNfo = Path.Combine(m, "movie.nfo");
            File.WriteAllText(sidecar, MovieXml); File.WriteAllText(movieNfo, StreamDetailsNfo.Merge(MovieXml, Details()));
            t = StreamDetailsNfo.ResolveTargets(strm, false);
            check(t.Count == 2 && t.Contains(sidecar) && t.Contains(movieNfo), "movie: sidecar + twin movie.nfo (differing only in details)");
            File.WriteAllText(movieNfo, MovieXml.Replace("<year>2020", "<year>1999"));
            t = StreamDetailsNfo.ResolveTargets(strm, false);
            check(t.Count == 1 && t[0] == sidecar, "movie: a different movie.nfo is left alone");

            // movie without sidecar
            var m2 = Path.Combine(root, "Other (2021)"); Directory.CreateDirectory(m2);
            var strm2 = Path.Combine(m2, "Other (2021).strm"); File.WriteAllText(strm2, "x");
            File.WriteAllText(Path.Combine(m2, "movie.nfo"), MovieXml);
            t = StreamDetailsNfo.ResolveTargets(strm2, false);
            check(t.Count == 1 && t[0] == Path.Combine(m2, "movie.nfo"), "movie: no sidecar, single .strm -> movie.nfo");
            File.WriteAllText(Path.Combine(m2, "Other (2021) 4K.strm"), "x");
            t = StreamDetailsNfo.ResolveTargets(strm2, false);
            check(t.Count == 0, "movie: no sidecar, two .strm -> nothing");
            var m3 = Path.Combine(root, "Bare"); Directory.CreateDirectory(m3);
            var strm3 = Path.Combine(m3, "Bare.strm"); File.WriteAllText(strm3, "x");
            t = StreamDetailsNfo.ResolveTargets(strm3, false);
            check(t.Count == 0, "movie: nothing to write and never created");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void ProbeStatics(Action<bool, string> check)
    {
        var url = "\uFEFF" + $"http://torrserver:8090/stream?link={Hash.ToUpperInvariant()}&index=7&play\n";
        check(MediaProbeService.TryParseStream(url, out var hash, out var index) && hash == Hash && index == 7, "TryParseStream: BOM, newline, hash lowercased, index");
        check(!MediaProbeService.TryParseStream($"http://torrserver:8090/stream?link={Hash}&play", out _, out _), "TryParseStream: missing index");
        check(!MediaProbeService.TryParseStream("http://torrserver:8090/t2j-placeholder?imdb=tt123", out _, out _), "TryParseStream: placeholder");
        check(!MediaProbeService.TryParseStream(null, out _, out _), "TryParseStream: null");

        check(Enumerable.Range(0, 4).All(MediaProbeService.IsActiveStat) && !MediaProbeService.IsActiveStat(4) && !MediaProbeService.IsActiveStat(5) && !MediaProbeService.IsActiveStat(-1), "IsActiveStat 0-3 only");

        check(MediaProbeService.MapHdr("DOVI") == "dolbyvision" && MediaProbeService.MapHdr("DOVIWithHDR10") == "dolbyvision", "MapHdr: Dolby Vision");
        check(MediaProbeService.MapHdr("HDR10") == "hdr10" && MediaProbeService.MapHdr("HDR10Plus") == "hdr10", "MapHdr: HDR10 and HDR10Plus map to hdr10");
        check(MediaProbeService.MapHdr("HLG") == "hlg", "MapHdr: HLG");
        check(MediaProbeService.MapHdr("SDR") == null && MediaProbeService.MapHdr("Unknown") == null && MediaProbeService.MapHdr(null) == null, "MapHdr: SDR/Unknown/null");
    }

    private static void Cache(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "t2j-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new MediaProbeCache(dir, NullLogger.Instance);
            check(cache.Get(Hash, 2) == null && cache.Count == 0, "cache starts empty");
            cache.Set(Hash.ToUpperInvariant(), 2, Details());
            var got = cache.Get(Hash, 2);
            check(got != null && got.DurationSeconds == 5400 && got.Video!.Width == 3840 && got.Audio.Count == 1 && got.Audio[0].Language == "ukr", "Set/Get roundtrip (hash case-insensitive)");
            check(cache.Get(Hash, 3) == null, "another file index is a miss");
            check(MediaProbeCache.Key(Hash.ToUpperInvariant(), 2) == MediaProbeCache.Key(Hash, 2) && MediaProbeCache.Key(Hash, 2) == Hash + ":2", "Key normalizes hash case");

            check(new MediaProbeCache(dir, NullLogger.Instance).Get(Hash, 2) == null, "nothing reaches the file before Flush");
            cache.Flush();
            var again = new MediaProbeCache(dir, NullLogger.Instance).Get(Hash, 2);
            check(again != null && again.Video!.Height == 2160 && again.Subtitles.Count == 1, "a new instance reads the saved result");

            cache.Set("nothex", 1, Details());
            cache.Set(Hash, 9, new MediaProbeResult());
            check(cache.Count == 1 && cache.Get(Hash, 9) == null, "invalid hash and a not-useful result are ignored");

            File.WriteAllText(Path.Combine(dir, "torr2jelly", "media-probe.json"), "{ not json ]");
            var corrupt = new MediaProbeCache(dir, NullLogger.Instance);
            var threw = false;
            try { _ = corrupt.Get(Hash, 2); _ = corrupt.Count; corrupt.Set(Hash, 1, Details()); } catch { threw = true; }
            check(!threw && corrupt.Get(Hash, 2) == null && corrupt.Get(Hash, 1) != null, "a corrupt cache file reads as empty and does not throw");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static async Task NoChurnAsync(Action<bool, string> check)
    {
        using var f = new Fixture();
        var torrent = f.ActualTorrent();
        var hash = f.Metadata.Hash;
        object Field(string name) => typeof(StrmEngine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Engine)!;
        StrmEngine Build(MediaProbeCache? cache) => new(
            NullLogger<StrmEngine>.Instance,
            (MediaBrowser.Controller.Library.ILibraryManager)Field("_libraryManager"),
            (MediaBrowser.Controller.Library.ILibraryMonitor)Field("_libraryMonitor"),
            (MediaBrowser.Common.Configuration.IApplicationPaths)Field("_appPaths"),
            (Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager)Field("_daemonManager"),
            f, cache);

        string[] Nfos() => Directory.GetFiles(f.Root, "*.nfo", SearchOption.AllDirectories);
        Task<StrmSyncResult> Sync(StrmEngine e) => e.SyncTorrentAsync(torrent, category: "Movies", customTitle: "The Quiver 1999", tmdbId: 603, imdbId: "tt0700603", forceCategory: true);

        // without a cache entry: no details
        var plain = Build(new MediaProbeCache(Path.Combine(f.Root, "probe-empty"), NullLogger.Instance));
        var r0 = await Sync(plain);
        check(r0.Success && Nfos().Length >= 1 && Nfos().All(p => !File.ReadAllText(p).Contains("<fileinfo>")), "no cache entry: movie NFOs carry no <fileinfo>");

        // with a cache entry but WriteStreamDetailsNfo off (the default): still no details
        var cache = new MediaProbeCache(Path.Combine(f.Root, "probe-full"), NullLogger.Instance);
        cache.Set(hash, 17, Details());
        var engine = Build(cache);
        var config = Jellyfin.Plugin.Torr2Jelly.Plugin.Instance!.Configuration;
        config.WriteStreamDetailsNfo = false;
        var rOff = await Sync(engine);
        check(rOff.Success && Nfos().All(p => !File.ReadAllText(p).Contains("<fileinfo>")), "WriteStreamDetailsNfo off: cached details are not written");

        // with a cache entry and the option on: details in movie.nfo and <folder>.nfo
        config.WriteStreamDetailsNfo = true;
        try
        {
        var r1 = await Sync(engine);
        var files = Nfos();
        var movieNfo = files.FirstOrDefault(p => Path.GetFileName(p) == "movie.nfo");
        var named = files.FirstOrDefault(p => Path.GetFileName(p) != "movie.nfo");
        check(r1.Success && movieNfo != null && named == null && File.ReadAllText(movieNfo).Contains("<streamdetails>") && File.ReadAllText(movieNfo).Contains("<runtime>90</runtime>"), "cached details are written to movie.nfo (and no <folder>.nfo is written next to it)");
        var before = files.ToDictionary(p => p, p => File.ReadAllBytes(p));
        var strmBefore = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).ToDictionary(p => p, p => File.ReadAllBytes(p));
        var r2 = await Sync(engine);
        check(r2.Success && before.All(kv => File.ReadAllBytes(kv.Key).SequenceEqual(kv.Value)) && Nfos().Length == before.Count
            && strmBefore.All(kv => File.ReadAllBytes(kv.Key).SequenceEqual(kv.Value)), "second sync leaves NFO and .strm files byte-identical");
        var stamp = before.ToDictionary(kv => kv.Key, kv => File.GetLastWriteTimeUtc(kv.Key));
        await Sync(engine);
        check(stamp.All(kv => File.GetLastWriteTimeUtc(kv.Key) == kv.Value), "second sync does not even rewrite the NFO files");
        // Jellyfin's NFO saver writes stream details of its own into movie.nfo: the sync never replaces them (otherwise
        // the two would take turns rewriting the file).
        var jellyfinOwn = File.ReadAllText(movieNfo!).Replace("<runtime>90</runtime>", "<runtime>91</runtime>", StringComparison.Ordinal);
        File.WriteAllText(movieNfo!, jellyfinOwn);
        var ownBytes = File.ReadAllBytes(movieNfo!);
        await Sync(engine);
        check(File.ReadAllBytes(movieNfo!).SequenceEqual(ownBytes), "an existing <fileinfo> in movie.nfo (Jellyfin's own) is not replaced by the plugin's details");
        }
        finally
        {
            config.WriteStreamDetailsNfo = false;
        }
    }

    private const string H1 = "1111111111111111111111111111111111111111";
    private const string H2 = "2222222222222222222222222222222222222222";
    private const string H3 = "3333333333333333333333333333333333333333";
    private const string H4 = "4444444444444444444444444444444444444444";
    private const string H5 = "5555555555555555555555555555555555555555";

    private static async Task StrmEventsAsync(Action<bool, string> check)
    {
        using (var f = new Fixture())
        {
            var raised = new List<IReadOnlyList<string>>();
            f.Engine.StrmFilesWritten += paths => raised.Add(paths);
            var torrent = f.ActualTorrent();
            Task<StrmSyncResult> Sync() => f.Engine.SyncTorrentAsync(torrent, category: "Movies", customTitle: "The Quiver 1999", tmdbId: 603, imdbId: "tt0700603", forceCategory: true);
            var r = await Sync();
            var strms = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories);
            var all = raised.SelectMany(x => x).ToList();
            check(r.Success && strms.Length == 1 && all.Count == 1 && all[0] == strms[0], "syncing a movie torrent raises StrmFilesWritten with its .strm path");
            raised.Clear();
            var r2 = await Sync();
            check(r2.Success && raised.Count == 0, "syncing again with nothing changed raises nothing");
            f.Engine.NotifyPathChanged(Path.GetDirectoryName(strms[0])!);
            check(raised.Count == 0, "NotifyPathChanged raises no StrmFilesWritten");
            check(typeof(StrmEngine).GetEvent("PathChanged") == null, "the old PathChanged event no longer exists");
        }

        using (var f = new SeriesFixture())
        {
            var raised = new List<string>();
            f.Engine.StrmFilesWritten += paths => raised.AddRange(paths);
            await f.Have("A", "Show S01E01-02 1080p UKR", 1, 1, 2);
            var strms = Directory.GetFiles(f.SeriesDir, "*.strm", SearchOption.AllDirectories);
            check(strms.Length == 2 && raised.OrderBy(x => x).SequenceEqual(strms.OrderBy(x => x)), "a series torrent raises its episode paths");
        }
    }

    private static void AddTimeVeto(Action<bool, string> check)
    {
        var CI = StringComparer.OrdinalIgnoreCase;
        HashSet<string> Set(params string[] h) => new(h, CI);
        Dictionary<string, int> Stats(params (string Hash, int Stat)[] s) => s.ToDictionary(x => x.Hash, x => x.Stat, CI);
        string? Veto(bool activeAtWrite = true, bool backedOff = false, int probed = 0, HashSet<string>? hashes = null, HashSet<string>? playing = null, Dictionary<string, int>? stats = null, bool statsNull = false, string own = H1)
            => MediaProbeService.AddTimeVeto(own, activeAtWrite, backedOff, probed, hashes ?? Set(H1), playing ?? Set(), statsNull ? null : stats ?? Stats((H1, 3)));

        check(MediaProbeService.MaxAddProbesPerTorrent == 3, "MaxAddProbesPerTorrent is 3");
        check(Veto() == null, "AddTimeVeto: all OK -> no veto");
        check(Veto(backedOff: true) != null, "AddTimeVeto: backed off -> veto");
        check(Veto(probed: 3) != null && Veto(probed: 7) != null, "AddTimeVeto: 3 probed files of the torrent -> veto");
        check(Veto(probed: 2) == null, "AddTimeVeto: 2 probed files -> no veto");
        check(Veto(hashes: Set(H1, H2), playing: Set(H2), stats: Stats((H1, 3), (H2, 3))) != null, "AddTimeVeto: any hash being played -> veto");
        check(Veto(statsNull: true) != null, "AddTimeVeto: stats null -> veto");
        check(Veto(activeAtWrite: false, stats: Stats((H1, 5))) != null, "AddTimeVeto: own torrent closed and not active at write -> veto");
        check(Veto(activeAtWrite: true, stats: Stats((H1, 5))) == null, "AddTimeVeto: own torrent closed but active at write -> allowed");
        check(Veto(activeAtWrite: false, stats: Stats((H1, 2))) == null, "AddTimeVeto: own torrent active now -> allowed");
        check(Veto(hashes: Set(H1, H2), stats: Stats((H1, 3), (H2, 5))) != null, "AddTimeVeto: another version's torrent closed -> veto");
        check(Veto(hashes: Set(H1, H2), stats: Stats((H1, 3), (H2, 3))) == null, "AddTimeVeto: another version's torrent active -> allowed");
        check(Veto(hashes: Set(H1, H2), stats: Stats((H1, 3))) != null, "AddTimeVeto: another version unknown to TorrServer -> veto");
        check(Veto(own: H1.ToUpperInvariant(), hashes: Set(H1, H2.ToUpperInvariant()), stats: Stats((H1, 3), (H2, 3))) == null, "AddTimeVeto: hash case is ignored (own and other)");
        check(Veto(hashes: Set(H1, H2.ToUpperInvariant()), playing: Set(H2), stats: Stats((H1, 3), (H2, 3))) != null, "AddTimeVeto: playing match is case-insensitive");
    }

    private static string Strm(string dir, string name, string hash, int index)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, $"http://ts:8090/stream?link={hash}&index={index}&play\n");
        return path;
    }

    private static void BackfillSelection(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "t2j-hashes-" + Guid.NewGuid().ToString("N"));
        try
        {
            var a = Strm(root, "a.strm", H2.ToUpperInvariant(), 1);
            var b = Strm(root, "b.strm", H3, 2);
            var placeholder = Path.Combine(root, "p.strm"); File.WriteAllText(placeholder, "http://ts:8090/t2j-placeholder?imdb=tt123\n");
            var notStrm = Path.Combine(root, "c.txt"); File.WriteAllText(notStrm, $"http://ts:8090/stream?link={H4}&index=1&play");
            var hashes = MediaProbeService.CollectHashes(H1.ToUpperInvariant(), new[] { a, b, placeholder, notStrm, Path.Combine(root, "missing.strm"), "" });
            check(hashes.SetEquals(new[] { H1, H2, H3 }) && hashes.Contains(H2) && hashes.Contains(H1), "CollectHashes: own + the others' hashes, lowercase; non-.strm, placeholder and missing files ignored");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var none = new HashSet<string>();
        MediaProbeService.Candidate C(string hash, string path, int days, params string[] alt)
            => new(hash, 1, path, t0.AddDays(days), new HashSet<string>(alt.Append(hash)));
        var stats = new Dictionary<string, int> { [H1] = 3, [H2] = 5, [H3] = 5, [H4] = 0, [H5] = 5 };

        var cands = new[] { C(H1, "/m/1.strm", 1), C(H2, "/m/2.strm", 5), C(H3, "/m/3.strm", 3) };
        var (chosen, woken) = MediaProbeService.SelectBackfill(cands, stats, none, 1, 10);
        check(chosen.Select(c => c.Hash).SequenceEqual(new[] { H1, H2 }) && woken.SetEquals(new[] { H2 }), "SelectBackfill: active first (no wake), then the newest inactive within maxTorrents; woken = its hash");
        (chosen, woken) = MediaProbeService.SelectBackfill(cands, stats, none, 0, 10);
        check(chosen.Select(c => c.Hash).SequenceEqual(new[] { H1 }) && woken.Count == 0, "SelectBackfill: maxTorrents=0 -> only all-active candidates");
        (chosen, woken) = MediaProbeService.SelectBackfill(cands, stats, none, 5, 10);
        check(chosen.Select(c => c.Hash).SequenceEqual(new[] { H1, H2, H3 }) && woken.SetEquals(new[] { H2, H3 }), "SelectBackfill: newest inactive torrent before older, both woken with room");

        var alt = new[] { C(H1, "/m/1.strm", 1, H5) };
        (chosen, woken) = MediaProbeService.SelectBackfill(alt, stats, none, 0, 10);
        check(chosen.Count == 0, "SelectBackfill: an inactive alternate-version hash counts as a wake (maxTorrents=0 excludes it)");
        (chosen, woken) = MediaProbeService.SelectBackfill(alt, stats, none, 1, 10);
        check(chosen.Count == 1 && woken.SetEquals(new[] { H5 }), "SelectBackfill: the alternate's inactive hash is the one woken");

        var many = new[] { C(H1, "/m/a.strm", 1), C(H1, "/m/b.strm", 1), C(H4, "/m/c.strm", 2) };
        (chosen, woken) = MediaProbeService.SelectBackfill(many, stats, none, 0, 2);
        check(chosen.Count == 2 && woken.Count == 0, "SelectBackfill: maxFiles caps the total");

        (chosen, _) = MediaProbeService.SelectBackfill(cands, stats, new HashSet<string> { H1 }, 5, 10);
        check(chosen.All(c => c.Hash != H1) && chosen.Count == 2, "SelectBackfill: a torrent being played is excluded");
        (chosen, _) = MediaProbeService.SelectBackfill(new[] { C(H1, "/m/1.strm", 1, H5), C(H3, "/m/3.strm", 1, "9999999999999999999999999999999999999999") }, stats, new HashSet<string> { H5 }, 5, 10);
        check(chosen.Count == 0, "SelectBackfill: any hash of a candidate being played excludes it, and so does a hash unknown to TorrServer");
        (chosen, woken) = MediaProbeService.SelectBackfill(cands, null, none, 5, 10);
        check(chosen.Count == 0 && woken.Count == 0, "SelectBackfill: stats null -> nothing");
    }

    private static void CacheFailures(Action<bool, string> check)
    {
        check(MediaProbeCache.BackoffFor(0) == TimeSpan.Zero && MediaProbeCache.BackoffFor(1) == TimeSpan.FromDays(1) && MediaProbeCache.BackoffFor(2) == TimeSpan.FromDays(3)
            && MediaProbeCache.BackoffFor(3) == TimeSpan.FromDays(7) && MediaProbeCache.BackoffFor(9) == TimeSpan.FromDays(7), "BackoffFor: 0, 1d, 3d, 7d, 7d");

        var dir = Path.Combine(Path.GetTempPath(), "t2j-failures-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var cache = new MediaProbeCache(dir, NullLogger.Instance);
            check(!cache.IsBackedOff(Hash, 1, now), "no failure -> not backed off");
            cache.RecordFailure(Hash, 1, now);
            check(cache.IsBackedOff(Hash, 1, now) && !cache.IsBackedOff(Hash, 2, now), "RecordFailure then IsBackedOff is true (for that file only)");
            check(!cache.IsBackedOff(Hash, 1, now.AddHours(25)), "after one failure, 25 h later -> no longer backed off");
            cache.RecordFailure(Hash, 1, now);
            check(cache.IsBackedOff(Hash, 1, now.AddHours(25)) && !cache.IsBackedOff(Hash, 1, now.AddHours(73)), "after two failures: 25 h still backed off, 73 h not");

            cache.RecordFailure("nothex", 1, now);
            cache.RecordFailure(Hash, -1, now);
            check(!cache.IsBackedOff("nothex", 1, now), "an invalid hash failure is ignored");

            cache.Flush();
            var again = new MediaProbeCache(dir, NullLogger.Instance);
            check(again.IsBackedOff(Hash, 1, now.AddHours(25)) && !again.IsBackedOff(Hash, 1, now.AddHours(73)), "failures survive Flush and a new instance");

            again.Set(Hash, 1, Details());
            check(!again.IsBackedOff(Hash, 1, now) && again.Get(Hash, 1) != null, "Set clears the failure");
            again.Flush();
            check(!new MediaProbeCache(dir, NullLogger.Instance).IsBackedOff(Hash, 1, now), "the cleared failure stays cleared after Flush");

            // Prune
            var other = "fedcba9876543210fedcba9876543210fedcba98";
            var p = new MediaProbeCache(Path.Combine(dir, "prune"), NullLogger.Instance);
            p.Set(Hash, 1, Details()); p.Set(Hash, 2, Details()); p.Set(other, 1, Details());
            p.RecordFailure(other, 5, now); p.RecordFailure(Hash, 7, now);
            var removed = p.Prune(h => h == Hash);
            check(removed == 2 && p.Get(Hash, 1) != null && p.Get(Hash, 2) != null && p.Get(other, 1) == null && p.IsBackedOff(Hash, 7, now) && !p.IsBackedOff(other, 5, now), "Prune removes results and failures of hashes not kept, returns the count, keeps the others");
            p.Flush();
            var pn = new MediaProbeCache(Path.Combine(dir, "prune"), NullLogger.Instance);
            check(pn.Get(other, 1) == null && !pn.IsBackedOff(other, 5, now) && pn.Get(Hash, 1) != null && pn.IsBackedOff(Hash, 7, now), "after Prune and Flush a new instance has only the kept ones");
            check(pn.Prune(_ => true) == 0, "Prune keeping everything removes nothing");

            // Flush only when something changed
            var file = Path.Combine(dir, "prune", "torr2jelly", "media-probe.json");
            var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, old);
            pn.Flush();
            check(File.GetLastWriteTimeUtc(file) == old, "Flush with no changes does not rewrite the file");
            pn.Set(Hash, 3, Details());
            pn.Flush();
            check(File.GetLastWriteTimeUtc(file) != old && new MediaProbeCache(Path.Combine(dir, "prune"), NullLogger.Instance).Get(Hash, 3) != null, "Set then Flush rewrites the file");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void MovieTargets(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "t2j-movie-targets-" + Guid.NewGuid().ToString("N"));
        try
        {
            var real = Path.Combine(root, "Real (2020)"); Directory.CreateDirectory(real);
            var strm = Path.Combine(real, "Film (2020).strm"); File.WriteAllText(strm, "x");
            File.WriteAllText(Path.Combine(real, "Film (2020).mkv"), "x");
            File.WriteAllText(Path.Combine(real, "movie.nfo"), MovieXml);
            check(StreamDetailsNfo.ResolveTargets(strm, false).Count == 0, "a single .strm beside a real .mkv: movie.nfo belongs to the real file -> no target");

            var plain = Path.Combine(root, "Plain (2021)"); Directory.CreateDirectory(plain);
            var strm2 = Path.Combine(plain, "Plain (2021).strm"); File.WriteAllText(strm2, "x");
            File.WriteAllText(Path.Combine(plain, "poster.jpg"), "x");
            File.WriteAllText(Path.Combine(plain, "other.nfo"), MovieXml);
            File.WriteAllText(Path.Combine(plain, "movie.nfo"), MovieXml);
            var t = StreamDetailsNfo.ResolveTargets(strm2, false);
            check(t.Count == 1 && t[0] == Path.Combine(plain, "movie.nfo"), "a single .strm with only non-video files -> movie.nfo");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task NoEventAsync(Action<bool, string> check)
    {
        using (var f = new Fixture())
        {
            var raised = new List<string>();
            f.Engine.StrmFilesWritten += paths => raised.AddRange(paths);

            var created = await f.Engine.CreateMoviePlaceholderAsync("Movies", "Synthetic Film", 2020, "tt0000001", null);
            var placeholders = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories);
            check(created.Folder != null && placeholders.Length == 1 && raised.Count == 0, "a movie placeholder is written without StrmFilesWritten");

            // a torrent whose file list is still empty: the placeholder .strm is written, no event
            var empty = f.ActualTorrent();
            empty.FileStats = new();
            var r = await f.Engine.SyncTorrentAsync(empty, category: "Movies", customTitle: "Another Film 2021", forceCategory: true);
            var strm = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).Where(x => File.ReadAllText(x).Contains("link=" + f.Metadata.Hash)).ToList();
            check(r.Success && strm.Count == 1 && File.ReadAllText(strm[0]).Contains("index=1") && raised.Count == 0, "a sync with an empty file list writes a placeholder .strm (index 1) without StrmFilesWritten");

            // the same hash with a real file list rewrites the .strm: now the event is raised
            var real = f.ActualTorrent();
            var r2 = await f.Engine.SyncTorrentAsync(real, category: "Movies", customTitle: "Another Film 2021", forceCategory: true);
            var after = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).Where(x => File.ReadAllText(x).Contains("link=" + f.Metadata.Hash)).ToList();
            check(r2.Success && after.Count == 1 && File.ReadAllText(after[0]).Contains("index=17") && raised.Count == 1 && raised[0] == after[0], "the sync with the real file list rewrites the .strm and raises StrmFilesWritten with its path");

            // IsPathInsideCategoryRoots
            check(f.Engine.IsPathInsideCategoryRoots(after[0]), "IsPathInsideCategoryRoots: a .strm in a category folder");
            var outside = Path.Combine(f.Root, "media", "other-library", "Film (2020)", "Film (2020).strm");
            var sibling = Path.Combine(Path.GetTempPath(), "t2j-outside-" + Guid.NewGuid().ToString("N"), "Film.strm");
            check(!f.Engine.IsPathInsideCategoryRoots(outside) && !f.Engine.IsPathInsideCategoryRoots(sibling), "IsPathInsideCategoryRoots: false in the library root outside a category and in a sibling dir");
            check(!f.Engine.IsPathInsideCategoryRoots(Path.Combine("movies", "Film (2020)", "Film (2020).strm")), "IsPathInsideCategoryRoots: false for a relative path");
            check(!f.Engine.IsPathInsideCategoryRoots("") && !f.Engine.IsPathInsideCategoryRoots(null!), "IsPathInsideCategoryRoots: false for empty and null");
        }

        using (var f = new SeriesFixture())
        {
            var raised = new List<string>();
            f.Engine.StrmFilesWritten += paths => raised.AddRange(paths);
            var created = await f.Engine.CreateSeriesPlaceholderAsync("Shows", "Synthetic Show", 2022, "tt0000002", null, null);
            var strms = Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories).Where(x => File.ReadAllText(x).Contains(StrmEngine.PlaceholderMarker)).ToList();
            check(created.Folder != null && strms.Count >= 1 && raised.Count == 0, "a series placeholder is written without StrmFilesWritten");
        }
    }
}
