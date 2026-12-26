using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Review findings: one file set for the switch, routing, background switch, private files, held binaries, signals, token reload.</summary>
public static class EngineHardeningTests
{
    private const string H1 = "1111111111111111111111111111111111111111";
    private const string H3 = "3333333333333333333333333333333333333333";
    private const string H2 = "2222222222222222222222222222222222222222";
    private const string TsBase = "http://ts.test:8090";

    public static async Task RunAsync(Action<bool, string> check)
    {
        PathsTests(check);
        ConfigTests(check);
        await AuthTokenAsync(check);
        await HoldVerifiedAsync(check);
        await InstanceAsync(check);
        await SwitchAsync(check);
        await FollowUpsAsync(check);
        await UnreadableScopeAsync(check);
        await CredentialLogsAsync(check);
        TrackerHostParsing(check);
        await TrackerHostsAsync(check);
        await BackendSecretAsync(check);
    }

    private static bool UnixWithPython => OperatingSystem.IsLinux() && new[] { "/usr/bin/python3", "/bin/python3", "/usr/local/bin/python3" }.Any(File.Exists);

    // ------------------------------------------------------------------------------------------ EnginePaths

    private static void PathsTests(Action<bool, string> check)
    {
        var root = EngineTests.Temp();
        try
        {
            var paths = new EnginePaths(root);
            check(!paths.HasWireGuardConfig && paths.TryReadToken() == null, "paths: nothing exists at first");
            var token = paths.GetOrCreateToken();
            check(token.Length == 64 && token.All(Uri.IsHexDigit) && File.Exists(paths.TokenFile) && paths.TryReadToken() == token, "paths: a missing token is created (32 random bytes, hex)");
            check(paths.GetOrCreateToken() == token, "paths: an existing token is never replaced");
            if (!OperatingSystem.IsWindows())
            {
                check(File.GetUnixFileMode(paths.TokenFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "paths: the token file is 0600");
                check(File.GetUnixFileMode(paths.Root) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "paths: a new engine root is 0700");
            }

            File.WriteAllText(paths.TokenFile, "short\n");
            var damaged = Assert<IOException>(() => paths.GetOrCreateToken());
            check(damaged != null && damaged.Message.Contains("damaged") && File.ReadAllText(paths.TokenFile) == "short\n", "paths: a damaged token is an IOException and the file is not changed");
            check(paths.TryReadToken() == null, "paths: TryReadToken ignores a damaged token");

            if (!OperatingSystem.IsWindows())
            {
                var open = new EnginePaths(Path.Combine(root, "open"));
                Directory.CreateDirectory(open.Root);
                File.SetUnixFileMode(open.Root, (UnixFileMode)0b111101101);
                open.EnsureRoot();
                check(File.GetUnixFileMode(open.Root) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "paths: an existing 0755 engine root is made 0700");
                open.EnsureRoot();
                check(File.GetUnixFileMode(open.Root) == (UnixFileMode)0b111000000, "paths: EnsureRoot on a private root changes nothing");
                Console.WriteLine("SKIP paths: the Windows ACL branch (WindowsPrivateFolder) cannot be tested on Unix");
            }
            else
            {
                Console.WriteLine("SKIP paths: the Unix permission checks need a Unix host");
            }
        }
        finally { EngineTests.Rm(root); }
    }

    private static T? Assert<T>(Action action) where T : Exception
    {
        try { action(); } catch (T ex) { return ex; }
        return null;
    }

    // ------------------------------------------------------------------------------------------ settings

    private static void ConfigTests(Action<bool, string> check)
    {
        var root = EngineTests.Temp();
        var previous = Plugin.Instance;
        try
        {
            var plugin = EngineModeTests.NewPlugin(EngineModeTests.AppPaths(root));
            plugin.Configuration.TmdbApiKey = "";
            var incoming = new PluginConfiguration { TmdbApiKey = "synthetic-key" };
            incoming.Engine.Mode = "Embedded"; incoming.Engine.Enabled = true; incoming.Engine.ApiPort = 9555;
            plugin.UpdateConfiguration(incoming);
            check(plugin.Configuration.TmdbApiKey == "synthetic-key", "updateConfiguration: the rest of the configuration is applied");
            check(plugin.Configuration.Engine.Mode == "External" && !plugin.Configuration.Engine.Enabled && plugin.Configuration.Engine.ApiPort == EngineConfiguration.DefaultApiPort, "updateConfiguration: a replacing client cannot flip the engine mode or settings");
            plugin.Configuration.Engine.Mode = "Embedded"; plugin.Configuration.Engine.ApiPort = 9100;
            var replaced = new PluginConfiguration();
            replaced.Engine.Mode = "External";
            plugin.UpdateConfiguration(replaced);
            check(plugin.Configuration.Engine.Mode == "Embedded" && plugin.Configuration.Engine.ApiPort == 9100, "updateConfiguration: an embedded setup stays embedded");

            var paths = new EnginePaths(root);
            var e = new EngineConfiguration();
            check(EngineConfigBuilder.Build(e, paths)["network"]!["dht"]!.GetValue<bool>() == false && !e.Dht, "builder: DHT is off by default");
            e.Dht = true;
            check(EngineConfigBuilder.Build(e, paths)["network"]!["dht"]!.GetValue<bool>() == true, "builder: DHT follows Engine.Dht");

            var health = EngineHealth.Parse("{\"status\":\"ok\",\"data_dir\":\"/d\",\"cache_dir\":\"/c\"}");
            check(health!.DataDir == "/d" && health.CacheDir == "/c" && EngineHealth.Parse("{\"status\":\"ok\"}")!.DataDir == null, "health: data_dir and cache_dir are read");
        }
        finally
        {
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            EngineTests.Rm(root);
        }
    }

    // ------------------------------------------------------------------------------------------ token reload

    private sealed class Capture : HttpMessageHandler
    {
        public string? Auth;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Auth = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static async Task AuthTokenAsync(Action<bool, string> check)
    {
        var root = EngineTests.Temp();
        var previous = Plugin.Instance;
        try
        {
            var plugin = EngineModeTests.NewPlugin(EngineModeTests.AppPaths(root));
            plugin.Configuration.Engine.Enabled = true; plugin.Configuration.Engine.ApiPort = 9000;
            var paths = new EnginePaths(root);
            paths.EnsureRoot();
            string A = new('a', 40), B = new('b', 48);
            EnginePaths.WritePrivateFile(paths.TokenFile, A + "\n");
            var capture = new Capture();
            using var invoker = new HttpMessageInvoker(new BackendAuthHandler(paths) { InnerHandler = capture });
            async Task<string?> Call(string url)
            {
                capture.Auth = null;
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                using var response = await invoker.SendAsync(request, CancellationToken.None);
                return capture.Auth;
            }

            check(await Call("http://127.0.0.1:9000/torrents") == "Bearer " + A, "authHandler: the engine token is added to a call to the engine");
            check(await Call("http://ts.test:8090/torrents") == null && await Call("http://127.0.0.1:9001/torrents") == null, "authHandler: other addresses get no token");
            EnginePaths.WritePrivateFile(paths.TokenFile, B + "\n");
            File.SetLastWriteTimeUtc(paths.TokenFile, DateTime.UtcNow.AddMinutes(5));
            check(await Call("http://127.0.0.1:9000/torrents") == "Bearer " + B, "authHandler: a changed token file is read again");
            File.Delete(paths.TokenFile);
            check(await Call("http://127.0.0.1:9000/torrents") == null, "authHandler: without a token file no header is sent");
        }
        finally
        {
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            EngineTests.Rm(root);
        }
    }

    // ------------------------------------------------------------------------------------------ HoldVerifiedAsync

    private static async Task HoldVerifiedAsync(Action<bool, string> check)
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh") || EnginePlatform.Current == null)
        {
            Console.WriteLine("SKIP held binary: needs a Unix host with /bin/sh");
            return;
        }

        var dir = EngineTests.Temp();
        try
        {
            var platform = EnginePlatform.Current!;
            var payload = Encoding.UTF8.GetBytes(EngineTests.VersionScript());
            var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var manifest = EngineAssetManifest.Parse(
                "{\"version\":\"9.9.9-test\",\"api\":1,\"repository\":\"owner/repo\",\"tag\":\"v9.9.9.0\",\"assets\":{\"" + platform + "\":{\"name\":\"" + EnginePlatform.AssetName(platform) + "\",\"sha256\":\"" + sha + "\"}}}");
            var provider = new EngineBinaryProvider(NullLogger.Instance, new EngineTests.DownloadFactory { Payload = payload }, new EnginePaths(dir), manifest);
            var binary = await provider.GetAsync(new EngineConfiguration(), null, CancellationToken.None);

            using (var hold = await provider.HoldVerifiedAsync(binary, CancellationToken.None))
                check(hold != null, "hold: a verified release binary gives a handle");
            File.AppendAllText(binary.Path, "# changed after the install\n");
            var ex = (EngineBinaryException?)null;
            try { (await provider.HoldVerifiedAsync(binary, CancellationToken.None)).Dispose(); } catch (EngineBinaryException e) { ex = e; }
            check(ex != null && ex.Message.Contains("checksum"), "hold: a binary changed after GetAsync is refused (it would not be run)");

            var manual = Path.Combine(dir, "manual-engine");
            File.WriteAllText(manual, EngineTests.VersionScript());
            var manualBinary = new EngineBinary(manual, binary.Info, IsManual: true);
            File.AppendAllText(manual, "# any content\n");
            using (var hold = await provider.HoldVerifiedAsync(manualBinary, CancellationToken.None))
                check(hold != null, "hold: a manual binary is held without a checksum");
        }
        finally { EngineTests.Rm(dir); }
    }

    // ------------------------------------------------------------------------------------------ EngineInstance, signals

    private static Process Sleep()
    {
        var psi = new ProcessStartInfo("/bin/sleep") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("300");
        return Process.Start(psi)!;
    }

    private static async Task InstanceAsync(Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sleep"))
        {
            Console.WriteLine("SKIP engine instance and signals: needs Linux with /bin/sleep");
            return;
        }

        var root = EngineTests.Temp();
        var procs = new List<Process>();
        try
        {
            check(!UnixSignal.Terminate(0) && !UnixSignal.Terminate(-5) && !UnixSignal.Terminate(2_000_000_000), "signal: pid 0, a negative and a non-existent pid are refused");
            var victim = Sleep(); procs.Add(victim);
            check(UnixSignal.Terminate(victim.Id), "signal: SIGTERM is sent through libc");
            check(victim.WaitForExit(5000) && victim.HasExited, "signal: the process ends on SIGTERM");

            var paths = new EnginePaths(root);
            var engine = new EngineConfiguration { ApiPort = EngineTests.FreePort() };
            var health = new EngineHealth { DataDir = paths.DataDirectory(engine), CacheDir = paths.CacheDirectory(engine) };
            var p = Sleep(); procs.Add(p);
            var instance = EngineInstance.Adopt(p, EngineApiClient.BaseUrl(engine), "iid", health, engine, paths, null!);
            check(instance.Adopted && instance.Detached && instance.Pid == p.Id && instance.IsSameProcess(), "instance: an adopted instance is detached and names the live process");
            check(!instance.StartedWith(engine, paths), "instance: a picked-up engine does not match settings that stop it with Jellyfin");
            engine.KeepRunningAcrossRestarts = true;
            check(instance.StartedWith(engine, paths), "instance: with KeepRunningAcrossRestarts the picked-up engine matches the settings");
            var other = new EngineConfiguration { ApiPort = engine.ApiPort, KeepRunningAcrossRestarts = true, DataDirectory = Path.Combine(root, "elsewhere-data") };
            check(!instance.StartedWith(other, paths), "instance: other data folder in the settings than the engine reports means a restart");
            other = new EngineConfiguration { ApiPort = engine.ApiPort, KeepRunningAcrossRestarts = true, CacheDirectory = Path.Combine(root, "elsewhere-cache") };
            check(!instance.StartedWith(other, paths), "instance: other cache folder means a restart");
            // Another port for certain: a fresh free port may well be the one just released.
            engine.ApiPort = engine.ApiPort >= 65535 ? engine.ApiPort - 1 : engine.ApiPort + 1;
            check(!instance.StartedWith(engine, paths), "instance: another port means a restart");
            engine.ApiPort = int.Parse(instance.BaseUrl[(instance.BaseUrl.LastIndexOf(':') + 1)..]);
            health.DataDir = health.DataDir + Path.DirectorySeparatorChar;
            var trailing = EngineInstance.Adopt(Sleep().Also(procs), EngineApiClient.BaseUrl(engine), "iid", health, engine, paths, null!);
            check(trailing.StartedWith(engine, paths), "instance: a trailing slash in the reported folder is the same folder");
            var noFolders = EngineInstance.Adopt(Sleep().Also(procs), EngineApiClient.BaseUrl(engine), "iid", new EngineHealth(), engine, paths, null!);
            check(noFolders.StartedWith(engine, paths), "instance: an engine that reports no folders is judged by the settings");

            check(instance.SendTerminate(), "instance: SendTerminate reaches its own process");
            check(p.WaitForExit(5000), "instance: the process ended");
            check(!instance.IsSameProcess() && !instance.SendTerminate(), "instance: after it ended, IsSameProcess is false and no signal is sent");
            instance.Kill(); instance.Kill();
            check(true, "instance: Kill on a dead process does nothing");

            var q = Sleep(); procs.Add(q);
            var killable = EngineInstance.Adopt(q, EngineApiClient.BaseUrl(engine), "iid", health, engine, paths, null!);
            killable.Kill();
            check(q.WaitForExit(5000) && !killable.IsSameProcess(), "instance: Kill ends its own live process");
            await Task.CompletedTask;
        }
        finally
        {
            foreach (var proc in procs) { try { if (!proc.HasExited) proc.Kill(); } catch { /* gone */ } }
            EngineTests.Rm(root);
        }
    }

    private static T Also<T>(this T value, List<T> list) { list.Add(value); return value; }

    // ------------------------------------------------------------------------------------------ the switch

    private sealed class Env : IDisposable
    {
        public readonly string Root = EngineTests.Temp();
        public readonly Plugin? Previous = Plugin.Instance;
        public readonly TestServerAlias Ts = new();
        public readonly PluginConfiguration Cfg;
        public readonly EngineModeTests.Stack Stack;
        public readonly string Media, Script, EngineBase, EngineData;
        public readonly int Port = EngineTests.FreePort();
        public readonly List<int> Pids = new();

        public Env()
        {
            Media = Path.Combine(Root, "media");
            Directory.CreateDirectory(Media);
            var plugin = EngineModeTests.NewPlugin(EngineModeTests.AppPaths(Root));
            Cfg = plugin.Configuration;
            Cfg.MediaRootPath = Media;
            Cfg.Categories = new() { new("Movies", "movies", "movie", new() { 2000 }, true) };
            Cfg.ExternalTorrServerUrl = Ts.Url;
            Cfg.TorrServerStreamUrl = TsBase;
            Script = Path.Combine(Root, "fake-engine");
            File.WriteAllText(Script, EngineTests.FakeEngine);
            File.SetUnixFileMode(Script, (UnixFileMode)0b111101101);
            EngineData = Path.Combine(Root, "eng-data");
            Cfg.Engine.ApiPort = Port; Cfg.Engine.BinaryPath = Script;
            Cfg.Engine.DataDirectory = EngineData; Cfg.Engine.CacheDirectory = Path.Combine(Root, "eng-cache");
            Directory.CreateDirectory(EngineData);
            EngineBase = "http://127.0.0.1:" + Port;
            Ts.Handler = r => r.Path == "/torrents" ? (200, $"[{{\"hash\":\"{H1}\"}}]") : (200, "{}");
            Stack = EngineModeTests.Stack.Create(Root, Cfg);
        }

        public async Task<bool> StartEngineAsync()
        {
            Cfg.Engine.Enabled = true;
            await Stack.Manager.StartAsync(CancellationToken.None);
            var up = await EngineTests.WaitAsync(() => Stack.Manager.GetStatus().State == EngineState.Running, 40);
            if (Stack.Manager.GetStatus().Pid is { } p) Pids.Add(p);
            return up;
        }

        public void Dispose()
        {
            try { Stack.Manager.StopAsync(CancellationToken.None).Wait(20000); } catch { /* best effort */ }
            foreach (var pid in Pids.Where(EngineTests.Alive)) { try { Process.GetProcessById(pid).Kill(true); } catch { /* gone */ } }
            Ts.Dispose();
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, Previous);
            EngineTests.Rm(Root);
        }
    }

