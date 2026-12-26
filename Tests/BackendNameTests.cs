using Jellyfin.Plugin.Torr2Jelly;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

public static partial class HotfixTests
{
    // The name of the backend in messages follows the mode; the list-less sync says which backend did not answer.
    private static async Task BackendNameSyncAsync(Action<bool, string> check)
    {
        var cfg = Plugin.Instance!.Configuration;
        var old = cfg.Engine.Mode;
        try
        {
            cfg.Engine.Mode = "Embedded";
            check(BackendNames.UsesEmbedded() && BackendNames.En() == "the built-in engine" && BackendNames.EnTitle() == "The built-in engine" && BackendNames.UkTitle() == "Вбудований двигун", "backend name: Embedded gives the built-in engine");
            cfg.Engine.Mode = "External";
            check(!BackendNames.UsesEmbedded() && BackendNames.En() == "TorrServer" && BackendNames.EnTitle() == "TorrServer" && BackendNames.UkTitle() == "TorrServer", "backend name: External gives TorrServer");
            var explicitCfg = new Jellyfin.Plugin.Torr2Jelly.Configuration.PluginConfiguration();
            explicitCfg.Engine.Mode = "Embedded";
            check(BackendNames.En(explicitCfg) == "the built-in engine" && BackendNames.En(null) == "TorrServer", "backend name: an explicit configuration wins over the plugin's");

            foreach (var (mode, expected) in new[] { ("Embedded", "The built-in engine did not return its torrent list"), ("External", "TorrServer did not return its torrent list") })
            {
                using var f = new SeriesFixture();
                Plugin.Instance!.Configuration.Engine.Mode = mode; // the fixture made its own plugin
                f.ServerDown = true;
                string? message = null;
                try { await f.Engine.FullSyncFromServerAsync(f.Client, default); } catch (InvalidOperationException ex) { message = ex.Message; }
                check(message != null && message.StartsWith(expected), $"backend name: the sync error in the {mode} mode starts '{expected}' (got '{message}')");
            }
        }
        finally { cfg.Engine.Mode = old; }
    }
}
