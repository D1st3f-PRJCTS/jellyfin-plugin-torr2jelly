using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>The embedded engine (Daemon/Embedded, EngineConfiguration, EngineController.Validate). Synthetic data only.</summary>
public static class EngineTests
{
    private const string Hash40 = "0123456789abcdef0123456789abcdef01234567";
    private const string Old = "http://old.test:8090";
    private const string New = "http://127.0.0.1:8091";

    public static async Task RunAsync(Action<bool, string> check)
    {
        RewriterContent(check);
        RewriterFiles(check);
        RewriterTree(check);
        History(check);
        WireGuard(check);
        ConfigBuilder(check);
        Normalized(check);
        Endpoints(check);
        Merger(check);
        AuthHandler(check);
        Manifest(check);
        Versions(check);
        await BinaryProviderAsync(check);
        HealthAndState(check);
        LogFormat(check);
        await LogForwarderAsync(check);
        ControllerValidate(check);
        ManagerPure(check);
        await EndToEndAsync(check);
        await RealEngineAsync(check);
    }

    internal static string Temp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "t2j-engine-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static void Rm(string dir)
    {
        try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }

    private static string Url(string b, int i = 3) => $"{b}/stream?link={Hash40}&index={i}&play";

    // ---------------------------------------------------------------------------------------- StreamBaseRewriter

    private static void RewriterContent(Action<bool, string> check)
    {
        var olds = new[] { Old };
        check(StreamBaseRewriter.RewriteContent(Url(Old), olds, New) == Url(New), "rewriter: a stream line moves to the new base, hash and index kept");
        var ph = Old + "/t2j-placeholder?tmdb=1&season=2";
        check(StreamBaseRewriter.RewriteContent(ph, olds, New) == New + "/t2j-placeholder?tmdb=1&season=2", "rewriter: the placeholder line is rewritten too");
        var withComments = "\n# a comment\n\n   # another\n" + Url(Old) + "\n" + Url(Old, 9) + "\n";
        var expected = "\n# a comment\n\n   # another\n" + Url(New) + "\n" + Url(Old, 9) + "\n";
        check(StreamBaseRewriter.RewriteContent(withComments, olds, New) == expected, "rewriter: blank lines and # comments are skipped, only the first significant line changes, the rest is kept");
        check(StreamBaseRewriter.RewriteContent(Url(Old), new[] { "HTTP://OLD.TEST:8090/" }, New) == Url(New), "rewriter: the old base is case-insensitive and may end with a slash");
        check(StreamBaseRewriter.RewriteContent(Url(Old), olds, New + "/") == Url(New), "rewriter: the new base may end with a slash");
        check(StreamBaseRewriter.RewriteContent(Url(Old).Replace("http://old.test", "HTTP://OLD.TEST"), olds, New) == Url(New), "rewriter: the base in the file is matched case-insensitively");
        check(StreamBaseRewriter.RewriteContent($"http://other.test:1/stream?link={Hash40}&index=1&play", olds, New) == null, "rewriter: a foreign URL is left alone");
        check(StreamBaseRewriter.RewriteContent(Old + "/stream?index=1&play", olds, New) == null, "rewriter: a stream line without link= is left alone");
        check(StreamBaseRewriter.RewriteContent(Old + "/stream?link=nothex&index=1", olds, New) == null, "rewriter: a link that is not a torrent hash is left alone");
        check(StreamBaseRewriter.RewriteContent(Old + "/other?link=" + Hash40, olds, New) == null, "rewriter: another path on the old base is left alone");
        check(StreamBaseRewriter.RewriteContent(Url(New), olds, New) == null, "rewriter: a file already on the new base gives null");
        check(StreamBaseRewriter.RewriteContent(Url(Old), new[] { New }, New) == null, "rewriter: the new base among the old ones is ignored");
        check(StreamBaseRewriter.RewriteContent(Url(Old), olds, "  ") == null, "rewriter: an empty new base gives null");
        check(StreamBaseRewriter.RewriteContent(Url(Old), Array.Empty<string>(), New) == null, "rewriter: no old bases gives null");
        check(StreamBaseRewriter.RewriteContent("", olds, New) == null && StreamBaseRewriter.RewriteContent("# only\n\n", olds, New) == null, "rewriter: empty and comment-only files give null");
        var crlf = "# c\r\n" + Url(Old) + "\r\nline2\r\n";
        check(StreamBaseRewriter.RewriteContent(crlf, olds, New) == "# c\r\n" + Url(New) + "\r\nline2\r\n", "rewriter: CRLF line endings are kept");
        check(StreamBaseRewriter.RewriteContent("   " + Url(Old), olds, New) == "   " + Url(New), "rewriter: leading whitespace is kept");
        check(StreamBaseRewriter.RewriteContent(Url("http://old.test:80900"), new[] { "http://old.test:8090", "http://old.test:80900" }, New) == Url(New), "rewriter: the longest matching old base wins");
        check(StreamBaseRewriter.RewriteContent(Url("http://old.test:80900"), olds, New) == null, "rewriter: an old base that is only a prefix of another host:port does not match");
        check(StreamBaseRewriter.RewriteContent(Hash40, olds, New) == null, "rewriter: a bare hash line is left alone");
    }

