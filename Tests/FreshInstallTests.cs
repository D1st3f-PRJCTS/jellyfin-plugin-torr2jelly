using System.Reflection;
using System.Xml.Serialization;
using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;

/// <summary>A fresh installation streams with the built-in engine; every stored configuration keeps its backend.</summary>
public static class FreshInstallTests
{
    private const string XmlHead = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">";
    private const string XmlTail = "</PluginConfiguration>";

    public static Task RunAsync(Action<bool, string> check)
    {
        // ---- the defaults themselves
        var fresh = new PluginConfiguration { RouteStreamsThroughJellyfin = false };
        var untouched = new EngineConfiguration();
        Plugin.ApplyFreshInstallDefaults(fresh);
        var e = fresh.Engine;
        check(e.Mode == "Embedded" && e.Enabled && !e.VpnEnabled && fresh.RouteStreamsThroughJellyfin, "fresh: the defaults are Embedded, enabled, no VPN, routing through Jellyfin");
        check(e.ApiPort == untouched.ApiPort && e.CacheBudgetGb == untouched.CacheBudgetGb && e.MinFreeGb == untouched.MinFreeGb && e.UploadLimitKbps == untouched.UploadLimitKbps
              && e.DownloadLimitKbps == untouched.DownloadLimitKbps && e.SeedRatio == untouched.SeedRatio && e.SeedHours == untouched.SeedHours && e.Dht == untouched.Dht
              && e.KeepRunningAcrossRestarts == untouched.KeepRunningAcrossRestarts && e.NatPmp == untouched.NatPmp && e.BinaryPath == "" && e.DataDirectory == "" && e.PrivateTrackerHosts == "",
            "fresh: the other engine settings keep their defaults");
        var nulled = new PluginConfiguration { Engine = null! };
        Plugin.ApplyFreshInstallDefaults(nulled);
        check(nulled.Engine is { Mode: "Embedded", Enabled: true }, "fresh: a missing Engine section is created");

        var previous = Plugin.Instance;
        try
        {
            // ---- a real Plugin over real XML
            var root = EngineTests.Temp();
            try
            {
                var paths = EngineModeTests.AppPaths(root);
                var first = New(paths);
                check(first.Configuration.Engine is { Mode: "Embedded", Enabled: true, VpnEnabled: false } && first.Configuration.RouteStreamsThroughJellyfin && first.Configuration.ConfigVersion == PluginConfiguration.CurrentConfigVersion, "fresh: no file and no backup gives Embedded, enabled, no VPN, routing on");
                check(File.Exists(first.ConfigurationFilePath) && File.ReadAllText(first.ConfigurationFilePath).Contains("<Mode>Embedded</Mode>"), "fresh: the XML is written with the choice");
                first.Configuration.Engine.Mode = "External"; // the admin switched back
                first.SaveConfiguration();
                var second = New(paths);
                check(second.Configuration.Engine.Mode == "External" && !second.Configuration.Engine.Enabled == !first.Configuration.Engine.Enabled, "fresh: a second plugin on the same folders keeps what is stored (the decision is not repeated)");
                var third = New(paths);
                check(third.Configuration.Engine.Mode == "External", "fresh: and again");
            }
            finally { EngineTests.Rm(root); }

            string Cfg(string xml) => XmlHead + xml + XmlTail;
            void Existing(string name, string xml, Action<Plugin> verify)
            {
                var r = EngineTests.Temp();
                try
                {
                    var paths = EngineModeTests.AppPaths(r);
                    var file = Path.Combine(r, "config", typeof(Plugin).Assembly.GetName().Name + ".xml");
                    File.WriteAllText(file, xml);
                    var plugin = New(paths);
                    check(string.Equals(plugin.ConfigurationFilePath, file, StringComparison.Ordinal), name + ": the test wrote the file the plugin reads");
                    verify(plugin);
                }
                finally { EngineTests.Rm(r); }
            }

            Existing("1.6 config", Cfg("<ConfigVersion>2</ConfigVersion><ExternalTorrServerUrl>http://ts.test:8090</ExternalTorrServerUrl><PreloadCachePercent>3</PreloadCachePercent><RouteStreamsThroughJellyfin>false</RouteStreamsThroughJellyfin>"),
                p => check(p.Configuration.Engine is { Mode: "External", Enabled: false } && p.Configuration.ExternalTorrServerUrl == "http://ts.test:8090" && !p.Configuration.RouteStreamsThroughJellyfin, "existing: a configuration without <Engine> stays External and disabled, routing untouched"));
            Existing("1.13 config", Cfg("<ConfigVersion>2</ConfigVersion><Engine><Mode>External</Mode><Enabled>false</Enabled><ApiPort>18091</ApiPort></Engine>"),
                p => check(p.Configuration.Engine is { Mode: "External", Enabled: false, ApiPort: 18091 }, "existing: a stored External stays External"));
            Existing("embedded config", Cfg("<ConfigVersion>2</ConfigVersion><Engine><Mode>Embedded</Mode><Enabled>true</Enabled><VpnEnabled>true</VpnEnabled></Engine>"),
                p => check(p.Configuration.Engine is { Mode: "Embedded", Enabled: true, VpnEnabled: true }, "existing: a stored Embedded stays Embedded, the VPN choice is not reset"));
            Existing("very old config", Cfg("<ConfigVersion>0</ConfigVersion><ExternalTorrServerUrl>http://ts.test:8090</ExternalTorrServerUrl>"),
                p => check(p.Configuration.Engine is { Mode: "External", Enabled: false } && p.Configuration.ManageTorrServerSettings && p.Configuration.ConfigVersion == PluginConfiguration.CurrentConfigVersion, "existing: ConfigVersion 0 with a file migrates as an existing install: External, ManageTorrServerSettings on"));

            // ---- no XML, but a backup
            foreach (var version in new[] { 2, 0 })
            {
                var r = EngineTests.Temp();
                try
                {
                    var paths = EngineModeTests.AppPaths(r);
                    var dir = Path.Combine(r, "data", "torr2jelly");
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "settings.backup.json"), $"{{\"ConfigVersion\":{version},\"ExternalTorrServerUrl\":\"http://ts.test:8090\",\"RouteStreamsThroughJellyfin\":false,\"Engine\":{{\"Mode\":\"External\"}}}}");
                    var plugin = New(paths);
                    var cfg = plugin.Configuration;
                    check(cfg.Engine is { Mode: "External", Enabled: false } && cfg.ExternalTorrServerUrl == "http://ts.test:8090" && !cfg.RouteStreamsThroughJellyfin, $"backup: no XML but a backup (version {version}) restores External, not the fresh defaults");
                    if (version == 0) check(cfg.ManageTorrServerSettings, "backup: an old backup migrates as an existing install");
                }
                finally { EngineTests.Rm(r); }
            }
        }
        finally
        {
            typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, previous);
        }

        return Task.CompletedTask;
    }

    // A Plugin whose serializer really reads and writes XML.
    private static Plugin New(IApplicationPaths paths)
    {
        var xml = DispatchProxy.Create<IXmlSerializer, Proxy>();
        ((Proxy)(object)xml).Handler = (m, a) =>
        {
            switch (m.Name)
            {
                case "DeserializeFromFile":
                    using (var s = File.OpenRead((string)a![1]!)) return new XmlSerializer((Type)a[0]!).Deserialize(s);
                case "SerializeToFile":
                    Directory.CreateDirectory(Path.GetDirectoryName((string)a![1]!)!);
                    using (var s = File.Create((string)a[1]!)) new XmlSerializer(a[0]!.GetType()).Serialize(s, a[0]);
                    return null;
                default: return null;
            }
        };
        return new Plugin(paths, xml);
    }
}
