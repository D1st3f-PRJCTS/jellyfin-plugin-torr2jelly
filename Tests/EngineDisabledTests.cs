using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Xml.Serialization;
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

/// <summary>Merge condition: in External mode with the engine switched off, the embedded engine does nothing at all.</summary>
public static class EngineDisabledTests
{
    private sealed class CountingFactory : IHttpClientFactory
    {
        public int Creates, Requests;
        public HttpClient CreateClient(string name)
        {
            Interlocked.Increment(ref Creates);
            return new HttpClient(new Handler(this));
        }

        private sealed class Handler(CountingFactory f) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref f.Requests);
                throw new HttpRequestException("no request is allowed: " + request.RequestUri);
            }
        }
    }

    // Every file and folder under a root, as relative paths.
    private static HashSet<string> Tree(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(root, p)).ToHashSet();

    private static HashSet<int> Children()
    {
        var set = new HashSet<int>();
        if (!OperatingSystem.IsLinux()) return set;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var fields = stat[(stat.LastIndexOf(") ", StringComparison.Ordinal) + 2)..].Split(' ');
                if (int.Parse(fields[1]) == Environment.ProcessId) set.Add(pid);
            }
            catch { /* gone */ }
        }

        return set;
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        // ---- 1. the defaults
        var fresh = new PluginConfiguration();
        check(fresh.Engine != null && fresh.Engine.Mode == EngineConfiguration.ModeExternal && !fresh.Engine.Enabled && !fresh.Engine.ShouldRun, "disabled: the default configuration is External with the engine off");
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        const string oldXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><ExternalTorrServerUrl>http://ts.test:8090</ExternalTorrServerUrl><TorrServerStreamUrl>http://ts.test:8090</TorrServerStreamUrl></PluginConfiguration>";
        var old = (PluginConfiguration)serializer.Deserialize(new StringReader(oldXml))!;
        check(old.ExternalTorrServerUrl == "http://ts.test:8090" && old.Engine != null && old.Engine.Mode == "External" && !old.Engine.Enabled && !old.Engine.Normalized().ShouldRun, "disabled: an old XML without <Engine> loads as External, engine off");
        var written = new StringWriter();
        serializer.Serialize(written, new PluginConfiguration());
        var again = (PluginConfiguration)serializer.Deserialize(new StringReader(written.ToString()))!;
        check(again.Engine.Mode == "External" && !again.Engine.Enabled, "disabled: a default configuration survives an XML round trip");
        const string onXml = "<PluginConfiguration><Engine><Mode>Embedded</Mode><Enabled>true</Enabled></Engine></PluginConfiguration>";
        var on = (PluginConfiguration)serializer.Deserialize(new StringReader(onXml))!;
        check(on.Engine.Mode == "Embedded" && on.Engine.Enabled && on.Engine.ShouldRun, "disabled: <Engine> in the XML is honoured (the check above is not vacuous)");

        // ---- 2. the services start and do nothing
        var root = EngineTests.Temp();
        var previous = Plugin.Instance;
        EngineManager? manager = null; EngineModeService? modes = null;
        try
        {
            var appPaths = DispatchProxy.Create<IApplicationPaths, Proxy>();
            ((Proxy)(object)appPaths).Handler = (m, _) => m.Name.StartsWith("get_") ? m.Name switch
            {
                "get_DataPath" => Path.Combine(root, "data"),
                "get_ConfigurationDirectoryPath" or "get_PluginConfigurationsPath" => Path.Combine(root, "config"),
                "get_CachePath" => Path.Combine(root, "jf-cache"),
                _ => root
            } : null;
            Directory.CreateDirectory(Path.Combine(root, "data")); Directory.CreateDirectory(Path.Combine(root, "config"));
            var plugin = new Plugin(appPaths, DispatchProxy.Create<IXmlSerializer, Proxy>());
            if (plugin.Configuration == null)
                typeof(MediaBrowser.Common.Plugins.BasePlugin<PluginConfiguration>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    .First(f => f.FieldType == typeof(PluginConfiguration)).SetValue(plugin, new PluginConfiguration());
            var cfg = plugin.Configuration!;
            check(cfg.Engine.Mode == "External" && !cfg.Engine.Enabled, "disabled: a fresh Plugin has Mode External and the engine off");
            var port = EngineTests.FreePort();
            cfg.Engine.ApiPort = port;
            var engineDir = Path.Combine(root, "data", "torr2jelly", "engine");

            var counted = new CountingFactory();
            var plain = new EngineTests.PlainFactory();
            var paths = new EnginePaths(Path.Combine(root, "data"));
            var api = new EngineApiClient(counted, paths);
            var provider = new EngineBinaryProvider(NullLogger.Instance, counted, paths, new EngineAssetManifest());
            manager = new EngineManager(NullLogger<EngineManager>.Instance, NullLoggerFactory.Instance, paths, provider, api, appPaths);
            var lib = DispatchProxy.Create<ILibraryManager, Proxy>();
            ((Proxy)(object)lib).Handler = (m, _) => m.Name == "GetVirtualFolders" ? new List<MediaBrowser.Model.Entities.VirtualFolderInfo>() : null;
            var daemon = new TorrServerDaemonManager(NullLogger<TorrServerDaemonManager>.Instance, plain, appPaths);
            var strm = new StrmEngine(NullLogger<StrmEngine>.Instance, lib, DispatchProxy.Create<ILibraryMonitor, Proxy>(), appPaths, daemon, plain);
            modes = new EngineModeService(NullLogger<EngineModeService>.Instance, paths, api, manager, strm, lib, daemon);
            var controller = new EngineController(NullLogger<EngineController>.Instance, manager, modes, api, paths);

            var treeBefore = Tree(root);
            var childrenBefore = Children();
            check(counted.Creates == 0, "disabled: constructing the engine services makes no HTTP client");

            await manager.StartAsync(CancellationToken.None);
            await modes.StartAsync(CancellationToken.None);
            await Task.Delay(4000);

            check(!Directory.Exists(engineDir), "disabled: {DataPath}/torr2jelly/engine does not exist after the services started");
            check(Tree(root).SetEquals(treeBefore), "disabled: no file or folder at all was created by starting the services");
            check(counted.Creates == 0 && counted.Requests == 0, $"disabled: no HTTP client was created and no request made (clients {counted.Creates}, requests {counted.Requests})");
            var st = manager.GetStatus();
            check(st.State == EngineState.Disabled && st.Pid == null && st.Health == null && !st.Adopted && !manager.IsAvailable, $"disabled: the manager is Disabled, no pid, no health (state {st.State})");
            check(Children().SetEquals(childrenBefore), "disabled: no child process was started");
            check(await modes.RunPendingPassAsync(CancellationToken.None) == null, "disabled: the pending pass without a history does nothing");
            check(await manager.ApplySettingsAsync(CancellationToken.None) == null && counted.Requests == 0, "disabled: applying settings to a stopped engine does nothing");
            var probe = new TcpListener(IPAddress.Loopback, port);
            var bound = true;
            try { probe.Start(); } catch (SocketException) { bound = false; } finally { probe.Stop(); }
            check(bound, "disabled: the engine port is not open");

            // ---- 3. the admin page
            var statusResult = controller.GetStatus();
            var dto = (EngineStatusDto)((OkObjectResult)statusResult.Result!).Value!;
            check(dto.State == "Disabled" && dto.Mode == "External" && dto.Pid == null && !dto.Settings.Enabled && !dto.HasWireGuardConfig, "disabled: the status the admin page gets says Disabled / External");
            check(!Directory.Exists(engineDir) && Tree(root).SetEquals(treeBefore) && counted.Requests == 0 && counted.Creates == 0, "disabled: opening the admin page creates no folder and makes no request");
            controller.Restart(false);
            await Task.Delay(1500);
            check(manager.GetStatus().State == EngineState.Disabled && !Directory.Exists(engineDir) && Children().SetEquals(childrenBefore), "disabled: a restart request while the engine is off starts nothing");

            // ---- 4. switching the setting on and off
            cfg.Engine.BinaryPath = Path.Combine(root, "no-such-engine");
            cfg.Engine.Enabled = true;
            manager.Wake();
            var acted = await EngineTests.WaitAsync(() => manager.GetStatus().State is EngineState.Waiting or EngineState.Failed, 20);
            var after = manager.GetStatus();
            check(acted && after.Pid == null && after.Message.Contains("does not exist") && Children().SetEquals(childrenBefore), $"disabled: switching the engine on makes the manager act and fail cleanly without a binary (state {after.State}: {after.Message})");
            check(counted.Requests == 0, "disabled: even then no HTTP request was made");
            cfg.Engine.Enabled = false;
            manager.Wake();
            check(await EngineTests.WaitAsync(() => manager.GetStatus().State == EngineState.Disabled, 20) && manager.GetStatus().Pid == null, "disabled: switching it off again returns the manager to Disabled");

            // ---- 5. stopping while disabled
            var ex = (Exception?)null;
            try { await manager.StopAsync(CancellationToken.None); await modes.StopAsync(CancellationToken.None); }
            catch (Exception e) { ex = e; }
            check(ex == null && manager.GetStatus().State == EngineState.Disabled && Children().SetEquals(childrenBefore) && counted.Requests == 0, "disabled: stopping both services while disabled is quiet");
        }
        finally
        {
            try { if (manager != null) await manager.StopAsync(CancellationToken.None); } catch { /* best effort */ }
            await Task.Delay(100);
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
            EngineTests.Rm(root);
        }
    }
}