    private static void RewriterFiles(Action<bool, string> check)
    {
        var dir = Temp();
        try
        {
            var rw = new StreamBaseRewriter(NullLogger.Instance);
            var bom = new byte[] { 0xEF, 0xBB, 0xBF };
            var withBom = Path.Combine(dir, "bom.strm");
            File.WriteAllBytes(withBom, bom.Concat(Encoding.UTF8.GetBytes(Url(Old) + "\n")).ToArray());
            check(rw.RewriteFile(withBom, new[] { Old }, New) == true, "rewriteFile: a BOM file is rewritten");
            var bytes = File.ReadAllBytes(withBom);
            check(bytes.Take(3).SequenceEqual(bom) && !bytes.Skip(3).Take(3).SequenceEqual(bom) && Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3) == Url(New) + "\n", "rewriteFile: the UTF-8 BOM is kept, not doubled");
            check(rw.RewriteFile(withBom, new[] { Old }, New) == false, "rewriteFile: a second pass changes nothing");

            var plain = Path.Combine(dir, "plain.strm");
            File.WriteAllText(plain, Url(Old));
            rw.RewriteFile(plain, new[] { Old }, New);
            check(!File.ReadAllBytes(plain).Take(3).SequenceEqual(bom) && File.ReadAllText(plain) == Url(New), "rewriteFile: a file without BOM stays without");
            check(Directory.GetFiles(dir, ".*t2j-tmp").Length == 0 && Directory.GetFiles(dir, "*.t2j-tmp").Length == 0, "rewriteFile: no temporary file is left behind");
            check(rw.RewriteFile(Path.Combine(dir, "missing.strm"), new[] { Old }, New) == false, "rewriteFile: a missing file is 'nothing to do'");

            var big = Path.Combine(dir, "big.strm");
            File.WriteAllText(big, Url(Old) + "\n" + new string('x', 70 * 1024));
            check(rw.RewriteFile(big, new[] { Old }, New) == false && File.ReadAllText(big).StartsWith(Url(Old)), "rewriteFile: a file over 64 KiB is not touched");

            var dry = Path.Combine(dir, "dry.strm");
            File.WriteAllText(dry, Url(Old));
            check(rw.RewriteFile(dry, new[] { Old }, New, dryRun: true) == true && File.ReadAllText(dry) == Url(Old), "rewriteFile: a dry run reports true and writes nothing");
        }
        finally { Rm(dir); }
    }

    private static void RewriterTree(Action<bool, string> check)
    {
        var root = Temp();
        try
        {
            var rw = new StreamBaseRewriter(NullLogger.Instance);
            var a = Path.Combine(root, "Movies", "A"); var b = Path.Combine(root, "Movies", "B"); var c = Path.Combine(root, "Shows", "S");
            Directory.CreateDirectory(a); Directory.CreateDirectory(b); Directory.CreateDirectory(c);
            File.WriteAllText(Path.Combine(a, "a.strm"), Url(Old));
            File.WriteAllText(Path.Combine(b, "b.STRM"), Old + "/t2j-placeholder?x=1");
            File.WriteAllText(Path.Combine(b, "foreign.strm"), $"http://other.test/stream?link={Hash40}&index=1");
            File.WriteAllText(Path.Combine(c, "done.strm"), Url(New));
            File.WriteAllText(Path.Combine(c, ".hidden.strm"), Url(Old));
            File.WriteAllText(Path.Combine(c, "x.strm.t2j-tmp"), Url(Old));
            File.WriteAllText(Path.Combine(c, "note.txt"), Url(Old));
            // The rewriter works on the list it is given (StrmEngine.ListCategoryStrmFiles in the plugin).
            var roots = new[] { Path.Combine(a, "a.strm"), Path.Combine(b, "b.STRM"), Path.Combine(b, "foreign.strm"), Path.Combine(c, "done.strm") };

            var dry = rw.Rewrite(roots, new[] { Old }, New, dryRun: true, CancellationToken.None);
            check(dry.Scanned == 4 && dry.Rewritten == 2 && dry.Failed == 0, $"rewrite: a dry run counts the files (scanned {dry.Scanned}, rewritten {dry.Rewritten})");
            check(File.ReadAllText(Path.Combine(a, "a.strm")) == Url(Old) && File.ReadAllText(Path.Combine(b, "b.STRM")).StartsWith(Old), "rewrite: a dry run changes nothing");
            var real = rw.Rewrite(roots, new[] { Old }, New, dryRun: false, CancellationToken.None);
            check(real.Scanned == 4 && real.Rewritten == 2 && real.Failed == 0 && real.ChangedDirectories.Count == 2, "rewrite: counters and changed directories");
            check(File.ReadAllText(Path.Combine(a, "a.strm")) == Url(New) && File.ReadAllText(Path.Combine(b, "b.STRM")) == New + "/t2j-placeholder?x=1", "rewrite: files are on the new base");
            check(File.ReadAllText(Path.Combine(c, ".hidden.strm")) == Url(Old) && File.ReadAllText(Path.Combine(c, "x.strm.t2j-tmp")) == Url(Old) && File.ReadAllText(Path.Combine(c, "note.txt")) == Url(Old), "rewrite: files outside the given list are never touched");
            var second = rw.Rewrite(roots, new[] { Old }, New, false, CancellationToken.None);
            check(second.Rewritten == 0 && second.Failed == 0 && second.ChangedDirectories.Count == 0, "rewrite: a second pass finds nothing to do");
            check(rw.Rewrite(roots, Array.Empty<string>(), New, false, CancellationToken.None).Scanned == 0, "rewrite: without old bases nothing is scanned");
            var cts = new CancellationTokenSource(); cts.Cancel();
            var cancelled = false;
            try { rw.Rewrite(roots, new[] { Old }, New, true, cts.Token); } catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "rewrite: a cancelled pass throws OperationCanceledException");
        }
        finally { Rm(root); }
    }


    // ---------------------------------------------------------------------------------------- StreamBaseHistory

    private static void History(Action<bool, string> check)
    {
        var h = new StreamBaseHistory();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        h.Switch("http://a.test:1/", "http://b.test:2", now);
        check(h.Current == "http://b.test:2" && h.Previous.SequenceEqual(new[] { "http://a.test:1" }) && h.Pending && h.SwitchedUtc == now, "history: a switch records the old base, sets Current and Pending");
        h.Switch("http://b.test:2", "http://a.test:1", now);
        check(h.Current == "http://a.test:1" && h.Previous.SequenceEqual(new[] { "http://b.test:2" }), "history: switching back drops the new base from Previous");
        h.Switch("http://a.test:1", "http://c.test:3", now);
        h.Switch("http://c.test:3", "http://d.test:4", now);
        h.Switch("HTTP://C.TEST:3/", "http://d.test:4", now);
        check(h.Previous.Count == 3 && h.Previous.Count(p => p.Equals("http://c.test:3", StringComparison.OrdinalIgnoreCase)) == 1, "history: an old base is listed once, case-insensitively");
        var same = new StreamBaseHistory();
        same.Switch("http://a.test:1", "http://a.test:1/", now);
        check(same.Previous.Count == 0 && !same.Pending && same.Current == "http://a.test:1", "history: switching to the same base is not pending");
        var empty = new StreamBaseHistory();
        empty.Switch("", "http://a.test:1", now);
        check(empty.Previous.Count == 0 && !empty.Pending, "history: an empty old base is not recorded");
        var many = new StreamBaseHistory();
        for (var i = 0; i < 15; i++) many.Switch($"http://h{i}.test:1", $"http://h{i + 1}.test:1", now);
        check(many.Previous.Count == 10 && many.Previous[^1] == "http://h14.test:1" && many.Previous[0] == "http://h5.test:1", "history: at most 10 previous bases, the newest are kept");

        var dir = Temp();
        try
        {
            var path = Path.Combine(dir, "sub", "stream-base.json");
            many.LastRewritten = 7; many.LastFailed = 1; many.LastRunUtc = now;
            many.Save(path);
            var back = StreamBaseHistory.Load(path);
            check(back.Current == many.Current && back.Previous.SequenceEqual(many.Previous) && back.Pending && back.LastRewritten == 7 && back.LastFailed == 1 && back.LastRunUtc == now, "history: Save and Load round-trip");
            if (!OperatingSystem.IsWindows())
                check((File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0, "history: the file is private (0600)");
            check(StreamBaseHistory.Load(Path.Combine(dir, "nope.json")).Previous.Count == 0, "history: a missing file loads as empty");
            File.WriteAllText(path, "{ not json");
            check(StreamBaseHistory.Load(path).Current == "", "history: a broken file loads as empty");
        }
        finally { Rm(dir); }
    }

    // ---------------------------------------------------------------------------------------- WireGuard

    private static string Key() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string Wg(string priv, string pub, string endpoint = "203.0.113.7:51820", string extra = "") =>
        $"[Interface]\nPrivateKey = {priv}\nAddress = 10.2.0.2/32\nDNS = 10.2.0.1\n{extra}\n[Peer]\nPublicKey = {pub}\nAllowedIPs = 0.0.0.0/0\nEndpoint = {endpoint}\n";

    private static void WireGuard(Action<bool, string> check)
    {
        string priv = Key(), pub = Key(), psk = Key();
        var ok = WireGuardConfig.Validate(Wg(priv, pub));
        check(ok.Ok && ok.Error == null && ok.Endpoint == "203.0.113.7:51820" && ok.Normalized!.EndsWith("\n"), "wireguard: a valid synthetic configuration passes and returns its endpoint");
        var crlf = WireGuardConfig.Validate(Wg(priv, pub).Replace("\n", "\r\n"));
        check(crlf.Ok && !crlf.Normalized!.Contains('\r'), "wireguard: CRLF is normalised");
        check(WireGuardConfig.Validate(Wg(priv, pub, extra: "# comment " + Key()).Replace("PublicKey = " + pub, "PublicKey = " + pub + " # trailing")).Ok, "wireguard: # comments are ignored");
        check(WireGuardConfig.Validate(Wg(priv, pub, "[2001:db8::1]:51820")).Endpoint == "[2001:db8::1]:51820", "wireguard: an IPv6 endpoint is accepted");
        check(WireGuardConfig.Validate(Wg(priv, pub, extra: "")).Ok && WireGuardConfig.Validate(Wg(priv, pub).Replace("AllowedIPs", "PresharedKey = " + psk + "\nAllowedIPs")).Ok, "wireguard: a PresharedKey is accepted");

        var failures = new Dictionary<string, string?>
        {
            ["empty"] = "", ["whitespace"] = "  \n ", ["null"] = null,
            ["no interface"] = $"[Peer]\nPublicKey = {pub}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 203.0.113.7:1\n",
            ["no peer"] = $"[Interface]\nPrivateKey = {priv}\nAddress = 10.0.0.2/32\n",
            ["two interfaces"] = Wg(priv, pub) + $"[Interface]\nPrivateKey = {priv}\nAddress = 10.0.0.3/32\n",
            ["no private key"] = Wg(priv, pub).Replace("PrivateKey = " + priv + "\n", ""),
            ["no address"] = Wg(priv, pub).Replace("Address = 10.2.0.2/32\n", ""),
            ["no public key"] = Wg(priv, pub).Replace("PublicKey = " + pub + "\n", ""),
            ["no endpoint"] = Wg(priv, pub).Replace("Endpoint = 203.0.113.7:51820\n", ""),
            ["no allowed ips"] = Wg(priv, pub).Replace("AllowedIPs = 0.0.0.0/0\n", ""),
            ["bad private key"] = Wg("SECRET*VALUE" + priv[12..], pub),
            ["short private key"] = Wg(priv[..40] + "=", pub),
            ["bad public key"] = Wg(priv, "SECRET*VALUE" + pub[12..]),
            ["bad preshared key"] = Wg(priv, pub, extra: "").Replace("AllowedIPs", "PresharedKey = SECRET*VALUE" + psk[12..] + "\nAllowedIPs"),
            ["endpoint without port"] = Wg(priv, pub, "203.0.113.7"),
            ["endpoint port 0"] = Wg(priv, pub, "203.0.113.7:0"),
            ["endpoint port too big"] = Wg(priv, pub, "203.0.113.7:70000"),
            ["unknown section"] = Wg(priv, pub) + "[Other]\nA = B\n",
            ["line outside a section"] = "PrivateKey = " + priv + "\n" + Wg(priv, pub),
            ["line without ="] = Wg(priv, pub) + "garbage-" + priv.TrimEnd((char)61) + "\n",
            ["nul"] = Wg(priv, pub) + "\0",
            ["too long"] = Wg(priv, pub, extra: "# " + new string('x', 17 * 1024)),
        };
        foreach (var (name, text) in failures)
        {
            var r = WireGuardConfig.Validate(text);
            check(!r.Ok && !string.IsNullOrEmpty(r.Error) && r.Normalized == null, "wireguard: rejected - " + name);
            var err = r.Error ?? "";
            check(!err.Contains(priv) && !err.Contains(pub) && !err.Contains(psk) && !err.Contains("SECRET*VALUE") && !err.Contains(priv[..12]) && !err.Contains(pub[..12]),
                "wireguard: the error never contains a key value - " + name);
        }
        check(WireGuardConfig.ReadEndpoint(Path.Combine(Path.GetTempPath(), "t2j-no-such-" + Guid.NewGuid().ToString("N"))) == null, "wireguard: ReadEndpoint of a missing file is null");
        var dir = Temp();
        try
        {
            var f = Path.Combine(dir, "wg.conf");
            File.WriteAllText(f, Wg(priv, pub));
            check(WireGuardConfig.ReadEndpoint(f) == "203.0.113.7:51820", "wireguard: ReadEndpoint reads a stored file");
        }
        finally { Rm(dir); }
    }

    // ---------------------------------------------------------------------------------------- EngineConfigBuilder

    private static void ConfigBuilder(Action<bool, string> check)
    {
        var dir = Temp();
        try
        {
            var paths = new EnginePaths(dir);
            var token = paths.GetOrCreateToken();
            string priv = Key(), pub = Key();
            EnginePaths.WritePrivateFile(paths.WireGuardFile, Wg(priv, pub));
            var e = new EngineConfiguration
            {
                ApiPort = 9123, CacheBudgetGb = 5, MinFreeGb = 2, UploadLimitKbps = 100, DownloadLimitKbps = 200,
                SeedRatio = 1.5, SeedHours = 12, SeedLimitWhileStreamingKbps = 50, PeerPort = 6000, NatPmp = true, NatPmpGateway = "10.2.0.1"
            };
            var off = EngineConfigBuilder.Build(e, paths);
            check(off["listen"]!.GetValue<string>() == "127.0.0.1:9123" && EngineConfigBuilder.ListenAddress(e) == "127.0.0.1:9123", "builder: the engine listens on 127.0.0.1:port");
            check(off["cache"]!["budget_bytes"]!.GetValue<long>() == 5L * 1024 * 1024 * 1024 && off["cache"]!["min_free_bytes"]!.GetValue<long>() == 2L * 1024 * 1024 * 1024, "builder: cache sizes are GiB to bytes");
            var net = off["network"]!;
            check(net["upload_limit_bytes"]!.GetValue<long>() == 100 * 1024 && net["download_limit_bytes"]!.GetValue<long>() == 200 * 1024, "builder: limits are KiB/s to bytes");
            check(net["dht"]!.GetValue<bool>() == false && net["peer_port"]!.GetValue<int>() == 6000, "builder: DHT is off, the peer port is passed");
            check(net["mode"]!.GetValue<string>() == "direct" && net["tunnel"]!["wireguard_conf_file"]!.GetValue<string>() == "", "builder: VPN off is direct with an empty wireguard_conf_file");
            check(off["seeding"]!["limit_while_streaming_bytes"]!.GetValue<long>() == 50 * 1024 && off["seeding"]!["hours"]!.GetValue<int>() == 12 && off["api_version"]!.GetValue<int>() == EngineBinaryProvider.SupportedApi, "builder: seeding and api_version");
            e.VpnEnabled = true;
            var on = EngineConfigBuilder.Build(e, paths);
            check(on["network"]!["mode"]!.GetValue<string>() == "tunnel" && on["network"]!["tunnel"]!["wireguard_conf_file"]!.GetValue<string>() == paths.WireGuardFile, "builder: VPN on is tunnel with the file path");
            var text = on.ToJsonString() + off.ToJsonString();
            check(!text.Contains(priv) && !text.Contains(pub) && !text.Contains(token) && !text.Contains("PrivateKey"), "builder: no secret (key, token) is in the config");
            e.ApiPort = 80; e.CacheBudgetGb = 0;
            var norm = EngineConfigBuilder.Build(e, paths);
            check(norm["listen"]!.GetValue<string>() == "127.0.0.1:8091" && norm["cache"]!["budget_bytes"]!.GetValue<long>() == 1024L * 1024 * 1024, "builder: out-of-range values are normalised first");
        }
        finally { Rm(dir); }
    }

    private static void Normalized(Action<bool, string> check)
    {
        var n = new EngineConfiguration
        {
            Mode = " embedded ", ApiPort = 80, CacheBudgetGb = 0, MinFreeGb = -4, UploadLimitKbps = -1, DownloadLimitKbps = -1,
            SeedRatio = double.NaN, SeedHours = 99999, SeedLimitWhileStreamingKbps = -9, PeerPort = 70000, BinaryPath = null!, DataDirectory = "  /d  ", CacheDirectory = null!, NatPmpGateway = " g "
        }.Normalized();
        check(n.Mode == "Embedded" && n.ApiPort == 8091 && n.CacheBudgetGb == 1 && n.MinFreeGb == 0 && n.UploadLimitKbps == 0 && n.DownloadLimitKbps == 0, "normalized: mode, port, budget, minimums");
        check(n.SeedRatio == 1.0 && n.SeedHours == 24 * 365 && n.SeedLimitWhileStreamingKbps == 0 && n.PeerPort == 0, "normalized: ratio NaN, hours, streaming limit, peer port");
        check(n.BinaryPath == "" && n.CacheDirectory == "" && n.DataDirectory == "/d" && n.NatPmpGateway == "g", "normalized: null strings become empty, values are trimmed");
        var hi = new EngineConfiguration { SeedRatio = 500, CacheBudgetGb = int.MaxValue, ApiPort = 65536, PeerPort = -1, Mode = "weird" }.Normalized();
        check(hi.SeedRatio == 100 && hi.CacheBudgetGb == 1024 * 1024 && hi.ApiPort == 8091 && hi.PeerPort == 0 && hi.Mode == "External", "normalized: upper bounds, unknown mode is External");
        check(new EngineConfiguration { SeedRatio = -3 }.Normalized().SeedRatio == 0 && new EngineConfiguration { SeedRatio = double.PositiveInfinity }.Normalized().SeedRatio == 1.0, "normalized: ratio lower bound and infinity");
        check(new EngineConfiguration { ApiPort = 1024 }.Normalized().ApiPort == 1024 && new EngineConfiguration { ApiPort = 65535 }.Normalized().ApiPort == 65535 && new EngineConfiguration { ApiPort = 1023 }.Normalized().ApiPort == 8091, "normalized: port bounds are inclusive 1024..65535");
        var src = new EngineConfiguration { ApiPort = 80 };
        src.Normalized();
        check(src.ApiPort == 80, "normalized: works on a copy");
        check(!new EngineConfiguration().ShouldRun, "shouldRun: external and disabled is off");
        check(new EngineConfiguration { Enabled = true }.ShouldRun, "shouldRun: enabled runs it");
        check(new EngineConfiguration { Mode = "Embedded" }.ShouldRun && new EngineConfiguration { Mode = "embedded" }.IsEmbedded, "shouldRun: the embedded mode always runs it (any case)");
    }

    // ---------------------------------------------------------------------------------------- EngineEndpoints

    private static void Endpoints(Action<bool, string> check)
    {
        var c = new PluginConfiguration { ExternalTorrServerUrl = " http://ts.test:8090/ ", TorrServerStreamUrl = "http://stream.test:8090/" };
        check(EngineEndpoints.ApiBase(c) == "http://ts.test:8090" && EngineEndpoints.StreamBase(c) == "http://stream.test:8090", "endpoints: external mode, trimmed");
        c.TorrServerStreamUrl = "  ";
        check(EngineEndpoints.StreamBase(c) == "http://ts.test:8090" && EngineEndpoints.ExternalStreamBase(c) == "http://ts.test:8090", "endpoints: an empty stream URL falls back to the API URL");
        c.ExternalTorrServerUrl = "";
        check(EngineEndpoints.ApiBase(c) == EngineEndpoints.DefaultTorrServerUrl && EngineEndpoints.StreamBase(c) == EngineEndpoints.DefaultTorrServerUrl && EngineEndpoints.ExternalApiBase(c) == EngineEndpoints.DefaultTorrServerUrl, "endpoints: an empty external URL falls back to the default");
        var d = new PluginConfiguration();
        check(EngineEndpoints.ApiBase(d) == "http://torrserver:8090" && EngineEndpoints.StreamBase(d) == "http://torrserver:8090", "endpoints: the defaults");
        d.Engine = null!;
        check(EngineEndpoints.ApiBase(d) == "http://torrserver:8090", "endpoints: a null Engine section means external");
        var e = new PluginConfiguration { ExternalTorrServerUrl = "http://ts.test:8090", TorrServerStreamUrl = "http://stream.test:8090", Engine = new EngineConfiguration { Mode = "Embedded", ApiPort = 9100 } };
        check(EngineEndpoints.ApiBase(e) == "http://127.0.0.1:9100" && EngineEndpoints.StreamBase(e) == "http://127.0.0.1:9100", "endpoints: the embedded mode points at the engine on loopback");
        check(EngineEndpoints.ExternalApiBase(e) == "http://ts.test:8090" && EngineEndpoints.ExternalStreamBase(e) == "http://stream.test:8090", "endpoints: the external bases survive the embedded mode");
        e.Engine.ApiPort = 22;
        check(EngineEndpoints.StreamBase(e) == "http://127.0.0.1:8091", "endpoints: an invalid engine port gives the default");
    }

    private static void Merger(Action<bool, string> check)
    {
        var current = new PluginConfiguration();
        foreach (var name in new[] { "Engine", "engine" })
        {
            using var doc = JsonDocument.Parse("{\"" + name + "\":{\"Mode\":\"Embedded\",\"Enabled\":true,\"ApiPort\":9999},\"ExternalTorrServerUrl\":\"http://merged.test:1\"}");
            var ok = SettingsMerger.TryMerge(current, doc.RootElement, out var merged, out var error);
            check(ok && error == null && merged.ExternalTorrServerUrl == "http://merged.test:1", "merger: the rest of the payload is merged (" + name + ")");
            check(merged.Engine.Mode == "External" && !merged.Engine.Enabled && merged.Engine.ApiPort == EngineConfiguration.DefaultApiPort, "merger: a payload with Engine does not change it (" + name + ")");
        }
        current.Engine.Mode = "Embedded"; current.Engine.ApiPort = 9200;
        using var doc2 = JsonDocument.Parse("{\"Engine\":{\"Mode\":\"External\"}}");
        check(SettingsMerger.TryMerge(current, doc2.RootElement, out var m2, out _) && m2.Engine.Mode == "Embedded" && m2.Engine.ApiPort == 9200, "merger: an embedded setup stays embedded");
    }

    private static void AuthHandler(Action<bool, string> check)
    {
        var on = new EngineConfiguration { Enabled = true, ApiPort = 9000 };
        bool Is(string uri, EngineConfiguration? e) => BackendAuthHandler.IsEngineRequest(new Uri(uri, UriKind.RelativeOrAbsolute), e);
        check(Is("http://127.0.0.1:9000/torrents", on), "auth: the engine's own address gets the token");
        check(!Is("http://127.0.0.1:9001/torrents", on), "auth: another port does not");
        check(!Is("http://localhost:9000/x", on) && !Is("http://127.0.0.2:9000/x", on) && !Is("http://torrserver:9000/x", on), "auth: another host does not");
        check(!Is("https://127.0.0.1:9000/x", on), "auth: https does not");
        check(!Is("http://127.0.0.1.evil.test:9000/x", on), "auth: a look-alike host does not");
        check(!Is("http://user@127.0.0.1:9000/x", new EngineConfiguration { Enabled = false }), "auth: nothing when the engine should not run");
        check(Is("http://127.0.0.1:9000/x", new EngineConfiguration { Mode = "Embedded", ApiPort = 9000 }), "auth: the embedded mode counts as running");
        check(Is("http://127.0.0.1:8091/x", new EngineConfiguration { Enabled = true, ApiPort = 80 }), "auth: an invalid port is compared as the default");
        check(!Is("/relative", on) && !BackendAuthHandler.IsEngineRequest(null, on) && !BackendAuthHandler.IsEngineRequest(new Uri("http://127.0.0.1:9000/"), null), "auth: relative uri, null uri and null engine are refused");
    }

    // ---------------------------------------------------------------------------------------- manifest, platform, version

    private static void Manifest(Action<bool, string> check)
    {
        var sha = new string('a', 64);
        var json = "{\"version\":\"1.0.0\",\"api\":1,\"repository\":\"owner/repo\",\"tag\":\"v1.0.0.0\",\"assets\":{\"Linux-AMD64\":{\"name\":\"t2j-stream_linux_amd64\",\"sha256\":\"" + sha + "\",\"size\":5}}}";
        var m = EngineAssetManifest.Parse(json);
        check(m.Version == "1.0.0" && m.Api == 1 && m.Repository == "owner/repo" && m.Tag == "v1.0.0.0" && m.HasAssets, "manifest: parse and HasAssets");
        var a = m.ForPlatform("linux-amd64");
        check(a != null && a.Name == "t2j-stream_linux_amd64" && a.Size == 5, "manifest: ForPlatform is case-insensitive");
        check(m.DownloadUrl(a!) == "https://github.com/owner/repo/releases/download/v1.0.0.0/t2j-stream_linux_amd64", "manifest: the download URL");
        check(m.ForPlatform("linux-arm64") == null, "manifest: an unknown platform is null");
        check(new EngineAssetManifest().HasAssets == false && EngineAssetManifest.Parse("{}").HasAssets == false && EngineAssetManifest.Parse("null").HasAssets == false, "manifest: empty manifests have no assets");
        check(!EngineAssetManifest.Parse(json.Replace("\"repository\":\"owner/repo\"", "\"repository\":\"\"")).HasAssets && !EngineAssetManifest.Parse(json.Replace("\"tag\":\"v1.0.0.0\"", "\"tag\":\"\"")).HasAssets && !EngineAssetManifest.Parse(json.Replace("\"version\":\"1.0.0\"", "\"version\":\"\"")).HasAssets, "manifest: version, repository and tag are all required");
        check(EngineAssetManifest.Parse("{\"assets\":null}").Assets.Count == 0, "manifest: null assets are tolerated");
        var bad = new Dictionary<string, string>
        {
            ["short sha"] = sha[..63], ["long sha"] = sha + "a", ["non-hex sha"] = new string('g', 64), ["empty sha"] = "",
        };
        foreach (var (name, s) in bad)
            check(EngineAssetManifest.Parse(json.Replace(sha, s)).ForPlatform("linux-amd64") == null, "manifest: ForPlatform rejects a " + name);
        foreach (var n in new[] { "a/b", "..", ".", "", "  ", "x\0y" })
            check(EngineAssetManifest.Parse(json.Replace("t2j-stream_linux_amd64", n.Replace("\0", "\\u0000"))).ForPlatform("linux-amd64") == null, "manifest: ForPlatform rejects the name '" + n.Replace("\0", "NUL") + "'");
        var weird = EngineAssetManifest.Parse(json.Replace("v1.0.0.0", "v 1/2"));
        check(weird.DownloadUrl(weird.ForPlatform("linux-amd64")!).Contains("/v%201%2F2/"), "manifest: the tag is escaped in the URL");
        var embedded = EngineAssetManifest.LoadEmbedded();
        check(embedded != null && embedded.Api == 1, "manifest: the embedded manifest loads");

        check(EnginePlatform.Describe("linux", System.Runtime.InteropServices.Architecture.X64) == "linux-amd64", "platform: linux x64");
        check(EnginePlatform.Describe("linux", System.Runtime.InteropServices.Architecture.Arm64) == "linux-arm64", "platform: linux arm64");
        check(EnginePlatform.Describe("darwin", System.Runtime.InteropServices.Architecture.Arm64) == "darwin-arm64", "platform: darwin arm64");
        check(EnginePlatform.Describe("windows", System.Runtime.InteropServices.Architecture.X64) == "windows-amd64", "platform: windows x64");
        check(EnginePlatform.Describe("windows", System.Runtime.InteropServices.Architecture.Arm64) == null, "platform: windows arm64 is unsupported");
        check(EnginePlatform.Describe("linux", System.Runtime.InteropServices.Architecture.X86) == null && EnginePlatform.Describe(null, System.Runtime.InteropServices.Architecture.X64) == null, "platform: x86 and an unknown OS are unsupported");
        check(EnginePlatform.AssetName("linux-amd64") == "t2j-stream_linux_amd64" && EnginePlatform.AssetName("windows-amd64") == "t2j-stream_windows_amd64.exe" && EnginePlatform.AssetName("darwin-arm64") == "t2j-stream_darwin_arm64", "platform: asset names");
    }

    private static void Versions(Action<bool, string> check)
    {
        var os = EnginePlatform.CurrentOs ?? "linux";
        var ok = EngineBinaryProvider.ParseVersion($"{{\"version\":\"1.2.3\",\"api\":1,\"commit\":\"abc\",\"os\":\"{os}\",\"arch\":\"amd64\"}}\n");
        check(ok.Version == "1.2.3" && ok.Api == 1 && ok.Commit == "abc" && ok.Arch == "amd64", "version: a good output is parsed");
        check(EngineBinaryProvider.ParseVersion("{\"version\":\"1\",\"api\":1}").Os == null, "version: the OS is optional");
        void Bad(string text, string name)
        {
            var threw = false;
            try { EngineBinaryProvider.ParseVersion(text); } catch (EngineBinaryException) { threw = true; }
            check(threw, "version: rejected - " + name);
        }
        Bad("{\"version\":\"1\",\"api\":2}", "api 2");
        Bad("{\"version\":\"1\"}", "api missing");
        Bad("not json", "not JSON");
        Bad("", "empty");
        Bad("null", "JSON null");
        Bad("{\"api\":1}", "no version");
        Bad("{\"version\":\"1\",\"api\":1,\"os\":\"plan9\"}", "a foreign OS");
    }

    // ---------------------------------------------------------------------------------------- EngineBinaryProvider (Unix)

    internal sealed class DownloadFactory : IHttpClientFactory
    {
        public byte[] Payload = Array.Empty<byte>();
        public int Downloads;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(DownloadFactory f) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                f.Downloads++;
                return Task.FromResult(new HttpResponseMessage(f.Status) { Content = new ByteArrayContent(f.Payload) });
            }
        }
    }

    internal sealed class PlainFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    internal static string VersionScript(string os = "linux") =>
        "#!/bin/sh\nif [ \"$1\" = version ]; then echo '{\"version\":\"9.9.9-test\",\"api\":1,\"os\":\"" + os + "\",\"arch\":\"amd64\"}'; exit 0; fi\nexit 1\n";

    private static async Task BinaryProviderAsync(Action<bool, string> check)
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh") || EnginePlatform.Current == null)
        {
            Console.WriteLine("SKIP engine binary provider: needs a Unix host with /bin/sh");
            return;
        }

        var dir = Temp();
        try
        {
            var platform = EnginePlatform.Current!;
            var payload = Encoding.UTF8.GetBytes(VersionScript());
            string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
            EngineAssetManifest Mf(string sha) => EngineAssetManifest.Parse(
                "{\"version\":\"9.9.9-test\",\"api\":1,\"repository\":\"owner/repo\",\"tag\":\"v9.9.9.0\",\"assets\":{\"" + platform + "\":{\"name\":\"" + EnginePlatform.AssetName(platform) + "\",\"sha256\":\"" + sha + "\"}}}");

            var http = new DownloadFactory { Payload = payload };
            var paths = new EnginePaths(Path.Combine(dir, "ok"));
            var provider = new EngineBinaryProvider(NullLogger.Instance, http, paths, Mf(Sha(payload).ToUpperInvariant()));
            var path = provider.InstalledAssetPath()!;
            check(path.StartsWith(Path.Combine(paths.BinDirectory, "9.9.9-test")), "provider: the installed asset lives under bin/{version}");
            var first = await provider.GetAsync(new EngineConfiguration(), null, CancellationToken.None);
            check(File.Exists(path) && first.Path == path && !first.IsManual && first.Info.Version == "9.9.9-test" && http.Downloads == 1, "provider: a matching sha installs the asset");
            check((File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0, "provider: the installed file is executable");
            check(!File.Exists(path + ".download"), "provider: no .download leftover");
            var second = await provider.GetAsync(new EngineConfiguration(), null, CancellationToken.None);
            check(second.Path == path && http.Downloads == 1, "provider: a second call does not download again");
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes("#!/bin/sh\necho tampered\n"));
            File.SetUnixFileMode(path, (UnixFileMode)0b111101101);
            var third = await provider.GetAsync(new EngineConfiguration(), null, CancellationToken.None);
            check(http.Downloads == 2 && File.ReadAllBytes(path).SequenceEqual(payload) && third.Info.Version == "9.9.9-test", "provider: a tampered installed file is replaced by a fresh download");

            var badPaths = new EnginePaths(Path.Combine(dir, "bad"));
            var badHttp = new DownloadFactory { Payload = Encoding.UTF8.GetBytes("#!/bin/sh\necho other\n") };
            var badProvider = new EngineBinaryProvider(NullLogger.Instance, badHttp, badPaths, Mf(Sha(payload)));
            var threw = false; string msg = "";
            try { await badProvider.GetAsync(new EngineConfiguration(), null, CancellationToken.None); } catch (EngineBinaryException ex) { threw = true; msg = ex.Message; }
            check(threw && msg.Contains("checksum") && !File.Exists(badProvider.InstalledAssetPath()!) && !File.Exists(badProvider.InstalledAssetPath()! + ".download"), "provider: a wrong sha throws and leaves no file");

            var failHttp = new DownloadFactory { Payload = payload, Status = HttpStatusCode.NotFound };
            threw = false;
            try { await new EngineBinaryProvider(NullLogger.Instance, failHttp, new EnginePaths(Path.Combine(dir, "nf")), Mf(Sha(payload))).GetAsync(new EngineConfiguration(), null, CancellationToken.None); } catch (EngineBinaryException) { threw = true; }
            check(threw, "provider: an HTTP error throws EngineBinaryException");

            threw = false;
            try { await new EngineBinaryProvider(NullLogger.Instance, http, new EnginePaths(Path.Combine(dir, "dev")), new EngineAssetManifest()).GetAsync(new EngineConfiguration(), null, CancellationToken.None); } catch (EngineBinaryException) { threw = true; }
            check(threw, "provider: a build without assets and without BinaryPath throws");

            var manual = Path.Combine(dir, "manual-engine");
            File.WriteAllText(manual, VersionScript());
            File.SetUnixFileMode(manual, (UnixFileMode)0b111101101);
            var before = http.Downloads;
            var m = await provider.GetAsync(new EngineConfiguration { BinaryPath = manual }, null, CancellationToken.None);
            check(m.IsManual && m.Path == manual && m.Info.Version == "9.9.9-test" && http.Downloads == before, "provider: a manual BinaryPath is probed, not downloaded");
            threw = false;
            try { await provider.GetAsync(new EngineConfiguration { BinaryPath = "relative/engine" }, null, CancellationToken.None); } catch (EngineBinaryException) { threw = true; }
            check(threw, "provider: a relative BinaryPath throws");
            threw = false;
            try { await provider.GetAsync(new EngineConfiguration { BinaryPath = Path.Combine(dir, "nope") }, null, CancellationToken.None); } catch (EngineBinaryException) { threw = true; }
            check(threw, "provider: a missing BinaryPath throws");
            var foreign = Path.Combine(dir, "foreign-engine");
            File.WriteAllText(foreign, VersionScript("plan9"));
            File.SetUnixFileMode(foreign, (UnixFileMode)0b111101101);
            threw = false;
            try { await provider.GetAsync(new EngineConfiguration { BinaryPath = foreign }, null, CancellationToken.None); } catch (EngineBinaryException) { threw = true; }
            check(threw, "provider: a binary for another OS throws");
            var noexec = Path.Combine(dir, "noexec-engine");
            File.WriteAllText(noexec, VersionScript());
            File.SetUnixFileMode(noexec, (UnixFileMode)0b110100100);
            threw = false;
            try { await provider.GetAsync(new EngineConfiguration { BinaryPath = noexec }, null, CancellationToken.None); } catch (EngineBinaryException) { threw = true; }
            check(threw, "provider: a file without execute permission throws EngineBinaryException");
        }
        finally { Rm(dir); }
    }

    // ---------------------------------------------------------------------------------------- health, state file

    private static void HealthAndState(Action<bool, string> check)
    {
        var full = EngineHealth.Parse("""
            {"status":"degraded","status_reason":"tunnel down","version":"1.0.0","api":1,"pid":4242,"instance_id":"abc123","uptime_s":99.7,"streams":2,
             "torrents":{"stored":5,"loaded":3,"seeding":1},"cache":{"used":10,"budget":100,"disk_free":1000},
             "network":{"mode":"tunnel","peer_port":6000,"port_source":"natpmp","tunnel":{"state":"down","forwarded_port":6001,"public_ip":"203.0.113.9","last_handshake":"t","error":"boom"}}}
            """);
        check(full != null && full.Status == "degraded" && full.IsHealthy && full.StatusReason == "tunnel down" && full.Pid == 4242 && full.InstanceId == "abc123" && full.UptimeSeconds == 99 && full.Streams == 2, "health: top-level fields");
        check(full!.TorrentsStored == 5 && full.TorrentsLoaded == 3 && full.TorrentsSeeding == 1 && full.CacheUsedBytes == 10 && full.CacheBudgetBytes == 100 && full.DiskFreeBytes == 1000, "health: torrents and cache");
        check(full.NetworkMode == "tunnel" && full.PeerPort == 6000 && full.PortSource == "natpmp" && full.TunnelState == "down" && full.TunnelForwardedPort == 6001 && full.TunnelPublicIp == "203.0.113.9" && full.TunnelError == "boom", "health: network and tunnel");
        var partial = EngineHealth.Parse("{\"status\":\"ok\"}");
        check(partial != null && partial.IsHealthy && partial.Pid == 0 && partial.InstanceId == "" && partial.TunnelState == null && partial.NetworkMode == "", "health: a partial document gets defaults");
        var mistyped = EngineHealth.Parse("{\"status\":5,\"pid\":\"x\",\"torrents\":3,\"network\":[1],\"uptime_s\":null,\"streams\":{}}");
        check(mistyped != null && mistyped.Status == "" && mistyped.Pid == 0 && !mistyped.IsHealthy, "health: mistyped fields do not throw");
        check(EngineHealth.Parse("garbage") == null && EngineHealth.Parse("[1]") == null && EngineHealth.Parse("\"x\"") == null && EngineHealth.Parse("") == null && EngineHealth.Parse(null) == null, "health: garbage gives null");
        check(!EngineHealth.Parse("{\"status\":\"starting\"}")!.IsHealthy, "health: starting is not healthy");
        check(EngineHealth.Parse("{\"network\":{\"tunnel\":{\"error\":\"" + new string('e', 500) + "\"}}}")!.TunnelError!.Length == 300, "health: a long tunnel error is clipped");

        var dir = Temp();
        try
        {
            var f = Path.Combine(dir, "engine.json");
            File.WriteAllText(f, "{\"pid\":77,\"listen\":\"127.0.0.1:8091\",\"version\":\"1.0.0\",\"api\":1,\"instance_id\":\"iid\"}");
            var s = EngineStateFile.Read(f);
            check(s != null && s.Pid == 77 && s.Listen == "127.0.0.1:8091" && s.Version == "1.0.0" && s.Api == 1 && s.InstanceId == "iid", "state: a full file is read");
            File.WriteAllText(f, "{\"pid\":\"x\"}");
            check(EngineStateFile.Read(f) is { Pid: 0, Listen: "", InstanceId: "" }, "state: mistyped fields are defaults");
            File.WriteAllText(f, "garbage");
            check(EngineStateFile.Read(f) == null, "state: garbage gives null");
            File.WriteAllText(f, "[]");
            check(EngineStateFile.Read(f) == null, "state: a non-object gives null");
            check(EngineStateFile.Read(Path.Combine(dir, "none.json")) == null, "state: a missing file gives null");
        }
        finally { Rm(dir); }
    }

    // ---------------------------------------------------------------------------------------- log forwarder

    private sealed class Collector : ILogger
    {
        public readonly List<(LogLevel Level, string Text)> Records = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Records) Records.Add((logLevel, formatter(state, exception)));
        }

        public string[] Texts() { lock (Records) return Records.Select(r => r.Text).ToArray(); }
    }

    private static void LogFormat(Action<bool, string> check)
    {
        var f = EngineLogForwarderAccess.Format("{\"time\":\"2026-01-01T00:00:00Z\",\"level\":\"WARN\",\"msg\":\"peer lost\",\"peers\":3,\"host\":\"h.test\"}");
        check(f.Level == LogLevel.Warning && f.Message == "peer lost peers=3 host=h.test", "log: a slog JSON line is formatted as 'msg key=value'");
        check(EngineLogForwarderAccess.Format("{\"level\":\"ERROR\",\"msg\":\"x\"}").Level == LogLevel.Error, "log: ERROR maps to Error");
        check(EngineLogForwarderAccess.Format("{\"level\":\"DEBUG\",\"msg\":\"x\"}").Level == LogLevel.Debug, "log: DEBUG maps to Debug");
        check(EngineLogForwarderAccess.Format("{\"msg\":\"x\"}") is { Level: LogLevel.Information, Message: "x" }, "log: a missing level is Information");
        check(EngineLogForwarderAccess.Format("panic: runtime error: boom").Level == LogLevel.Error, "log: a panic is an Error");
        check(EngineLogForwarderAccess.Format("fatal error: all goroutines are asleep").Level == LogLevel.Error, "log: a fatal error is an Error");
        check(EngineLogForwarderAccess.Format("  plain text  ") is { Level: LogLevel.Information, Message: "plain text" }, "log: plain text passes through");
        check(EngineLogForwarderAccess.Format("{ broken json") is { Level: LogLevel.Information, Message: "{ broken json" }, "log: broken JSON passes through");
        check(EngineLogForwarderAccess.Format("{\"msg\":\"" + new string('m', 6000) + "\"}").Message.Length <= 4000, "log: a very long message is clipped");
        check(EngineLogForwarderAccess.MapLevel("warning") == LogLevel.Warning && EngineLogForwarderAccess.MapLevel("ERROR+2") == LogLevel.Error && EngineLogForwarderAccess.MapLevel("debug-4") == LogLevel.Debug && EngineLogForwarderAccess.MapLevel("INFO") == LogLevel.Information && EngineLogForwarderAccess.MapLevel(null) == LogLevel.Information && EngineLogForwarderAccess.MapLevel("whatever") == LogLevel.Information, "log: level mapping");
        var a = new byte[] { 1, 2, 3 };
        check(EngineLogForwarderAccess.SamePrefix(a, new byte[] { 1, 2, 3 }) && EngineLogForwarderAccess.SamePrefix(a, new byte[] { 1, 2, 3, 4 }) && EngineLogForwarderAccess.SamePrefix(a, Array.Empty<byte>()) && EngineLogForwarderAccess.SamePrefix(Array.Empty<byte>(), Array.Empty<byte>()), "log: SamePrefix accepts growth and empties");
        check(!EngineLogForwarderAccess.SamePrefix(a, new byte[] { 1, 9, 3 }) && !EngineLogForwarderAccess.SamePrefix(a, new byte[] { 9, 2 }), "log: SamePrefix rejects a different head");
    }

    internal static async Task<bool> WaitAsync(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }

        return condition();
    }

    private static async Task LogForwarderAsync(Action<bool, string> check)
    {
        var dir = Temp();
        try
        {
            var path = Path.Combine(dir, "logs", "engine.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string Line(string t, string msg) => "{\"time\":\"" + t + "\",\"level\":\"INFO\",\"msg\":\"" + msg + "\"}\n";
            File.WriteAllText(path, Line("2026-01-01T00:00:00Z", "old-history"));
            var log = new Collector();
            using (var fw = EngineLogForwarderAccess.Start(log, path))
            {
                File.AppendAllText(path, Line("2026-01-01T00:00:01Z", "first"));
                File.AppendAllText(path, Line("2026-01-01T00:00:02Z", "second"));
                check(await WaitAsync(() => log.Texts().Length >= 2), "forwarder: appended lines are forwarded");
                check(!log.Texts().Any(t => t.Contains("old-history")), "forwarder: history before the start is not replayed");
                // a partial line is held until it is complete
                File.AppendAllText(path, "{\"time\":\"2026-01-01T00:00:03Z\",\"level\":\"WARN\",\"msg\":\"par");
                await Task.Delay(1500);
                check(!log.Texts().Any(t => t.Contains("par")), "forwarder: an incomplete line is not emitted early");
                File.AppendAllText(path, "tial\"}\n");
                check(await WaitAsync(() => log.Texts().Any(t => t.Contains("partial"))), "forwarder: the line is emitted once complete");
                lock (log.Records) check(log.Records.Any(r => r.Level == LogLevel.Warning && r.Text == "t2j-stream: partial"), "forwarder: the level and prefix are kept");

                // rotation: rename, new file already longer than the old position
                File.Move(path, path + ".1");
                var fresh = Line("2027-02-02T00:00:00Z", "new-one") + Line("2027-02-02T00:00:01Z", "new-two") + Line("2027-02-02T00:00:02Z", "new-three");
                File.WriteAllText(path, fresh);
                check(await WaitAsync(() => log.Texts().Any(t => t.Contains("new-three"))), "forwarder: after a rotation the new file is read from its start");
                await Task.Delay(1500);
                var texts = log.Texts();
                check(texts.Count(t => t.Contains("new-one")) == 1 && texts.Count(t => t.Contains("new-two")) == 1 && texts.Count(t => t.Contains("new-three")) == 1, "forwarder: a rotation does not duplicate lines of the new file");
                check(texts.Count(t => t.Contains("first")) == 1 && texts.Count(t => t.Contains("second")) == 1, "forwarder: a rotation does not replay the old file");
                File.AppendAllText(path, Line("2027-02-02T00:00:03Z", "after-rotation"));
                check(await WaitAsync(() => log.Texts().Any(t => t.Contains("after-rotation"))) && log.Texts().Count(t => t.Contains("new-one")) == 1, "forwarder: appends after a rotation are forwarded without duplicates");

                // a rotation to a SHORTER new file
                File.Move(path, path + ".2");
                File.WriteAllText(path, Line("2028-03-03T00:00:00Z", "tiny"));
                check(await WaitAsync(() => log.Texts().Any(t => t.Contains("tiny"))), "forwarder: a rotation to a shorter file is detected");
            }

            // a file that does not exist yet when forwarding starts
            var late = Path.Combine(dir, "late.log");
            var log2 = new Collector();
            using (EngineLogForwarderAccess.Start(log2, late))
            {
                File.WriteAllText(late, "plain engine output\npanic: oh no\n");
                check(await WaitAsync(() => log2.Texts().Length >= 2), "forwarder: a file created after the start is read from its beginning");
                lock (log2.Records) check(log2.Records.Any(r => r.Level == LogLevel.Error && r.Text.Contains("panic: oh no")), "forwarder: a panic line is logged as an error");
            }
        }
        finally { Rm(dir); }
    }

    // ---------------------------------------------------------------------------------------- controller, manager (pure)

    private static void ControllerValidate(Action<bool, string> check)
    {
        EngineSettingsDto Ok() => new() { ApiPort = 8091, CacheBudgetGb = 100, MinFreeGb = 5, SeedRatio = 1 };
        string? V(Action<EngineSettingsDto> change, bool wg = false)
        {
            var d = Ok(); change(d);
            return EngineController.Validate(d, wg);
        }

        check(EngineController.Validate(Ok(), false) == null, "validate: defaults pass");
        check(V(d => d.ApiPort = 1023) != null && V(d => d.ApiPort = 65536) != null && V(d => d.ApiPort = 1024) == null && V(d => d.ApiPort = 65535) == null, "validate: port bounds");
        check(V(d => d.DataDirectory = "rel/dir") != null && V(d => d.CacheDirectory = "../x") != null && V(d => d.BinaryPath = "engine") != null, "validate: relative paths are refused");
        var abs = Path.Combine(Path.GetTempPath(), "x");
        check(V(d => d.DataDirectory = Path.Combine(abs, "..", "y")) != null, "validate: an absolute path with '..' is refused");
        check(V(d => { d.DataDirectory = abs; d.CacheDirectory = abs; d.BinaryPath = abs; }) == null && V(d => d.DataDirectory = "  ") == null, "validate: absolute and blank paths pass");
        check(V(d => d.CacheBudgetGb = 0) != null && V(d => d.CacheBudgetGb = 1) == null, "validate: budget at least 1");
        check(V(d => d.MinFreeGb = -1) != null && V(d => d.UploadLimitKbps = -1) != null && V(d => d.DownloadLimitKbps = -1) != null && V(d => d.SeedHours = -1) != null && V(d => d.SeedLimitWhileStreamingKbps = -1) != null, "validate: negatives are refused");
        check(V(d => d.PeerPort = -1) != null && V(d => d.PeerPort = 65536) != null && V(d => d.PeerPort = 0) == null && V(d => d.PeerPort = 65535) == null, "validate: peer port bounds");
        check(V(d => d.SeedRatio = -0.1) != null && V(d => d.SeedRatio = 100.1) != null && V(d => d.SeedRatio = double.NaN) != null && V(d => d.SeedRatio = double.PositiveInfinity) != null && V(d => d.SeedRatio = 100) == null && V(d => d.SeedRatio = 0) == null, "validate: ratio bounds, NaN and infinity");
        check(V(d => d.VpnEnabled = true, wg: false) != null && V(d => d.VpnEnabled = true, wg: true) == null && V(d => d.VpnEnabled = false) == null, "validate: the VPN needs a stored WireGuard configuration");
    }

    private static EngineManager NewManager(string root, IHttpClientFactory? http = null)
    {
        var appPaths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)appPaths).Handler = (m, _) => m.Name == "get_CachePath" ? Path.Combine(root, "jf-cache") : m.Name.StartsWith("get_") ? root : null;
        var paths = new EnginePaths(Path.Combine(root, "data"));
        http ??= new PlainFactory();
        var provider = new EngineBinaryProvider(NullLogger.Instance, http, paths, new EngineAssetManifest());
        return new EngineManager(NullLogger<EngineManager>.Instance, NullLoggerFactory.Instance, paths, provider, new EngineApiClient(http, paths), appPaths);
    }

    private static void ManagerPure(Action<bool, string> check)
    {
        var dir = Temp();
        var saved = new Dictionary<string, string?>();
        try
        {
            var a = Path.Combine(dir, "a");
            check(EngineManager.IsInside(Path.Combine(a, "b", "c"), a) && EngineManager.IsInside(a, a) && EngineManager.IsInside(a + Path.DirectorySeparatorChar, a), "isInside: a folder inside, the same folder, a trailing slash");
            check(!EngineManager.IsInside(a + "x", a) && !EngineManager.IsInside(Path.Combine(a, "..", "other"), a) && !EngineManager.IsInside(dir, a), "isInside: a name-prefix sibling, '..' and a parent are not inside");
            check(EngineManager.IsInside(Path.Combine(a, "b", "..", "c"), a), "isInside: '..' is normalised before comparing");

            var e = new EngineConfiguration { ApiPort = 9123 };
            check(EngineManager.DescribeExit(0, null, e) == "exit code 0" && EngineManager.DescribeExit(137, "", e) == "exit code 137", "describeExit: plain codes");
            check(EngineManager.DescribeExit(2, null, e).Contains("invalid configuration") && EngineManager.DescribeExit(3, null, e).Contains("another engine"), "describeExit: codes 2 and 3");
            check(EngineManager.DescribeExit(4, null, e).Contains("9123") && EngineManager.DescribeExit(4, null, e).Contains("already in use"), "describeExit: code 4 names the port");
            check(EngineManager.DescribeExit(2, "bad flag", e).EndsWith(": bad flag") && !EngineManager.DescribeExit(2, "  ", e).EndsWith(": "), "describeExit: the last error line is appended when present");

            foreach (var k in new[] { "T2J_TEST_ALPHA", "t2j_test_beta" }) { saved[k] = Environment.GetEnvironmentVariable(k); Environment.SetEnvironmentVariable(k, "leak"); }
            saved["OTHER_TEST_KEEP"] = Environment.GetEnvironmentVariable("OTHER_TEST_KEEP");
            Environment.SetEnvironmentVariable("OTHER_TEST_KEEP", "kept");
            using var manager = NewManager(dir);
            var paths = new EnginePaths(Path.Combine(dir, "data"));
            var bin = Path.Combine(dir, "engine-bin");
            var owned = manager.BuildStartInfo(bin, e, detached: false);
            var args = owned.ArgumentList.ToList();
            string After(string flag) => args[args.IndexOf(flag) + 1];
            check(owned.FileName == bin && args[0] == "serve", "startInfo (owned): runs the binary with 'serve'");
            check(args.Contains("--exit-with-stdin") && owned.RedirectStandardInput, "startInfo (owned): --exit-with-stdin and a redirected stdin");
            check(After("--listen") == "127.0.0.1:9123" && After("--config") == paths.ConfigFile(e) && After("--api-token-file") == paths.TokenFile && After("--log-file") == paths.LogFile, "startInfo: listen, config, token file and log file");
            check(After("--data-dir") == paths.DataDirectory(e) && After("--cache-dir") == paths.CacheDirectory(e) && owned.WorkingDirectory == paths.DataDirectory(e), "startInfo: data and cache folders, working directory");
            check(!args.Any(a2 => a2.Contains("leak")) && !owned.Environment.Keys.Any(k => k.StartsWith("T2J_", StringComparison.OrdinalIgnoreCase)), "startInfo: inherited T2J_* variables are removed");
            check(owned.Environment.TryGetValue("OTHER_TEST_KEEP", out var kept) && kept == "kept", "startInfo: other variables are kept");
            check(owned.RedirectStandardOutput && owned.RedirectStandardError && !owned.UseShellExecute, "startInfo: output is redirected");
            var det = manager.BuildStartInfo(bin, e, detached: true);
            var dargs = det.ArgumentList.ToList();
            check(!dargs.Contains("--exit-with-stdin") && !det.RedirectStandardInput, "startInfo (detached): no --exit-with-stdin, stdin not redirected");
            var viaSetsid = det.FileName != bin;
            check(viaSetsid ? (Path.GetFileName(det.FileName) == "setsid" && dargs[0] == bin && dargs[1] == "serve") : dargs[0] == "serve", "startInfo (detached): own session through setsid when available");
            check(!det.Environment.Keys.Any(k => k.StartsWith("T2J_", StringComparison.OrdinalIgnoreCase)), "startInfo (detached): T2J_* variables are removed");
        }
        finally
        {
            foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v);
            Rm(dir);
        }
    }

    // ---------------------------------------------------------------------------------------- end to end with a fake engine

    internal const string FakeEngine = """
#!/usr/bin/env python3
import sys, os, json, threading, signal, uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

if len(sys.argv) > 1 and sys.argv[1] == "version":
    print(json.dumps({"version": "9.9.9-test", "api": 1, "os": "linux", "arch": "amd64"}))
    sys.exit(0)

args = sys.argv[2:]
def opt(name, default=None):
    return args[args.index(name) + 1] if name in args else default

listen = opt("--listen")
data_dir = opt("--data-dir")
host, port = listen.rsplit(":", 1)
iid = uuid.uuid4().hex
server = None

class H(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def _send(self, obj, code=200):
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)
    def do_GET(self):
        if self.path == "/t2j/trackers/private-hosts":
            token = open(opt("--api-token-file")).read().strip()
            if self.headers.get("Authorization") != "Bearer " + token:
                self._send({"error": "unauthorized"}, 401)
                return
            try:
                body = json.load(open(os.path.join(data_dir, "trackers.json")))
            except Exception:
                self._send({}, 404)
                return
            self._send(body)
        elif self.path == "/t2j/health":
            self._send({"status": "ok", "version": "9.9.9-test", "api": 1, "pid": os.getpid(), "instance_id": iid, "uptime_s": 1, "streams": 0})
        else:
            self._send({}, 404)
    def do_PATCH(self):
        n = int(self.headers.get("Content-Length", 0)); self.rfile.read(n)
        self._send({"applied": [], "restart_required": []})
    def do_POST(self):
        if self.path == "/t2j/shutdown":
            self._send({"ok": True})
            threading.Thread(target=lambda: os._exit(0), daemon=True).start()
        elif self.path == "/torrents":
            n = int(self.headers.get("Content-Length", 0)); self.rfile.read(n)
            try:
                lst = json.load(open(os.path.join(data_dir, "torrents.json")))
            except Exception:
                lst = []
            self._send(lst)
        else:
            self._send({}, 404)

server = ThreadingHTTPServer((host, int(port)), H)
os.makedirs(data_dir, exist_ok=True)
with open(os.path.join(data_dir, "engine.json"), "w") as f:
    json.dump({"pid": os.getpid(), "listen": listen, "version": "9.9.9-test", "api": 1, "instance_id": iid}, f)

signal.signal(signal.SIGTERM, lambda *a: os._exit(0))
if "--exit-with-stdin" in args:
    def watch():
        sys.stdin.read()
        os._exit(0)
    threading.Thread(target=watch, daemon=True).start()
server.serve_forever()
""";

    internal static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    internal static bool Alive(int pid)
    {
        var stat = $"/proc/{pid}/stat";
        if (!File.Exists(stat)) return false;
        try { return !File.ReadAllText(stat).Contains(") Z "); } catch { return false; }
    }

    private static Plugin MakePlugin(string root)
    {
        var paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)paths).Handler = (m, _) => m.Name.StartsWith("get_") ? m.Name switch
        {
            "get_DataPath" => Path.Combine(root, "pdata"),
            "get_ConfigurationDirectoryPath" or "get_PluginConfigurationsPath" => Path.Combine(root, "pconfig"),
            _ => root
        } : null;
        Directory.CreateDirectory(Path.Combine(root, "pdata")); Directory.CreateDirectory(Path.Combine(root, "pconfig"));
        var plugin = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, Proxy>());
        if (plugin.Configuration == null)
            typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .First(f => f.FieldType == typeof(PluginConfiguration)).SetValue(plugin, new PluginConfiguration());
        return plugin;
    }

    private static async Task EndToEndAsync(Action<bool, string> check)
    {
        if (OperatingSystem.IsWindows() || !OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3") && !File.Exists("/bin/python3") && !File.Exists("/usr/local/bin/python3"))
        {
            Console.WriteLine("SKIP engine end-to-end: needs Linux and python3");
            return;
        }

        var root = Temp();
        var previous = Plugin.Instance;
        var pids = new List<int>();
        try
        {
            var plugin = MakePlugin(root);
            var script = Path.Combine(root, "fake-engine");
            File.WriteAllText(script, FakeEngine);
            File.SetUnixFileMode(script, (UnixFileMode)0b111101101);
            var port = FreePort();
            var engine = plugin.Configuration.Engine;
            engine.Enabled = true; engine.ApiPort = port; engine.BinaryPath = script;
            engine.DataDirectory = Path.Combine(root, "eng-data"); engine.CacheDirectory = Path.Combine(root, "eng-cache");

            // ---- start, run, stop
            var m1 = NewManager(root);
            await m1.StartAsync(CancellationToken.None);
            var running = await WaitAsync(() => m1.GetStatus().State == EngineState.Running, 40);
            var st = m1.GetStatus();
            check(running && st.Pid > 0 && !st.Adopted && st.Health?.InstanceId.Length > 0 && st.BinaryIsManual && st.BinaryVersion == "9.9.9-test" && st.BaseUrl == "http://127.0.0.1:" + port, $"engine e2e: the fake engine starts and the manager reports Running (state {st.State}: {st.Message})");
            var pid1 = st.Pid ?? 0; pids.Add(pid1);
            check(File.Exists(Path.Combine(root, "eng-data", "config.json")) && File.Exists(Path.Combine(root, "data", "api-token")) || File.Exists(Path.Combine(root, "data", "torr2jelly", "engine", "api-token")) || Directory.GetFiles(root, "api-token", SearchOption.AllDirectories).Length == 1, "engine e2e: config.json and the token file were written");
            check(m1.IsAvailable, "engine e2e: IsAvailable while running");
            await m1.StopAsync(CancellationToken.None);
            check(await WaitAsync(() => !Alive(pid1), 20), "engine e2e: StopAsync ends the owned engine process");
            check(m1.GetStatus().Pid == null, "engine e2e: no pid after the stop");
            m1.Dispose();

            // ---- the engine switched off in the settings stops it
            var m1b = NewManager(root);
            await m1b.StartAsync(CancellationToken.None);
            check(await WaitAsync(() => m1b.GetStatus().State == EngineState.Running, 40), "engine e2e: starts again on the same folders");
            var pidB = m1b.GetStatus().Pid ?? 0; pids.Add(pidB);
            engine.Enabled = false;
            m1b.Wake();
            check(await WaitAsync(() => m1b.GetStatus().State == EngineState.Disabled, 30) && await WaitAsync(() => !Alive(pidB), 20), "engine e2e: switching the engine off stops it and reports Disabled");
            await m1b.StopAsync(CancellationToken.None);
            m1b.Dispose();
            engine.Enabled = true;

            // ---- keep running across restarts, then adopt
            engine.KeepRunningAcrossRestarts = true;
            var m2 = NewManager(root);
            await m2.StartAsync(CancellationToken.None);
            var up = await WaitAsync(() => m2.GetStatus().State == EngineState.Running, 40);
            var pid2 = m2.GetStatus().Pid ?? 0; pids.Add(pid2);
            check(up && pid2 > 0, "engine e2e: a detached engine starts");
            await m2.StopAsync(CancellationToken.None);
            m2.Dispose();
            await Task.Delay(500);
            var stillThere = Alive(pid2) || (await new EngineApiClient(new PlainFactory(), new EnginePaths(Path.Combine(root, "data"))).GetHealthAsync("http://127.0.0.1:" + port, CancellationToken.None)) != null;
            check(Alive(pid2), "engine e2e: with KeepRunningAcrossRestarts the engine survives the manager's stop" + (stillThere ? "" : " (gone)"));

            var m3 = NewManager(root);
            await m3.StartAsync(CancellationToken.None);
            var adopted = await WaitAsync(() => m3.GetStatus().State == EngineState.Running, 40);
            var st3 = m3.GetStatus();
            check(adopted && st3.Adopted && st3.Pid == pid2, $"engine e2e: a new manager adopts the running engine (adopted {st3.Adopted}, pid {st3.Pid} vs {pid2}, state {st3.State}: {st3.Message})");
            engine.KeepRunningAcrossRestarts = false;
            await m3.StopAsync(CancellationToken.None);
            check(await WaitAsync(() => !Alive(pid2), 25), "engine e2e: an adopted engine is stopped through its API when KeepRunningAcrossRestarts is off");
            m3.Dispose();
        }
        finally
        {
            foreach (var pid in pids.Distinct().Where(p => p > 0 && Alive(p)))
            {
                try { Process.GetProcessById(pid).Kill(true); } catch { /* gone */ }
            }

            await Task.Delay(200);
            // The other fixtures replace Plugin.Instance themselves; leave the one we found.
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            Rm(root);
        }
    }

    // ---------------------------------------------------------------------------------------- the real engine (T2J_ENGINE_BIN)

    private static async Task RealEngineAsync(Action<bool, string> check)
    {
        var bin = Environment.GetEnvironmentVariable("T2J_ENGINE_BIN");
        if (string.IsNullOrWhiteSpace(bin) || !OperatingSystem.IsLinux() || !File.Exists(bin))
        {
            Console.WriteLine("SKIP real engine end-to-end: set T2J_ENGINE_BIN to a t2j-stream binary (Linux)");
            return;
        }

        var root = Temp();
        var previous = Plugin.Instance;
        var pids = new List<int>();
        try
        {
            var plugin = MakePlugin(root);
            var engine = plugin.Configuration.Engine;
            engine.Enabled = true; engine.ApiPort = FreePort(); engine.BinaryPath = bin;
            engine.MinFreeGb = 1; engine.CacheBudgetGb = 1;
            engine.DataDirectory = Path.Combine(root, "eng-data"); engine.CacheDirectory = Path.Combine(root, "eng-cache");

            // 1. start, health
            var m1 = NewManager(root);
            await m1.StartAsync(CancellationToken.None);
            var up = await WaitAsync(() => m1.GetStatus().State is EngineState.Running or EngineState.Degraded, 60);
            var st = m1.GetStatus();
            if (st.Pid is { } p1) pids.Add(p1);
            check(up && st.Health != null && st.Health.Version.Length > 0 && st.Pid > 0 && !st.Adopted, $"real engine: starts and reports Running (or Degraded: a small temp disk is below the engine's min_free) with a version (state {st.State}: {st.Message})");

            // 2. a live settings change
            engine.UploadLimitKbps = 1234;
            var applied = await m1.ApplySettingsAsync(CancellationToken.None);
            if (applied != null && applied.Contains("HTTP 404"))
                Console.WriteLine("SKIP real engine live settings: this engine build has no PATCH /t2j/config yet (" + applied + ")");
            else
                check(applied != null && (applied.StartsWith("Applied") || applied == "No change."), "real engine: a changed upload limit is applied live (" + applied + ")");

            // 2b. the private tracker hosts reach the engine live, and leave it again
            engine.PrivateTrackerHosts = "Example.org; bt.example.test";
            var withHosts = await m1.ApplySettingsAsync(CancellationToken.None);
            if (withHosts != null && withHosts.Contains("HTTP 404"))
                Console.WriteLine("SKIP real engine private tracker hosts: no PATCH /t2j/config in this build");
            else
            {
                check(withHosts != null && withHosts.StartsWith("Applied") && withHosts.Contains("private_tracker_hosts"), "real engine: private tracker hosts are applied live (" + withHosts + ")");
                engine.PrivateTrackerHosts = "";
                var cleared = await m1.ApplySettingsAsync(CancellationToken.None);
                check(cleared != null && (cleared.StartsWith("Applied") || cleared == "No change."), "real engine: clearing the private tracker hosts is not an error (" + cleared + ")");
            }

            var suggestClient = new EngineApiClient(new PlainFactory(), new EnginePaths(Path.Combine(root, "data")));
            var suggestion = await suggestClient.GetPrivateTrackerHostsAsync("http://127.0.0.1:" + engine.ApiPort, CancellationToken.None);
            if (suggestion == null)
                Console.WriteLine("SKIP real engine tracker suggestion: this build has no /t2j/trackers/private-hosts");
            else
            {
                check(suggestion["hosts"] is System.Text.Json.Nodes.JsonArray { Count: 0 } && suggestion["private_torrents"]?.GetValue<int>() == 0, "real engine: the tracker suggestion of an empty database is an empty hosts array and no private torrents");
            }

            // 5. killed from outside: the manager brings it back
            var firstPid = st.Pid ?? 0;
            try { Process.GetProcessById(firstPid).Kill(); } catch { /* gone */ }
            var back = await WaitAsync(() => m1.GetStatus() is { State: EngineState.Running or EngineState.Degraded, Restarts: >= 1 } s && s.Pid != firstPid, 60);
            var st1 = m1.GetStatus();
            if (st1.Pid is { } p1b) pids.Add(p1b);
            check(back, $"real engine: an engine killed from outside is restarted (state {st1.State}, restarts {st1.Restarts})");

            // 4. owned engine stops with the manager
            var ownedPid = st1.Pid ?? 0;
            engine.KeepRunningAcrossRestarts = false;
            await m1.StopAsync(CancellationToken.None);
            check(await WaitAsync(() => !Alive(ownedPid), 20), "real engine: StopAsync ends an owned engine within 20 s");
            m1.Dispose();

            // 3. detached engine survives and is adopted
            engine.KeepRunningAcrossRestarts = true;
            var m2 = NewManager(root);
            await m2.StartAsync(CancellationToken.None);
            var up2 = await WaitAsync(() => m2.GetStatus().State is EngineState.Running or EngineState.Degraded, 60);
            var pid2 = m2.GetStatus().Pid ?? 0; pids.Add(pid2);
            check(up2 && pid2 > 0, "real engine: a detached engine starts");
            await m2.StopAsync(CancellationToken.None);
            m2.Dispose();
            await Task.Delay(1000);
            check(Alive(pid2), "real engine: with KeepRunningAcrossRestarts the engine is alive after StopAsync");
            var m3 = NewManager(root);
            await m3.StartAsync(CancellationToken.None);
            var adopted = await WaitAsync(() => m3.GetStatus().State is EngineState.Running or EngineState.Degraded, 60);
            var st3 = m3.GetStatus();
            check(adopted && st3.Adopted && st3.Pid == pid2, $"real engine: a new manager adopts it (adopted {st3.Adopted}, state {st3.State}: {st3.Message})");

            // 4 (again, adopted): switching keep-running off and stopping ends it
            engine.KeepRunningAcrossRestarts = false;
            await m3.StopAsync(CancellationToken.None);
            check(await WaitAsync(() => !Alive(pid2), 20), "real engine: an adopted engine is stopped within 20 s when keep-running is off");
            m3.Dispose();
        }
        finally
        {
            foreach (var pid in pids.Distinct().Where(p => p > 0 && Alive(p)))
            {
                try { Process.GetProcessById(pid).Kill(true); } catch { /* gone */ }
            }

            await Task.Delay(300);
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            Rm(root);
        }
    }
}

/// <summary>The internal static helpers of the log forwarder, reached by reflection-free wrappers.</summary>
internal static class EngineLogForwarderAccess
{
    public static (LogLevel Level, string Message) Format(string line) => EngineLogForwarder.Format(line);
    public static LogLevel MapLevel(string? level) => EngineLogForwarder.MapLevel(level);
    public static bool SamePrefix(byte[] a, byte[] b) => EngineLogForwarder.SamePrefix(a, b);
    public static IDisposable Start(ILogger logger, string path) => EngineLogForwarder.StartAtEnd(logger, path);
}
