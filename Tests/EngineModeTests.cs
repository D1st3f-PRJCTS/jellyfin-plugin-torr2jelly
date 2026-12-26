using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Switching the backend (EngineModeService), EngineController actions and EngineApiClient. Synthetic data only.</summary>
public static class EngineModeTests
{
    private const string H1 = "1111111111111111111111111111111111111111";
    private const string H2 = "2222222222222222222222222222222222222222";
    private const string H3 = "3333333333333333333333333333333333333333";
    private const string TsBase = "http://ts.test:8090";

    public static async Task RunAsync(Action<bool, string> check)
    {
        await ApiClientAsync(check);
        await ControllerAsync(check);
        await ModeServiceAsync(check);
    }

    // ------------------------------------------------------------------------------------------ a tiny HTTP server

    internal sealed class Seen
    {
        public string Method = "", Path = "", Auth = "", ContentType = "", Body = "";
    }

    internal sealed class TestServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        public readonly int Port = EngineTests.FreePort();
        public readonly List<Seen> Requests = new();
        public Func<Seen, (int Status, string Body)> Handler = _ => (200, "{}");
        public string Url => "http://127.0.0.1:" + Port;

        public TestServer()
        {
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); } catch { break; }
                    var seen = new Seen
                    {
                        Method = ctx.Request.HttpMethod,
                        Path = ctx.Request.Url!.AbsolutePath,
                        Auth = ctx.Request.Headers["Authorization"] ?? "",
                        ContentType = ctx.Request.ContentType ?? ""
                    };
                    using (var ms = new MemoryStream())
                    {
                        await ctx.Request.InputStream.CopyToAsync(ms);
                        seen.Body = Encoding.Latin1.GetString(ms.ToArray());
                    }

                    (int Status, string Body) r;
                    lock (Requests) { Requests.Add(seen); r = Handler(seen); }
                    var bytes = Encoding.UTF8.GetBytes(r.Body);
                    ctx.Response.StatusCode = r.Status;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public Seen Last(string path) { lock (Requests) return Requests.Last(r => r.Path == path); }

        public void Dispose()
        {
            try { _listener.Stop(); _listener.Close(); } catch { /* stopped */ }
        }
    }

    // ------------------------------------------------------------------------------------------ plugin + stack

    internal static IApplicationPaths AppPaths(string root)
    {
        var paths = DispatchProxy.Create<IApplicationPaths, Proxy>();
        ((Proxy)(object)paths).Handler = (m, _) => m.Name.StartsWith("get_") ? m.Name switch
        {
            "get_DataPath" => Path.Combine(root, "data"),
            "get_ConfigurationDirectoryPath" or "get_PluginConfigurationsPath" => Path.Combine(root, "config"),
            "get_CachePath" => Path.Combine(root, "jf-cache"),
            _ => root
        } : null;
        Directory.CreateDirectory(Path.Combine(root, "data")); Directory.CreateDirectory(Path.Combine(root, "config"));
        return paths;
    }

    internal static Plugin NewPlugin(IApplicationPaths paths)
    {
        var plugin = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, Proxy>());
        if (plugin.Configuration == null)
            typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .First(f => f.FieldType == typeof(PluginConfiguration)).SetValue(plugin, new PluginConfiguration());
        return plugin;
    }

    internal sealed class CaptureLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        private readonly List<string> _sink;
        public CaptureLogger(List<string> sink) { _sink = sink; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception) + (exception == null ? "" : " " + exception);
            lock (_sink) _sink.Add(text);
        }
    }

    internal sealed class Stack
    {
        public IApplicationPaths AppPaths = null!;
        public EnginePaths Paths = null!;
        public EngineApiClient Api = null!;
        public EngineManager Manager = null!;
        public EngineModeService Modes = null!;
        public EngineController Controller = null!;
        public int Scans;
        public StrmEngine Strm = null!;
        public List<string> LibraryLocations = new();
        /// <summary>Every formatted message (with exception text) of the engine's mode service and StrmEngine.</summary>
        public readonly List<string> Logs = new();

        public static Stack Create(string root, PluginConfiguration cfg)
        {
            var s = new Stack { AppPaths = EngineModeTests.AppPaths(root) };
            var http = new EngineTests.PlainFactory();
            s.Paths = new EnginePaths(Path.Combine(root, "data"));
            s.Api = new EngineApiClient(http, s.Paths);
            var provider = new EngineBinaryProvider(NullLogger.Instance, http, s.Paths, new EngineAssetManifest());
            s.Manager = new EngineManager(NullLogger<EngineManager>.Instance, NullLoggerFactory.Instance, s.Paths, provider, s.Api, s.AppPaths);
            var lib = DispatchProxy.Create<ILibraryManager, Proxy>();
            ((Proxy)(object)lib).Handler = (m, _) =>
            {
                return m.Name == "GetVirtualFolders" ? s.LibraryLocations.Select(l => new MediaBrowser.Model.Entities.VirtualFolderInfo { Locations = new[] { l } }).ToList() : null;
            };
            var daemon = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, http, s.AppPaths);
            var monitor = DispatchProxy.Create<ILibraryMonitor, Proxy>();
            // The library's own rewrite tells Jellyfin through the monitor (no library scan any more): Scans counts those reports.
            ((Proxy)(object)monitor).Handler = (m, _) =>
            {
                if (m.Name.StartsWith("ReportFileSystemChange")) System.Threading.Interlocked.Increment(ref s.Scans);
                return null;
            };
            var strm = new StrmEngine(new CaptureLogger<StrmEngine>(s.Logs), lib, monitor, s.AppPaths, daemon, http);
            s.Strm = strm;
            s.Modes = new EngineModeService(new CaptureLogger<EngineModeService>(s.Logs), s.Paths, s.Api, s.Manager, strm, daemon);
            s.Controller = new EngineController(NullLogger<EngineController>.Instance, s.Manager, s.Modes, s.Api, s.Paths);
            return s;
        }
    }

    internal static string Strm(string baseUrl, string hash, int index = 1) => $"{baseUrl}/stream?link={hash}&index={index}&play";

    internal static string WriteStrm(string media, string name, string content, bool bom = false)
    {
        var dir = Path.Combine(media, "movies", name);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".strm");
        var bytes = Encoding.UTF8.GetBytes(content);
        File.WriteAllBytes(path, bom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(bytes).ToArray() : bytes);
        return path;
    }

    internal static string Read(string path)
    {
        var b = File.ReadAllBytes(path);
        return Encoding.UTF8.GetString(b, b.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0, b.Length - (b.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0));
    }

    internal static bool HasBom(string path) => File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF });

    private static string Key() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    // ------------------------------------------------------------------------------------------ EngineApiClient

    private static async Task ApiClientAsync(Action<bool, string> check)
    {
        var root = EngineTests.Temp();
        using var server = new TestServer();
        try
        {
            var paths = new EnginePaths(root);
            var token = paths.GetOrCreateToken();
            var api = new EngineApiClient(new EngineTests.PlainFactory(), paths);
            var bearer = "Bearer " + token;
            var ct = CancellationToken.None;

            server.Handler = r => r.Path switch
            {
                "/t2j/health" => (200, "{\"status\":\"ok\",\"pid\":5,\"instance_id\":\"i\"}"),
                "/torrents" => (200, $"[{{\"hash\":\"{H1}\",\"title\":\"a\"}},{{\"hash\":\"not-a-hash\"}},{{\"hash\":\"{H2.ToUpperInvariant()}\"}}]"),
                "/t2j/import/torrserver" => (200, "{\"imported\":2,\"skipped\":1}"),
                "/t2j/import/status" => (200, "{\"running\":false,\"done\":3}"),
                "/t2j/import/torrserver-cache" => (404, "not found"),
                "/t2j/config" => (200, "{\"applied\":[\"network.upload_limit_bytes\"],\"restart_required\":[\"listen\"]}"),
                "/t2j/shutdown" => (200, "{}"),
                _ => (404, "")
            };

            var health = await api.GetHealthAsync(server.Url, ct);
            check(health is { Pid: 5, InstanceId: "i" } && server.Last("/t2j/health").Auth == "", "client: health is read and sent without a token");
            var list = await api.ListAsync(server.Url, ct);
            check(list != null && list.Count == 2 && server.Last("/torrents").Auth == "" && server.Last("/torrents").Method == "POST" && server.Last("/torrents").Body.Contains("\"list\""), "client: the torrent list drops invalid hashes, sends action=list and no token");
            var hashes = await api.ListHashesAsync(server.Url, ct);
            check(hashes != null && hashes.Contains(H1) && hashes.Contains(H2) && hashes.Count == 2, "client: ListHashes normalises case");

            var viaPath = await api.ImportTorrServerFromPathAsync(server.Url, "/some/config.db", ct);
            var seen = server.Last("/t2j/import/torrserver");
            check(viaPath["imported"]!.GetValue<int>() == 2 && seen.Auth == bearer && seen.Body.Contains("\"/some/config.db\"") && seen.ContentType.StartsWith("application/json"), "client: import by path posts {path} with the token");

            using (var db = new MemoryStream(Encoding.Latin1.GetBytes("SYNTHETIC-DB-BYTES")))
                await api.ImportTorrServerUploadAsync(server.Url, db, ct);
            seen = server.Last("/t2j/import/torrserver");
            check(seen.Auth == bearer && seen.ContentType.StartsWith("multipart/form-data") && seen.Body.Contains("name=db") && seen.Body.Contains("SYNTHETIC-DB-BYTES"), "client: the upload is multipart with the field 'db' and the token");

            check(await api.ImportCacheAsync(server.Url, "/cache", null, ct) == null && server.Last("/t2j/import/torrserver-cache").Auth == bearer, "client: a 404 on the cache import means 'not supported' (null), the call carries the token");
            server.Handler = r => r.Path == "/t2j/import/torrserver-cache" ? (202, "{\"started\":true}") : (404, "");
            var started = await api.ImportCacheAsync(server.Url, "/cache", new[] { H1 }, ct);
            seen = server.Last("/t2j/import/torrserver-cache");
            check(started != null && started["started"]!.GetValue<bool>() && seen.Body.Contains("\"hashes\"") && seen.Body.Contains(H1), "client: the cache import passes its hashes and returns the answer");
            server.Handler = r => (500, "{\"error\":\"disk is full\"}");
            var refused = false;
            try { await api.ImportCacheAsync(server.Url, "/cache", null, ct); } catch (EngineApiException ex) { refused = ex.Message.Contains("disk is full") && ex.Status == HttpStatusCode.InternalServerError; }
            check(refused, "client: a failed cache import throws with the engine's message");

            server.Handler = r => r.Path == "/t2j/import/status" ? (200, "{\"running\":true}") : (404, "");
            var status = await api.GetImportStatusAsync(server.Url, ct);
            check(status != null && status["running"]!.GetValue<bool>() && server.Last("/t2j/import/status").Auth == bearer, "client: the import status is read with the token");
            server.Handler = _ => (404, "");
            check(await api.GetImportStatusAsync(server.Url, ct) == null, "client: a 404 on the import status gives null");

            server.Handler = _ => (500, "{\"error\":\"bad db\"}");
            var failed = "";
            try { await api.ImportTorrServerFromPathAsync(server.Url, "/x.db", ct); } catch (EngineApiException ex) { failed = ex.Message; }
            check(failed.Contains("bad db") && failed.Contains("500"), "client: a failed import throws with status and message");

            server.Handler = _ => (200, "{\"applied\":[\"network.upload_limit_bytes\"],\"restart_required\":[\"listen\"]}");
            var patch = await api.PatchConfigAsync(server.Url, new System.Text.Json.Nodes.JsonObject { ["listen"] = "127.0.0.1:1" }, ct);
            seen = server.Last("/t2j/config");
            check(patch.Applied.SequenceEqual(new[] { "network.upload_limit_bytes" }) && patch.RestartRequired.SequenceEqual(new[] { "listen" }) && seen.Method == "PATCH" && seen.Auth == bearer && seen.ContentType.StartsWith("application/merge-patch+json"), "client: a merge-patch carries the token and returns applied and restart_required");
            check(await api.ShutdownAsync(server.Url, ct) && server.Last("/t2j/shutdown").Auth == bearer, "client: shutdown carries the token");
            check(await api.GetHealthAsync("http://127.0.0.1:" + EngineTests.FreePort(), ct) == null && await api.ListAsync("http://127.0.0.1:" + EngineTests.FreePort(), ct) == null, "client: an unreachable engine gives null for health and list");
        }
        finally { EngineTests.Rm(root); }
    }

    // ------------------------------------------------------------------------------------------ EngineController

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    private static async Task ControllerAsync(Action<bool, string> check)
    {
        var root = EngineTests.Temp();
        var previous = Plugin.Instance;
        try
        {
            var stack = Stack.Create(root, new PluginConfiguration());
            var plugin = NewPlugin(stack.AppPaths);
                        var c = stack.Controller;
            EngineSettingsDto Dto() => EngineController.ToDto(plugin.Configuration.Engine.Normalized());

            var dto = Dto(); dto.VpnEnabled = true;
            var r = await c.SaveSettings(dto, CancellationToken.None);
            check(r is BadRequestObjectResult && !plugin.Configuration.Engine.VpnEnabled && !stack.Paths.HasWireGuardConfig, "controller: SaveSettings with the VPN on and no WireGuard configuration is a 400 and changes nothing");

            dto = Dto(); dto.UploadLimitKbps = 777; dto.CacheBudgetGb = 0;
            check(await c.SaveSettings(dto, CancellationToken.None) is BadRequestObjectResult && plugin.Configuration.Engine.UploadLimitKbps != 777, "controller: an invalid budget is a 400 and changes nothing");
            dto = Dto(); dto.UploadLimitKbps = 777;
            check(await c.SaveSettings(dto, CancellationToken.None) is OkObjectResult && plugin.Configuration.Engine.UploadLimitKbps == 777 && plugin.Configuration.Engine.Mode == "External", "controller: valid settings are saved, the mode is untouched");

            string priv = Key(), pub = Key(), psk = Key();
            var conf = $"[Interface]\nPrivateKey = {priv}\nAddress = 10.2.0.2/32\nDNS = 10.2.0.1\n[Peer]\nPublicKey = {pub}\nPresharedKey = {psk}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 203.0.113.7:51820\n";
            var bad = await c.SaveWireGuard(new EngineWireGuardRequest { Config = "[Interface]\nPrivateKey = " + priv + "x\n" }, CancellationToken.None);
            check(bad is BadRequestObjectResult b0 && !Json(b0.Value).Contains(priv) && !stack.Paths.HasWireGuardConfig, "controller: an invalid WireGuard configuration is a 400, not stored, key not echoed");
            var saved = await c.SaveWireGuard(new EngineWireGuardRequest { Config = conf.Replace("\n", "\r\n") }, CancellationToken.None);
            check(saved is OkObjectResult && File.Exists(stack.Paths.WireGuardFile), "controller: a valid WireGuard configuration is stored");
            if (!OperatingSystem.IsWindows())
                check(File.GetUnixFileMode(stack.Paths.WireGuardFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "controller: the WireGuard file is 0600");
            check(!File.ReadAllText(stack.Paths.WireGuardFile).Contains('\r') && File.ReadAllText(stack.Paths.WireGuardFile).Contains(priv), "controller: the stored file is normalised and holds the key");
            var body = Json(((OkObjectResult)saved).Value);
            var statusJson = Json(((OkObjectResult)(c.GetStatus().Result!)).Value);
            check(!body.Contains(priv) && !body.Contains(pub) && !body.Contains(psk) && !statusJson.Contains(priv) && !statusJson.Contains(pub) && !statusJson.Contains(psk), "controller: no key is in the response or the status");
            var st = (EngineStatusDto)((OkObjectResult)c.GetStatus().Result!).Value!;
            check(st.HasWireGuardConfig && st.WireGuardEndpoint == "203.0.113.7:51820", "controller: the status shows the configuration and its endpoint");
            check(!Json(plugin.Configuration).Contains(priv) && !Json(plugin.Configuration).Contains(psk), "controller: the key never enters the plugin settings");

            dto = Dto(); dto.VpnEnabled = true;
            check(await c.SaveSettings(dto, CancellationToken.None) is OkObjectResult && plugin.Configuration.Engine.VpnEnabled, "controller: with a stored configuration the VPN can be switched on");
            var del = await c.DeleteWireGuard(CancellationToken.None);
            check(del is OkObjectResult && !File.Exists(stack.Paths.WireGuardFile), "controller: DeleteWireGuard removes the file");
            check(plugin.Configuration.Engine.VpnEnabled, "controller: DeleteWireGuard leaves VpnEnabled on (fail-closed)");
            var after = (EngineStatusDto)((OkObjectResult)c.GetStatus().Result!).Value!;
            check(!after.HasWireGuardConfig && after.WireGuardEndpoint == null && after.Settings.VpnEnabled, "controller: the status shows no configuration and the VPN still on");
            var cfgJson = EngineConfigBuilder.Build(plugin.Configuration.Engine, stack.Paths);
            check(cfgJson["network"]!["mode"]!.GetValue<string>() == "tunnel" && cfgJson["network"]!["tunnel"]!["wireguard_conf_file"]!.GetValue<string>() == stack.Paths.WireGuardFile, "controller: the engine config stays 'tunnel' without a file (the engine keeps the swarm offline)");
            check(await c.DeleteWireGuard(CancellationToken.None) is OkObjectResult, "controller: deleting a missing configuration is fine");
        }
        finally
        {
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            EngineTests.Rm(root);
        }
    }

    // ------------------------------------------------------------------------------------------ EngineModeService

    private static async Task ModeServiceAsync(Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux() || !new[] { "/usr/bin/python3", "/bin/python3", "/usr/local/bin/python3" }.Any(File.Exists))
        {
            Console.WriteLine("SKIP engine mode switching: needs Linux and python3 (fake engine)");
            return;
        }

        var root = EngineTests.Temp();
        var previous = Plugin.Instance;
        var pids = new List<int>();
        using var torrserver = new TestServer();
        Stack? stack = null;
        try
        {
            var media = Path.Combine(root, "media");
            Directory.CreateDirectory(media);
            var appPaths = AppPaths(root);
            var plugin = NewPlugin(appPaths);
            var cfg = plugin.Configuration;
            cfg.MediaRootPath = media;
            cfg.Categories = new() { new("Movies", "movies", "movie", new() { 2000 }, true) };
            cfg.ExternalTorrServerUrl = torrserver.Url;
            cfg.TorrServerStreamUrl = TsBase;
            var script = Path.Combine(root, "fake-engine");
            File.WriteAllText(script, EngineTests.FakeEngine);
            File.SetUnixFileMode(script, (UnixFileMode)0b111101101);
            var port = EngineTests.FreePort();
            var engine = cfg.Engine;
            engine.Enabled = false; engine.ApiPort = port; engine.BinaryPath = script;
            engine.DataDirectory = Path.Combine(root, "eng-data"); engine.CacheDirectory = Path.Combine(root, "eng-cache");
            Directory.CreateDirectory(engine.DataDirectory);
            var engineBase = "http://127.0.0.1:" + port;

            // the external TorrServer has all three torrents, the engine only two
            torrserver.Handler = r => r.Path == "/torrents" ? (200, $"[{{\"hash\":\"{H1}\"}},{{\"hash\":\"{H2}\"}},{{\"hash\":\"{H3}\"}}]") : (200, "{}");
            File.WriteAllText(Path.Combine(engine.DataDirectory, "torrents.json"), $"[{{\"hash\":\"{H1}\"}},{{\"hash\":\"{H2}\"}}]");

            var a = WriteStrm(media, "Alpha", Strm(TsBase, H1) + "\n", bom: true);
            var b = WriteStrm(media, "Beta", Strm(TsBase, H2, 2));
            var cFile = WriteStrm(media, "Gamma", Strm(TsBase, H3, 3) + "\r\n");
            string[] Files() => new[] { a, b, cFile }.Select(File.ReadAllText).ToArray();
            var untouched = Files();
            stack = Stack.Create(root, cfg);
            var modes = stack.Modes;

            // ---- preview with the engine off
            var off = await modes.PreviewAsync("Embedded", CancellationToken.None);
            check(off.Blocked != null && !off.Switched && Files().SequenceEqual(untouched) && cfg.Engine.Mode == "External", "mode: preview of the embedded engine while it is not running is blocked and changes nothing");

            // ---- start the engine
            cfg.Engine.Enabled = true;
            await stack.Manager.StartAsync(CancellationToken.None);
            var up = await EngineTests.WaitAsync(() => stack.Manager.GetStatus().State == EngineState.Running, 40);
            if (stack.Manager.GetStatus().Pid is { } p) pids.Add(p);
            check(up, "mode: the fake engine is running");

            var pre = await modes.PreviewAsync("Embedded", CancellationToken.None);
            check(pre.Blocked == null && pre.TargetReachable && pre.LibraryTorrents == 3 && pre.MissingInTarget == 1 && pre.MissingSample.SequenceEqual(new[] { H3 }) && pre.StrmFiles == 3 && pre.OldStreamBase == TsBase && pre.NewStreamBase == engineBase && !pre.Switched, "mode: preview counts library torrents, the missing one and the .strm files");
            check(Files().SequenceEqual(untouched) && cfg.Engine.Mode == "External" && stack.Scans == 0 && !File.Exists(stack.Paths.StreamBaseFile), "mode: preview changes no file, no mode, no history, tells Jellyfin nothing");

            // ---- refused: a torrent is missing
            var refused = await modes.SwitchAsync("Embedded", allowMissing: false, CancellationToken.None);
            check(refused.Blocked != null && !refused.Switched && refused.MissingInTarget == 1 && cfg.Engine.Mode == "External" && Files().SequenceEqual(untouched) && stack.Scans == 0, "mode: a switch with missing torrents is blocked, nothing changed");
            check(!File.Exists(stack.Paths.StreamBaseFile) || !StreamBaseHistory.Load(stack.Paths.StreamBaseFile).Pending, "mode: a blocked switch records nothing");

            // ---- allowed
            var done = await modes.SwitchAsync("Embedded", allowMissing: true, CancellationToken.None);
            check(done.Switched && done.Blocked == null && done.From == "External" && done.To == "Embedded" && done.StrmFiles == 3 && done.StrmFailed == 0, "mode: a confirmed switch is done and rewrote 3 files");
            check(cfg.Engine.Mode == "Embedded" && cfg.Engine.Enabled && EngineEndpoints.StreamBase(cfg) == engineBase, "mode: Mode is Embedded and Enabled is on");
            check(Read(a) == Strm(engineBase, H1) + "\n" && Read(b) == Strm(engineBase, H2, 2) && Read(cFile) == Strm(engineBase, H3, 3) + "\r\n", "mode: every .strm is on the engine's address, hash, index and line ending kept");
            check(!HasBom(a) && !HasBom(b) && !HasBom(cFile), "mode: the library writes every rewritten .strm as UTF-8 without a BOM (a file that had one loses it); the text is read back the same");
            var hist = StreamBaseHistory.Load(stack.Paths.StreamBaseFile);
            check(hist.Previous.Contains(TsBase) && hist.Pending && hist.Current == engineBase, "mode: the history keeps the old base and a pass is pending");
            check(stack.Scans >= 1, $"mode: the rewrite told Jellyfin through the library monitor ({stack.Scans})");
            var sbs = modes.GetStreamBaseStatus();
            check(sbs.Current == engineBase && sbs.Previous.Contains(TsBase) && sbs.Pending && sbs.LastRewritten == 3, "mode: the stream base status reflects the pass");

            // ---- same mode again
            var scans = stack.Scans;
            var again = await modes.SwitchAsync("Embedded", allowMissing: true, CancellationToken.None);
            check(again.Blocked != null && again.Blocked.Contains("already uses") && !again.Switched && stack.Scans == scans && Read(a) == Strm(engineBase, H1) + "\n", "mode: switching to the mode in use is blocked ('already uses'), nothing done");
            check((await modes.PreviewAsync("Embedded", CancellationToken.None)).StrmFiles == 0, "mode: nothing is left to rewrite in the preview");

            // ---- back to the external TorrServer
            var back = await modes.SwitchAsync("External", allowMissing: false, CancellationToken.None);
            check(back.Switched && back.MissingInTarget == 0 && back.StrmFiles == 3 && cfg.Engine.Mode == "External", "mode: the switch back to External is allowed (nothing missing) and rewrites 3 files");
            check(Read(a) == Strm(TsBase, H1) + "\n" && Read(b) == Strm(TsBase, H2, 2) && Read(cFile) == Strm(TsBase, H3, 3) + "\r\n" && !HasBom(a), "mode: the .strm files are back on the TorrServer address, without a BOM");
            hist = StreamBaseHistory.Load(stack.Paths.StreamBaseFile);
            check(hist.Previous.Contains(engineBase) && !hist.Previous.Contains(TsBase) && hist.Pending && cfg.Engine.Enabled, "mode: the history now lists the engine's address; the engine is left enabled");

            // ---- a line written late with the old (engine) base is caught by a later pass
            var late = WriteStrm(media, "Late", Strm(engineBase, H1, 5));
            var pass = await modes.RunPendingPassAsync(CancellationToken.None);
            check(pass != null && pass.Rewritten == 1 && Read(late) == Strm(TsBase, H1, 5), "mode: a pending pass rewrites a line written late with the old base");
            var scans2 = stack.Scans;
            var late2 = WriteStrm(media, "Late2", Strm(engineBase, H2, 6));
            hist = StreamBaseHistory.Load(stack.Paths.StreamBaseFile); hist.Pending = false; hist.Save(stack.Paths.StreamBaseFile);
            check(await modes.RunPendingPassAsync(CancellationToken.None) == null && Read(late2) == Strm(engineBase, H2, 6) && stack.Scans == scans2, "mode: without a pending pass nothing is scanned or rewritten");

            // ---- a failing target
            torrserver.Handler = _ => (500, "{}");
            var down = await modes.SwitchAsync("Embedded", allowMissing: true, CancellationToken.None);
            check(down.Switched, "mode: switching to the running engine works while the external TorrServer is down");
            var downBack = await modes.SwitchAsync("External", allowMissing: true, CancellationToken.None);
            check(downBack.Blocked != null && !downBack.TargetReachable && !downBack.Switched && cfg.Engine.Mode == "Embedded", "mode: an unreachable external TorrServer blocks the switch even with allowMissing");
        }
        finally
        {
            try { if (stack != null) await stack.Manager.StopAsync(CancellationToken.None); } catch { /* best effort */ }
            foreach (var pid in pids.Distinct().Where(EngineTests.Alive))
            {
                try { System.Diagnostics.Process.GetProcessById(pid).Kill(true); } catch { /* gone */ }
            }

            await Task.Delay(200);
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            EngineTests.Rm(root);
        }
    }
}