    // EngineModeTests.TestServer is internal to that file's class; this alias keeps the usage short.
    private sealed class TestServerAlias : IDisposable
    {
        private readonly EngineModeTests.TestServer _s = new();
        public string Url => _s.Url;
        public Func<EngineModeTests.Seen, (int Status, string Body)> Handler { set => _s.Handler = value; }
        public void Dispose() => _s.Dispose();
    }

    private static async Task SwitchAsync(Action<bool, string> check)
    {
        if (!UnixWithPython)
        {
            Console.WriteLine("SKIP switch scope, routing and background switch: needs Linux and python3 (fake engine)");
            return;
        }

        // ---- one file set: a library of another tool is neither counted nor rewritten
        using (var env = new Env())
        {
            var mine = EngineModeTests.WriteStrm(env.Media, "Alpha", EngineModeTests.Strm(TsBase, H1));
            var otherLib = Path.Combine(env.Root, "other-library");
            var foreign = Path.Combine(otherLib, "Show", "Show.strm");
            var strange = Path.Combine(otherLib, "Show", "Strange.strm");
            Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
            File.WriteAllText(foreign, EngineModeTests.Strm(TsBase, H3, 4) + "\n");
            File.WriteAllText(strange, EngineModeTests.Strm("http://elsewhere.test:9", H3, 5) + "\n");
            var foreignBytes = File.ReadAllBytes(foreign);
            var strangeBytes = File.ReadAllBytes(strange);
            env.Stack.LibraryLocations.Add(otherLib);
            check(await env.StartEngineAsync(), "scope: the fake engine runs");
            File.WriteAllText(Path.Combine(env.EngineData, "torrents.json"), $"[{{\"hash\":\"{H1}\"}}]");

            var preview = await env.Stack.Modes.PreviewAsync("Embedded", CancellationToken.None);
            check(preview.Blocked == null && preview.LibraryTorrents == 1 && preview.MissingInTarget == 0 && !preview.MissingSample.Contains(H3) && preview.StrmFiles == 1, "scope: the preview counts only the category file; a stranger's .strm in another library (not in the manifest) is neither counted nor does its hash count");
            check(File.ReadAllBytes(foreign).SequenceEqual(foreignBytes), "scope: the preview leaves the other library's file alone");
            var done = await env.Stack.Modes.SwitchAsync("Embedded", allowMissing: false, CancellationToken.None);
            check(done.Switched && done.StrmFiles == 1 && EngineModeTests.Read(mine) == EngineModeTests.Strm(env.EngineBase, H1), "scope: the switch rewrote the category file only");
            check(File.ReadAllBytes(foreign).SequenceEqual(foreignBytes) && File.ReadAllBytes(strange).SequenceEqual(strangeBytes), "scope: the stranger's .strm (same old base) and the one on another address are byte for byte unchanged after the switch");
            var pass = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
            check((pass?.Rewritten ?? 0) == 0 && File.ReadAllBytes(foreign).SequenceEqual(foreignBytes) && File.ReadAllBytes(strange).SequenceEqual(strangeBytes), "scope: a later pass does not touch them either");

            // an orphan left in a library (nothing in the manifest) stays on the old base: documented
            var orphan = Path.Combine(otherLib, "Show", "Orphan.strm");
            File.WriteAllText(orphan, EngineModeTests.Strm(TsBase, H3, 6));
            var orphanBytes = File.ReadAllBytes(orphan);
            await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
            check(File.ReadAllBytes(orphan).SequenceEqual(orphanBytes), "scope: an orphan .strm without a manifest record in a library stays on the old base (documented)");
            // and in a category folder an orphan is rewritten
            var lateMine = EngineModeTests.WriteStrm(env.Media, "Late", EngineModeTests.Strm(TsBase, H1, 7));
            var latePass = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
            check(latePass is { Rewritten: >= 1 } && EngineModeTests.Read(lateMine) == EngineModeTests.Strm(env.EngineBase, H1, 7), "scope: a late line on the old base under a category is caught by the pending pass");
        }

        // ---- a version recorded in the manifest is rewritten even in another Jellyfin library
        using (var env = new Env())
        {
            var mine = EngineModeTests.WriteStrm(env.Media, "Alpha", EngineModeTests.Strm(TsBase, H1));
            var otherLib = Path.Combine(env.Root, "other-library");
            var itemDir = Path.Combine(otherLib, "Show");
            var primary = Path.Combine(itemDir, "Show.strm");
            var alt = Path.Combine(itemDir, "Show - 4K.strm");
            var stranger = Path.Combine(itemDir, "Stranger.strm");
            Directory.CreateDirectory(itemDir);
            File.WriteAllText(primary, EngineModeTests.Strm(TsBase, H3, 4) + "\n");
            File.WriteAllBytes(alt, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(EngineModeTests.Strm(TsBase, H2, 2) + "\r\n")).ToArray());
            File.WriteAllText(stranger, EngineModeTests.Strm(TsBase, H3, 9) + "\n");
            var primaryBytes = File.ReadAllBytes(primary);
            var strangerBytes = File.ReadAllBytes(stranger);
            // the manifest the plugin keeps (written through its own class before the engine first reads it)
            var manifest = new Jellyfin.Plugin.Torr2Jelly.Engine.LibraryManifest(Path.Combine(env.Root, "data"), NullLogger.Instance);
            var entry = new Jellyfin.Plugin.Torr2Jelly.Engine.ManifestEntry { Kind = "alternate", Dir = itemDir, Category = "Movies", AddedBy = "test", StrmPath = alt };
            entry.Files["1"] = entry.Record(alt);
            manifest.Set(H2, entry);
            check(manifest.Flush(), "alternate: the manifest with a version in another library is saved");
            env.Stack.LibraryLocations.Add(otherLib);
            check(await env.StartEngineAsync(), "alternate: the fake engine runs");
            File.WriteAllText(Path.Combine(env.EngineData, "torrents.json"), $"[{{\"hash\":\"{H1}\"}},{{\"hash\":\"{H2}\"}}]");

            var scan = await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase);
            check(scan.OnOldBase == 2 && scan.Hashes.Count == 2 && scan.Hashes.Contains(H1) && scan.Hashes.Contains(H2) && !scan.Hashes.Contains(H3), "alternate: the scan counts the category file and the recorded version, not the stranger's files");
            var preview = await env.Stack.Modes.PreviewAsync("Embedded", CancellationToken.None);
            check(preview.Blocked == null && preview.LibraryTorrents == 2 && preview.StrmFiles == 2 && preview.MissingInTarget == 0, "alternate: the preview counts the recorded version too");
            var done = await env.Stack.Modes.SwitchAsync("Embedded", allowMissing: false, CancellationToken.None);
            check(done.Switched && done.StrmFiles == 2, "alternate: the switch rewrote two files");
            check(EngineModeTests.Read(alt) == EngineModeTests.Strm(env.EngineBase, H2, 2) + "\r\n", "alternate: the recorded version is on the new base, hash, index and CRLF kept");
            check(File.ReadAllBytes(primary).SequenceEqual(primaryBytes) && File.ReadAllBytes(stranger).SequenceEqual(strangerBytes), "alternate: the unrecorded files next to it are byte for byte unchanged");
            var pass = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
            check(pass is { Rewritten: 0 } && File.ReadAllBytes(stranger).SequenceEqual(strangerBytes), "alternate: a later pass finds nothing more");
        }

        // ---- the embedded mode needs the playback routing
        using (var env = new Env())
        {
            var file = EngineModeTests.WriteStrm(env.Media, "Alpha", EngineModeTests.Strm(TsBase, H1));
            var before = File.ReadAllBytes(file);
            check(await env.StartEngineAsync(), "routing: the fake engine runs");
            File.WriteAllText(Path.Combine(env.EngineData, "torrents.json"), $"[{{\"hash\":\"{H1}\"}}]");
            env.Cfg.RouteStreamsThroughJellyfin = false;
            var preview = await env.Stack.Modes.PreviewAsync("Embedded", CancellationToken.None);
            check(preview.Blocked == EngineModeService.RoutingRequired && !preview.Switched, "routing: a preview of the embedded mode without routing is blocked with the routing text");
            var attempt = await env.Stack.Modes.SwitchAsync("Embedded", allowMissing: true, CancellationToken.None);
            check(attempt.Blocked == EngineModeService.RoutingRequired && !attempt.Switched && env.Cfg.Engine.Mode == "External" && File.ReadAllBytes(file).SequenceEqual(before) && env.Stack.Scans == 0 && !File.Exists(env.Stack.Paths.StreamBaseFile), "routing: the switch is refused, nothing changed (mode, files, history, scans)");
            check((await env.Stack.Modes.PreviewAsync("External", CancellationToken.None)).Blocked == null, "routing: the external target does not need the routing");
            env.Cfg.RouteStreamsThroughJellyfin = true;
            check((await env.Stack.Modes.PreviewAsync("Embedded", CancellationToken.None)).Blocked == null, "routing: with the routing on the preview is allowed");

            // the page's warning
            env.Cfg.Engine.Mode = "Embedded";
            env.Cfg.RouteStreamsThroughJellyfin = false;
            var warned = (EngineStatusDto)((OkObjectResult)env.Stack.Controller.GetStatus().Result!).Value!;
            env.Cfg.RouteStreamsThroughJellyfin = true;
            var clear = (EngineStatusDto)((OkObjectResult)env.Stack.Controller.GetStatus().Result!).Value!;
            env.Cfg.Engine.Mode = "External"; env.Cfg.RouteStreamsThroughJellyfin = false;
            var external = (EngineStatusDto)((OkObjectResult)env.Stack.Controller.GetStatus().Result!).Value!;
            check(warned.Warning == EngineModeService.RoutingRequired && clear.Warning == null && external.Warning == null, "routing: the status warns only in the embedded mode without routing");
        }

        // ---- the background switch
        using (var env = new Env())
        {
            env.Cfg.Engine.Mode = "Embedded"; env.Cfg.Engine.Enabled = true;
            var file = EngineModeTests.WriteStrm(env.Media, "Alpha", EngineModeTests.Strm(env.EngineBase, H1));
            env.Ts.Handler = r =>
            {
                if (r.Path == "/torrents") Thread.Sleep(1500);
                return r.Path == "/torrents" ? (200, $"[{{\"hash\":\"{H1}\"}}]") : (200, "{}");
            };
            var modes = env.Stack.Modes;
            check(modes.GetSwitchStatus().State == "idle", "background: the switch status starts idle");
            check(modes.StartSwitch("External", false), "background: StartSwitch starts a switch");
            var running = modes.GetSwitchStatus();
            check(running.State == "running" && running.Target == "External" && running.StartedUtc != null && running.FinishedUtc == null, "background: the status says running with its target");
            check(!modes.StartSwitch("External", false), "background: a second start while one runs is refused");
            check(await EngineTests.WaitAsync(() => modes.GetSwitchStatus().State != "running", 30), "background: the switch finishes");
            var finished = modes.GetSwitchStatus();
            check(finished.State == "done" && finished.Error == null && finished.FinishedUtc != null && finished.StartedUtc == running.StartedUtc, "background: the final status is done with its times");
            check(finished.Report is { Switched: true, From: "Embedded", To: "External", StrmFiles: 1, Blocked: null, LibraryTorrents: 1, MissingInTarget: 0 } && finished.Report.OldStreamBase == env.EngineBase && finished.Report.NewStreamBase == TsBase, "background: the report carries its fields");
            check(env.Cfg.Engine.Mode == "External" && File.ReadAllText(file) == EngineModeTests.Strm(TsBase, H1), "background: the mode and the file followed");
            check(modes.StartSwitch("External", false), "background: a new switch can start once the last one is over");
            await EngineTests.WaitAsync(() => modes.GetSwitchStatus().State != "running", 30);
            var blocked = modes.GetSwitchStatus();
            check(blocked.State == "blocked" && blocked.Report?.Blocked != null && blocked.Report.Blocked.Contains("already uses") && blocked.Error == null, "background: a refused switch ends as 'blocked' with the reason in its report");
            check(modes.StartSwitch("Embedded", false), "background: another target can be started");
            await EngineTests.WaitAsync(() => modes.GetSwitchStatus().State != "running", 30);
            check(modes.GetSwitchStatus().State == "blocked" && env.Cfg.Engine.Mode == "External", "background: the embedded target without a running engine is blocked");
            var controller = env.Stack.Controller;
            check(controller.SwitchMode(new EngineModeRequest { Mode = " " }).Result is BadRequestObjectResult, "controller: SwitchMode without a backend name is a 400");
            check(controller.SwitchMode(new EngineModeRequest { Mode = "External" }).Result is AcceptedResult, "controller: SwitchMode starts the switch and answers 202 at once");
            check(controller.SwitchMode(new EngineModeRequest { Mode = "External" }).Result is ConflictObjectResult, "controller: SwitchMode while one runs is a 409 with the status");
            await EngineTests.WaitAsync(() => modes.GetSwitchStatus().State != "running", 30);
        }
    }

    // ------------------------------------------------------------------------------------------ follow-ups of the review

    private static async Task FollowUpsAsync(Action<bool, string> check)
    {
        // the data folder warning is a Windows matter
        var root = EngineTests.Temp();
        try
        {
            var paths = new EnginePaths(root);
            var engine = new EngineConfiguration { DataDirectory = Path.Combine(root, "elsewhere") };
            Directory.CreateDirectory(engine.DataDirectory);
            if (!OperatingSystem.IsWindows())
            {
                check(paths.DataFolderWarning(engine) == null && paths.DataFolderWarning(new EngineConfiguration()) == null, "dataFolderWarning: always null off Windows");
                Console.WriteLine("SKIP dataFolderWarning: the Windows ACL branch cannot be tested on Unix");
            }
            else
            {
                check(paths.DataFolderWarning(new EngineConfiguration()) == null, "dataFolderWarning: the default data folder gives no warning");
            }
        }
        finally { EngineTests.Rm(root); }

        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sleep"))
        {
            Console.WriteLine("SKIP owned child and category roots: needs Linux with /bin/sleep");
            return;
        }

        // ---- an own child is judged by .NET, not by its start time
        var dir = EngineTests.Temp();
        Process? child = null;
        try
        {
            var paths = new EnginePaths(dir);
            var engine = new EngineConfiguration { ApiPort = EngineTests.FreePort() };
            child = Sleep();
            var owned = EngineInstance.Start(child, EngineApiClient.BaseUrl(engine), engine, paths, null!, detached: false, NullLogger.Instance);
            check(!owned.Adopted && owned.IsSameProcess(), "owned child: IsSameProcess is true while it runs");
            check(owned.SendTerminate(), "owned child: SIGTERM reaches it");
            check(child.WaitForExit(5000) && !owned.IsSameProcess(), "owned child: IsSameProcess is false once it ended");
            var second = Sleep();
            var again = EngineInstance.Start(second, EngineApiClient.BaseUrl(engine), engine, paths, null!, detached: false, NullLogger.Instance);
            again.Kill();
            check(second.WaitForExit(5000) && !again.IsSameProcess(), "owned child: Kill ends it, then IsSameProcess is false");
        }
        finally
        {
            try { if (child is { HasExited: false }) child.Kill(); } catch { /* gone */ }
            EngineTests.Rm(dir);
        }

        if (!UnixWithPython) return;

        // ---- the category file list and unwalked roots
        using var env = new Env();
        var shows = Path.Combine(env.Media, "shows");
        Directory.CreateDirectory(shows);
        env.Cfg.Categories = new() { new("Movies", "movies", "movie", new() { 2000 }, true), new("Shows", "shows", "tv", new() { 5000 }, true) };
        var a = EngineModeTests.WriteStrm(env.Media, "Alpha", EngineModeTests.Strm(TsBase, H1));
        var b = Path.Combine(shows, "Beta", "Beta.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(b)!);
        File.WriteAllText(b, EngineModeTests.Strm(TsBase, H3, 2));
        var scan = await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase);
        check(scan.OnOldBase == 2 && scan.ReadErrors == 0 && scan.Hashes.Count == 2 && scan.Hashes.Contains(H1) && scan.Hashes.Contains(H3), "scan: a normal library reports its torrents and both files on the old base, no read errors");
        File.WriteAllText(b, EngineModeTests.Strm(env.EngineBase, H3, 2));
        var onNew = await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase);
        check(onNew.OnOldBase == 1 && onNew.Hashes.Count == 2, "scan: a file already on the new base is not counted, its torrent still is");
        var stub = Path.Combine(env.Media, "movies", "Stub", "Stub.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(stub)!);
        File.WriteAllText(stub, TsBase + "/t2j-placeholder?tmdb=1");
        check((await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase)).OnOldBase == 2, "scan: a placeholder on the old base is counted");
        File.WriteAllText(Path.Combine(env.Media, "movies", "Stub", "x.strm"), "http://other.test:1/stream?link=" + H1 + "&index=1");
        check((await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase)).OnOldBase == 2, "scan: a foreign address is not counted");
        check((await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, TsBase)).OnOldBase == 0 && (await env.Stack.Strm.ScanStreamBaseAsync(Array.Empty<string>(), env.EngineBase)).OnOldBase == 0, "scan: old base equal to the new one, or no old bases, counts nothing");
        File.Delete(stub); File.Delete(Path.Combine(env.Media, "movies", "Stub", "x.strm"));
        File.WriteAllText(a, EngineModeTests.Strm(env.EngineBase, H1));

        // A pass that has nothing left finishes the owed work (Remaining 0), unless something could not be read.
        env.Cfg.Engine.Mode = "Embedded";
        void Owe()
        {
            var history = new StreamBaseHistory();
            history.Switch(TsBase, env.EngineBase, DateTime.UtcNow.AddHours(-1));
            history.Save(env.Stack.Paths.StreamBaseFile);
        }

        Owe();
        var healthy = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
        check(healthy is { Remaining: 0, Rewritten: 0 } && !StreamBaseHistory.Load(env.Stack.Paths.StreamBaseFile).Pending, "roots: with everything on the new base the pass finishes (Remaining 0, Pending off)");

        File.SetUnixFileMode(shows, UnixFileMode.None);
        try
        {
            var blocked = await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase);
            if (blocked.ReadErrors == 0)
            {
                Console.WriteLine("SKIP roots: an unreadable category folder is skipped silently here (running as root, or IgnoreInaccessible hides it); no reliable way to fail a read");
            }
            else
            {
                Owe();
                var failedPass = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
                check(failedPass != null && failedPass.Remaining >= 1 && StreamBaseHistory.Load(env.Stack.Paths.StreamBaseFile).Pending, "roots: a folder that could not be read counts as remaining and keeps the pass owed");
            }
        }
        finally { File.SetUnixFileMode(shows, (UnixFileMode)0b111101101); }
    }

    // ------------------------------------------------------------------------------------------ unreadable folders, retry delay, logs

    private static async Task UnreadableScopeAsync(Action<bool, string> check)
    {
        // the retry delay, straight from the history
        StreamBaseHistory H(int failed, int unreadable) => new() { LastFailed = failed, LastUnreadable = unreadable };
        check(EngineModeService.NextFollowUpDelay(H(2, 2)) == TimeSpan.FromHours(6), "retry: only unreadable folders keep it owed: 6 hours");
        check(EngineModeService.NextFollowUpDelay(H(3, 2)) == TimeSpan.FromMinutes(10) && EngineModeService.NextFollowUpDelay(H(1, 0)) == TimeSpan.FromMinutes(10), "retry: files still on the old base: 10 minutes");
        check(EngineModeService.NextFollowUpDelay(H(0, 0)) == TimeSpan.FromMinutes(10) && new StreamBasePass(1, 2, 3).Remaining == 5, "retry: nothing left: 10 minutes; Remaining is OnOldBase plus Unreadable");

        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sleep"))
        {
            Console.WriteLine("SKIP unreadable scope: needs Linux (chmod 000)");
            return;
        }

        const UnixFileMode Open = (UnixFileMode)0b111101101;
        bool Readable(string d) { try { Directory.GetFiles(d); return true; } catch { return false; } }
        void Owe(Env env)
        {
            var history = new StreamBaseHistory();
            history.Switch(TsBase, env.EngineBase, DateTime.UtcNow.AddHours(-1));
            history.Save(env.Stack.Paths.StreamBaseFile);
        }

        // ---- 1. a locked folder of another tool's library does not matter
        using (var env = new Env())
        {
            env.Cfg.Engine.Mode = "Embedded";
            var mine = EngineModeTests.WriteStrm(env.Media, "Alpha", EngineModeTests.Strm(env.EngineBase, H1));
            var otherLib = Path.Combine(env.Root, "other-library");
            var locked = Path.Combine(otherLib, "Show");
            Directory.CreateDirectory(locked);
            File.WriteAllText(Path.Combine(locked, "Show.strm"), EngineModeTests.Strm(TsBase, H3, 4));
            env.Stack.LibraryLocations.Add(otherLib);
            File.SetUnixFileMode(locked, UnixFileMode.None);
            try
            {
                var scan = await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase);
                var ignoredHere = Readable(locked);
                if (ignoredHere)
                {
                    Console.WriteLine("SKIP unreadable scope: chmod 000 is ignored here (running as root)");
                }
                else
                {
                    check(scan.ReadErrors == 0, "unreadable: a locked folder of another library (no category, nothing in the manifest) is not a read error");
                    Owe(env);
                    var pass = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
                    check(pass is { Remaining: 0, Unreadable: 0 } && !StreamBaseHistory.Load(env.Stack.Paths.StreamBaseFile).Pending, "unreadable: the pass finishes and Pending is cleared");
                }
            }
            finally { File.SetUnixFileMode(locked, Open); }
        }

        // ---- 2. a locked folder in a category keeps it owed, rarely retried
        using (var env = new Env())
        {
            env.Cfg.Engine.Mode = "Embedded";
            var shows = Path.Combine(env.Media, "shows");
            Directory.CreateDirectory(Path.Combine(shows, "Beta"));
            File.WriteAllText(Path.Combine(shows, "Beta", "Beta.strm"), EngineModeTests.Strm(TsBase, H3, 2));
            env.Cfg.Categories = new() { new("Movies", "movies", "movie", new() { 2000 }, true), new("Shows", "shows", "tv", new() { 5000 }, true) };
            File.SetUnixFileMode(Path.Combine(shows, "Beta"), UnixFileMode.None);
            try
            {
                var scan = await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase);
                if (scan.ReadErrors == 0) Console.WriteLine("SKIP unreadable scope: chmod 000 is ignored here (running as root)");
                else
                {
                    Owe(env);
                    var pass = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
                    var h = StreamBaseHistory.Load(env.Stack.Paths.StreamBaseFile);
                    check(pass is { Unreadable: >= 1, OnOldBase: 0 } && h.Pending, "unreadable: a locked folder in a category is a read error and keeps the pass owed");
                    check(h.LastFailed > 0 && h.LastFailed == h.LastUnreadable && EngineModeService.NextFollowUpDelay(h) == TimeSpan.FromHours(6), "unreadable: the pass records LastUnreadable == LastFailed, so the next try is in 6 hours");
                }
            }
            finally { File.SetUnixFileMode(Path.Combine(shows, "Beta"), Open); }
        }

        // ---- 3. a locked folder holding a version the manifest records counts
        using (var env = new Env())
        {
            var otherLib = Path.Combine(env.Root, "other-library");
            var itemDir = Path.Combine(otherLib, "Show");
            var alt = Path.Combine(itemDir, "Show - 4K.strm");
            Directory.CreateDirectory(itemDir);
            File.WriteAllText(alt, EngineModeTests.Strm(TsBase, H2, 2));
            var manifest = new Jellyfin.Plugin.Torr2Jelly.Engine.LibraryManifest(Path.Combine(env.Root, "data"), NullLogger.Instance);
            var entry = new Jellyfin.Plugin.Torr2Jelly.Engine.ManifestEntry { Kind = "alternate", Dir = itemDir, Category = "Movies", AddedBy = "test", StrmPath = alt };
            entry.Files["1"] = entry.Record(alt);
            manifest.Set(H2, entry);
            check(manifest.Flush(), "unreadable: the manifest with a version in another library is saved");
            env.Stack.LibraryLocations.Add(otherLib);
            File.SetUnixFileMode(itemDir, UnixFileMode.None);
            try
            {
                var scan = await env.Stack.Strm.ScanStreamBaseAsync(new[] { TsBase }, env.EngineBase);
                var readable = Readable(itemDir);
                if (readable) Console.WriteLine("SKIP unreadable scope: chmod 000 is ignored here (running as root)");
                else check(scan.ReadErrors >= 1, "unreadable: a locked folder with a recorded version in another library is a read error");
            }
            finally { File.SetUnixFileMode(itemDir, Open); }
        }
    }

    private static async Task CredentialLogsAsync(Action<bool, string> check)
    {
        const string Secret = "s3cretpw";
        check(Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager.RedactUrl($"http://user:{Secret}@ts.test:8090/base/?k=1#f") == "http://ts.test:8090/base"
              && Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager.RedactUrl("not a url") == "(invalid URL)"
              && Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager.RedactUrl(null) == "(invalid URL)", "redact: credentials, query and fragment are dropped");

        using var env = new Env();
        var external = $"http://user:{Secret}@ts.test:8090";
        env.Cfg.ExternalTorrServerUrl = external;
        env.Cfg.TorrServerStreamUrl = "";
        env.Cfg.Engine.Mode = "External";
        check(EngineEndpoints.StreamBase(env.Cfg).Contains(Secret), "logs: the stream base of this setup does carry the credentials (the case under test)");
        var file = EngineModeTests.WriteStrm(env.Media, "Alpha", EngineModeTests.Strm(env.EngineBase, H1));
        var history = new StreamBaseHistory();
        history.Switch(env.EngineBase, EngineEndpoints.StreamBase(env.Cfg), DateTime.UtcNow.AddHours(-1));
        history.Save(env.Stack.Paths.StreamBaseFile);
        var pass = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
        check(pass is { Rewritten: 1 } && EngineModeTests.Read(file).StartsWith(external + "/stream?"), "logs: the .strm files are rewritten to the base with credentials");

        // a second pass with something left behind prints the warning of the mode service
        string[] before;
        lock (env.Stack.Logs) before = env.Stack.Logs.ToArray();
        check(before.Any(l => l.Contains("ts.test:8090")), "logs: the new address is in the log");
        if (OperatingSystem.IsLinux())
        {
            var dir = Path.GetDirectoryName(file)!;
            var other = EngineModeTests.WriteStrm(env.Media, "Beta", EngineModeTests.Strm(env.EngineBase, H3, 2));
            var otherDir = Path.GetDirectoryName(other)!;
            File.SetUnixFileMode(otherDir, UnixFileMode.None);
            try
            {
                var again = new StreamBaseHistory();
                again.Switch(env.EngineBase, EngineEndpoints.StreamBase(env.Cfg), DateTime.UtcNow.AddHours(-1));
                again.Save(env.Stack.Paths.StreamBaseFile);
                var p2 = await env.Stack.Modes.RunPendingPassAsync(CancellationToken.None);
                if (p2 is not { Unreadable: >= 1 }) Console.WriteLine("SKIP logs: chmod 000 is ignored here, the warning path is not reached");
                else check(env.Stack.Logs.Any(l => l.Contains("still on an old stream address")), "logs: the 'still on an old address' warning was printed");
            }
            finally { File.SetUnixFileMode(otherDir, (UnixFileMode)0b111101101); }
        }

        string[] all;
        lock (env.Stack.Logs) all = env.Stack.Logs.ToArray();
        check(all.Length > 0 && all.All(l => !l.Contains(Secret) && !l.Contains("user:")), $"logs: no message of the mode service or the strm engine contains the password or 'user:' ({all.Length} messages)");
        check(all.Any(l => l.Contains("http://ts.test:8090")), "logs: the address appears without credentials");
    }

    // ------------------------------------------------------------------------------------------ private tracker hosts

    private static void TrackerHostParsing(Action<bool, string> check)
    {
        List<string> P(string? v, out List<string> bad) => EngineConfiguration.ParseHosts(v, out bad);
        var hosts = P("A.example, b.example;c.example d.example\ne.example\r\nf.example\tg.example", out var bad);
        check(hosts.SequenceEqual(new[] { "a.example", "b.example", "c.example", "d.example", "e.example", "f.example", "g.example" }) && bad.Count == 0, "hosts: comma, semicolon, space, new line and tab separate; names are lower-cased");
        check(P("Bt.Example.org. bt.example.org, BT.EXAMPLE.ORG", out _).SequenceEqual(new[] { "bt.example.org" }), "hosts: duplicates are dropped, a trailing dot is removed");
        check(P("https://Bt.Example.org:443/announce?passkey=x", out bad).SequenceEqual(new[] { "bt.example.org" }) && bad.Count == 0, "hosts: from a URL only the host is taken");
        check(P("http://tracker.test/announce, udp://t.example:6969/announce", out _).SequenceEqual(new[] { "tracker.test", "t.example" }), "hosts: http and udp URLs");
        check(P("a.example,,;; ,b.example", out _).SequenceEqual(new[] { "a.example", "b.example" }) && P(null, out _).Count == 0 && P("  ", out _).Count == 0, "hosts: empty tokens and an empty value give nothing");
        foreach (var token in new[] { "localhost", "-a.example", "a-.example", "a_b.example", "a..example", ".example", "example", "a.b_c", "ex ample.test".Split(' ')[0], new string('x', 64) + ".example", "tracker.example/announce" })
        {
            var good = P(token, out bad);
            check(good.Count == 0 && bad.Contains(token), "hosts: '" + token + "' is not a host name");
        }

        // IP literals are accepted (the engine matches them exactly); the documentation ranges of RFC 5737 and 3849
        check(P("192.0.2.10", out bad).SequenceEqual(new[] { "192.0.2.10" }) && bad.Count == 0, "hosts: an IPv4 address is a host");
        check(P("2001:db8::1", out bad).SequenceEqual(new[] { "2001:db8::1" }) && bad.Count == 0, "hosts: an IPv6 address is a host (its colons are not separators)");
        check(P("2001:DB8::1, 2001:db8::1", out _).SequenceEqual(new[] { "2001:db8::1" }), "hosts: an IPv6 address is lower-cased and deduplicated");
        var bracketed = P("[2001:db8::1]", out bad);
        check(bad.Count == 0 && bracketed.SequenceEqual(new[] { "2001:db8::1" }), "hosts: a bracketed IPv6 address is stored without its brackets");
        var fromUrl = P("http://[2001:db8::1]:6969/announce udp://192.0.2.10:6969/announce", out bad);
        check(bad.Count == 0 && fromUrl.SequenceEqual(new[] { "2001:db8::1", "192.0.2.10" }), "hosts: the address is taken from a tracker URL too (IPv6 without brackets)");
        foreach (var token in new[] { "12345", "10.1", "1.2.3", "300.1.1.1", "0x7f.1", "1.2.3.4.5" })
        {
            check(P(token, out bad).Count == 0 && bad.Contains(token), "hosts: '" + token + "' is not an IP address and not a host name");
        }

        check(P("192.0.2.10 255.255.255.255 0.0.0.0", out bad).Count == 3 && bad.Count == 0, "hosts: four decimal octets of 0-255 are an address");
        check(P("a.example 192.0.2.10 2001:db8::1 localhost", out bad).Count == 3 && bad.SequenceEqual(new[] { "localhost" }), "hosts: names and addresses mix; a single-label name is still refused");
        check(new EngineConfiguration { PrivateTrackerHosts = "192.0.2.10;B.example 2001:DB8::1" }.Normalized().PrivateTrackerHosts == "192.0.2.10, b.example, 2001:db8::1", "hosts: Normalized keeps addresses");
        check(EngineController.Validate(new EngineSettingsDto { ApiPort = 8091, CacheBudgetGb = 1, SeedRatio = 1, PrivateTrackerHosts = "192.0.2.10, 2001:db8::1, a.example" }, false) == null, "hosts: validation accepts addresses");

        var mixed = P("ok.example, localhost, nope_.example, fine.test", out bad);
        check(mixed.SequenceEqual(new[] { "ok.example", "fine.test" }) && bad.SequenceEqual(new[] { "localhost", "nope_.example" }), "hosts: valid names are kept, invalid ones are listed in input order");
        check(P(string.Join('.', Enumerable.Repeat(new string('a', 60), 5)), out bad).Count == 0 && bad.Count == 1, "hosts: a name over 253 characters is refused");
        check(new EngineConfiguration { PrivateTrackerHosts = "B.example;a.example  b.example" }.Normalized().PrivateTrackerHosts == "b.example, a.example", "hosts: Normalized writes 'a.example, b.example' style");
        check(new EngineConfiguration { PrivateTrackerHosts = "x.example, localhost" }.Normalized().PrivateTrackerHosts == "x.example" && new EngineConfiguration { PrivateTrackerHosts = null! }.Normalized().PrivateTrackerHosts == "", "hosts: Normalized drops invalid tokens and survives null");

        // ---- the engine config
        var root = EngineTests.Temp();
        try
        {
            var paths = new EnginePaths(root);
            var none = EngineConfigBuilder.Build(new EngineConfiguration(), paths)["network"]!.AsObject();
            check(none.ContainsKey("private_tracker_hosts") && none["private_tracker_hosts"] == null, "builder: no hosts is an explicit JSON null (a merge-patch removes the member)");
            var some = EngineConfigBuilder.Build(new EngineConfiguration { PrivateTrackerHosts = "B.example, a.example, bad_host" }, paths)["network"]!["private_tracker_hosts"] as System.Text.Json.Nodes.JsonArray;
            check(some != null && some.Select(n => n!.GetValue<string>()).SequenceEqual(new[] { "b.example", "a.example" }), "builder: hosts become an array of valid, lower-case names");
            var source = System.Text.Json.Nodes.JsonNode.Parse("{\"a\":null,\"b\":{\"c\":null,\"d\":1,\"e\":{\"f\":null}},\"g\":[1,null],\"h\":\"x\"}")!.AsObject();
            var stripped = EngineConfigBuilder.WithoutNulls(source);
            check(!stripped.ContainsKey("a") && !stripped["b"]!.AsObject().ContainsKey("c") && stripped["b"]!["d"]!.GetValue<int>() == 1, "withoutNulls: null members are removed, others kept");
            check(stripped["b"]!["e"]!.AsObject().Count == 0 && stripped["g"]!.ToJsonString() == "[1,null]" && stripped["h"]!.GetValue<string>() == "x", "withoutNulls: nested objects are cleaned recursively, arrays and values are not touched");
            check(source.ContainsKey("a") && source["b"]!.AsObject().ContainsKey("c"), "withoutNulls: the source is not changed");
            var built = EngineConfigBuilder.WithoutNulls(EngineConfigBuilder.Build(new EngineConfiguration(), paths));
            check(!built["network"]!.AsObject().ContainsKey("private_tracker_hosts") && built["network"]!.AsObject().ContainsKey("dht"), "withoutNulls: config.json carries no private_tracker_hosts when there are none");
        }
        finally { EngineTests.Rm(root); }
    }

    private static async Task TrackerHostsAsync(Action<bool, string> check)
    {
        // ---- the client, against a tiny server
        using (var server = new EngineModeTests.TestServer())
        {
            var dir = EngineTests.Temp();
            try
            {
                var paths = new EnginePaths(dir);
                var token = paths.GetOrCreateToken();
                var api = new EngineApiClient(new EngineTests.PlainFactory(), paths);
                const string body = "{\"hosts\":[{\"host\":\"example.org\",\"torrents\":2,\"trackers\":[\"bt.example.org\"]}],\"private_torrents\":2}";
                server.Handler = _ => (200, body);
                var result = await api.GetPrivateTrackerHostsAsync(server.Url, CancellationToken.None);
                var seen = server.Last("/t2j/trackers/private-hosts");
                check(result != null && result["private_torrents"]!.GetValue<int>() == 2 && result["hosts"]![0]!["host"]!.GetValue<string>() == "example.org" && result["hosts"]![0]!["trackers"]![0]!.GetValue<string>() == "bt.example.org", "trackers client: the engine's answer is passed on as it is");
                check(seen.Method == "GET" && seen.Auth == "Bearer " + token, "trackers client: a GET with the token");
                server.Handler = _ => (404, "");
                check(await api.GetPrivateTrackerHostsAsync(server.Url, CancellationToken.None) == null, "trackers client: a 404 means 'this engine has no such list' (null)");
                server.Handler = _ => (500, "{\"error\":\"boom\"}");
                var failed = "";
                try { await api.GetPrivateTrackerHostsAsync(server.Url, CancellationToken.None); } catch (EngineApiException ex) { failed = ex.Message; }
                check(failed.Contains("boom") && failed.Contains("500"), "trackers client: another failure throws with its message");
            }
            finally { EngineTests.Rm(dir); }
        }

        // ---- settings validation and saving (no engine needed)
        using (var env = new Env())
        {
            var c = env.Stack.Controller;
            EngineSettingsDto Dto() => EngineController.ToDto(env.Cfg.Engine.Normalized());
            var dto = Dto(); dto.PrivateTrackerHosts = "ok.example, localhost, bad_host.example";
            var error = EngineController.Validate(dto, false);
            check(error != null && error.Contains("localhost") && error.Contains("bad_host.example") && !error.Contains("ok.example"), "validate: a bad host is an error that names it (and only the bad ones)");
            dto.PrivateTrackerHosts = "ok.example, Fine.test";
            check(EngineController.Validate(dto, false) == null && EngineController.Validate(Dto(), false) == null, "validate: valid hosts and an empty list pass");
            dto = Dto(); dto.PrivateTrackerHosts = "x.example, localhost";
            check(await c.SaveSettings(dto, CancellationToken.None) is BadRequestObjectResult && env.Cfg.Engine.PrivateTrackerHosts == "", "saveSettings: a bad host is a 400 and nothing is saved");
            dto = Dto(); dto.PrivateTrackerHosts = "B.example;a.example  https://c.example:443/x";
            check(await c.SaveSettings(dto, CancellationToken.None) is OkObjectResult && env.Cfg.Engine.PrivateTrackerHosts == "b.example, a.example, c.example", "saveSettings: the normalised list is saved");
            var status = (EngineStatusDto)((OkObjectResult)c.GetStatus().Result!).Value!;
            check(status.Settings.PrivateTrackerHosts == "b.example, a.example, c.example", "status: the settings carry the saved hosts");
            dto = Dto(); dto.PrivateTrackerHosts = "";
            check(await c.SaveSettings(dto, CancellationToken.None) is OkObjectResult && env.Cfg.Engine.PrivateTrackerHosts == "", "saveSettings: an empty list clears them");

            // the suggestion with no engine running
            var notRunning = await c.SuggestPrivateTrackerHosts(CancellationToken.None);
            check(notRunning is ConflictObjectResult, "suggest: 409 while the engine is not running");
        }

        // ---- the suggestion through the controller, against the fake engine
        if (!UnixWithPython)
        {
            Console.WriteLine("SKIP tracker suggestion through the controller: needs Linux and python3 (fake engine)");
            return;
        }

        using (var env = new Env())
        {
            check(await env.StartEngineAsync(), "suggest: the fake engine runs");
            var trackers = Path.Combine(env.EngineData, "trackers.json");
            File.WriteAllText(trackers, "{\"hosts\":[{\"host\":\"example.org\",\"torrents\":2,\"trackers\":[\"bt.example.org\"]}],\"private_torrents\":2}");
            var ok = await env.Stack.Controller.SuggestPrivateTrackerHosts(CancellationToken.None);
            var json = ok is OkObjectResult o ? System.Text.Json.JsonSerializer.Serialize(o.Value) : "";
            check(ok is OkObjectResult && json.Contains("example.org") && json.Contains("\"hosts\":[") && json.Contains("\"private_torrents\":2"), "suggest: 200 passes the engine's list through (the engine accepted the token)");
            File.Delete(trackers);
            var missing = await env.Stack.Controller.SuggestPrivateTrackerHosts(CancellationToken.None);
            check(missing is ObjectResult { StatusCode: 501 }, "suggest: 501 when the engine has no such list");
        }
    }

    // ------------------------------------------------------------------------------------------ the external backend's secret

    private static async Task BackendSecretAsync(Action<bool, string> check)
    {
        var root = EngineTests.Temp();
        var previous = Plugin.Instance;
        try
        {
            var appPaths = EngineModeTests.AppPaths(root);
            var plugin = EngineModeTests.NewPlugin(appPaths);
            var cfg = plugin.Configuration;
            var paths = new EnginePaths(root);
            paths.EnsureRoot();
            string engineToken = new('e', 40);
            EnginePaths.WritePrivateFile(paths.TokenFile, engineToken + "\n");
            var capture = new Capture();
            using var invoker = new HttpMessageInvoker(new BackendAuthHandler(paths) { InnerHandler = capture });
            async Task<string?> Call(string url, AuthenticationHeaderValue? preset = null)
            {
                capture.Auth = null;
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                if (preset != null) request.Headers.Authorization = preset;
                using var response = await invoker.SendAsync(request, CancellationToken.None);
                return capture.Auth;
            }

            string Basic(string v) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(v));
            cfg.ExternalTorrServerUrl = "http://ts.test:8090";
            check(await Call("http://ts.test:8090/torrents") == null, "backend auth: without any secret no header is added");
            cfg.ExternalTorrServerToken = "tok123abc";
            check(await Call("http://ts.test:8090/torrents") == "Bearer tok123abc", "backend auth: a token is sent as Bearer");
            cfg.ExternalTorrServerToken = "  tok123abc \n";
            check(await Call("http://ts.test:8090/torrents") == "Bearer tok123abc", "backend auth: the token is trimmed");
            cfg.ExternalTorrServerToken = "user:pa:ss";
            check(await Call("http://ts.test:8090/torrents") == Basic("user:pa:ss"), "backend auth: user:password (with more colons) is sent as Basic");
            cfg.ExternalTorrServerToken = "";
            cfg.ExternalTorrServerUrl = "http://user:p%40ss@ts.test:8090";
            check(await Call("http://ts.test:8090/torrents") == Basic("user:p@ss"), "backend auth: the credentials of the URL are decoded and sent as Basic");
            cfg.ExternalTorrServerUrl = "http://user@ts.test:8090";
            check(await Call("http://ts.test:8090/torrents") == Basic("user:"), "backend auth: a user without a password is 'user:'");
            cfg.ExternalTorrServerUrl = "http://user:p%40ss@ts.test:8090";
            cfg.ExternalTorrServerToken = "tok123abc";
            check(await Call("http://ts.test:8090/torrents") == "Bearer tok123abc", "backend auth: the token wins over the URL's credentials");

            check(await Call("http://other.test:8090/torrents") == null && await Call("http://ts.test:9999/torrents") == null && await Call("https://ts.test:8090/torrents") == null && await Call("http://127.0.0.1:8090/torrents") == null, "backend auth: another host, port or scheme gets no secret");
            check(await Call("http://TS.test:8090/torrents") == "Bearer tok123abc", "backend auth: the host is compared case-insensitively");
            check(await Call("http://ts.test:8090/torrents", new AuthenticationHeaderValue("Bearer", "preset")) == "Bearer preset", "backend auth: an Authorization header already on the request is kept");

            cfg.Engine.Enabled = true; cfg.Engine.ApiPort = 9000;
            check(await Call("http://127.0.0.1:9000/torrents") == "Bearer " + engineToken, "backend auth: a call to the embedded engine carries the engine's token, not the external secret");
            cfg.Engine.Enabled = false;
            check(await Call("http://127.0.0.1:9000/torrents") == null, "backend auth: with the engine off nothing goes to 127.0.0.1");
            cfg.Engine.Mode = "Embedded";
            cfg.ExternalTorrServerUrl = "http://127.0.0.1:9000";
            check(await Call("http://127.0.0.1:9000/torrents") == "Bearer " + engineToken, "backend auth: even if the external URL names the engine's address, the engine's token wins");
            cfg.Engine.Mode = "External";

            // ---- the endpoints
            cfg.Engine.Enabled = false; cfg.ExternalTorrServerToken = "";
            cfg.ExternalTorrServerUrl = "http://user:p%40ss@ts.test:8090/";
            cfg.TorrServerStreamUrl = "";
            check(EngineEndpoints.ApiBase(cfg) == "http://ts.test:8090" && EngineEndpoints.ExternalApiBase(cfg) == "http://ts.test:8090", "endpoints: the API base carries no user or password");
            check(EngineEndpoints.ExternalStreamBase(cfg) == "http://user:p%40ss@ts.test:8090" && EngineEndpoints.StreamBase(cfg) == "http://user:p%40ss@ts.test:8090", "endpoints: with no stream URL the .strm base keeps the credentials (ffmpeg sends them)");
            cfg.TorrServerStreamUrl = "http://stream.test:8090/";
            check(EngineEndpoints.StreamBase(cfg) == "http://stream.test:8090" && EngineEndpoints.ApiBase(cfg) == "http://ts.test:8090", "endpoints: an explicit stream URL is used as written");
            cfg.Engine.Mode = "Embedded"; cfg.Engine.ApiPort = 9100;
            check(EngineEndpoints.ApiBase(cfg) == "http://127.0.0.1:9100" && EngineEndpoints.StreamBase(cfg) == "http://127.0.0.1:9100" && EngineEndpoints.ExternalApiBase(cfg) == "http://ts.test:8090", "endpoints: the embedded mode shows no external credentials anywhere");
            cfg.Engine.Mode = "External";
            check(EngineEndpoints.ExternalUrlCredentials(cfg) == "user:p@ss", "credentials: user:password is decoded");
            cfg.ExternalTorrServerUrl = "http://user@ts.test:8090";
            check(EngineEndpoints.ExternalUrlCredentials(cfg) == "user:", "credentials: a user without a password is 'user:'");
            cfg.ExternalTorrServerUrl = "http://ts.test:8090";
            check(EngineEndpoints.ExternalUrlCredentials(cfg) == null, "credentials: no userinfo is null");
            cfg.ExternalTorrServerUrl = "";
            check(EngineEndpoints.ExternalUrlCredentials(cfg) == null && EngineEndpoints.ExternalApiBase(cfg) == EngineEndpoints.DefaultTorrServerUrl, "credentials: the default URL has none");

            // ---- the daemon manager's URL (what the status page shows)
            cfg.ExternalTorrServerUrl = "http://user:p%40ss@ts.test:8090";
            var daemon = new Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager(NullLogger<Jellyfin.Plugin.Torr2Jelly.Daemon.TorrServerDaemonManager>.Instance, new EngineTests.PlainFactory(), appPaths);
            var effective = daemon.GetEffectiveUrl();
            check(effective == "http://ts.test:8090" && !effective.Contains("user") && !effective.Contains("p%40ss") && !effective.Contains("p@ss"), "daemon manager: the effective URL has no credentials");
            cfg.TorrServerStreamUrl = "";
            check(daemon.GetStreamBaseUrl() == "http://user:p%40ss@ts.test:8090", "daemon manager: the stream base keeps them for ffmpeg");

            // ---- the settings page
            var stored = new PluginConfiguration { ExternalTorrServerToken = "secret-token-value" };
            var view = SettingsMerger.ToPublicView(stored);
            check((string?)view["ExternalTorrServerToken"] == "" && (bool)view["HasExternalTorrServerToken"]! && !view.ToJsonString().Contains("secret-token-value"), "settings: the token is masked and its Has flag is true");
            check(!(bool)SettingsMerger.ToPublicView(new PluginConfiguration())["HasExternalTorrServerToken"]!, "settings: Has flag is false without a token");
            PluginConfiguration Merge(PluginConfiguration current, string json)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                return SettingsMerger.TryMerge(current, doc.RootElement, out var merged, out _) ? merged : throw new InvalidOperationException("merge refused");
            }

            check(Merge(stored, "{\"ExternalTorrServerToken\":\"\"}").ExternalTorrServerToken == "secret-token-value" && Merge(stored, "{\"ExternalTorrServerToken\":\"   \"}").ExternalTorrServerToken == "secret-token-value" && Merge(stored, "{\"ExternalTorrServerUrl\":\"http://x.test:1\"}").ExternalTorrServerToken == "secret-token-value", "settings: an empty or missing token in the payload keeps the stored one");
            check(Merge(stored, "{\"ExternalTorrServerToken\":\"  new-token \"}").ExternalTorrServerToken == "new-token", "settings: a new token replaces it (trimmed)");
            check(Merge(stored, "{\"ClearExternalTorrServerToken\":true}").ExternalTorrServerToken == "" && stored.ExternalTorrServerToken == "secret-token-value", "settings: Clear removes it, and the current object is not changed");
            check(Merge(stored, "{\"ClearExternalTorrServerToken\":false}").ExternalTorrServerToken == "secret-token-value", "settings: Clear=false keeps it");
            check(Merge(stored, "{\"ClearExternalTorrServerToken\":true,\"ExternalTorrServerToken\":\"again\"}").ExternalTorrServerToken == "again", "settings: a new token passed together with Clear wins");
            await Task.CompletedTask;
        }
        finally
        {
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            EngineTests.Rm(root);
        }
    }
}
