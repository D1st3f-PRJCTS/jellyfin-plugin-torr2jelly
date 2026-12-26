using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// The name of the streaming backend in use, for notifications, logs and messages: "the built-in engine" when the
/// plugin uses its own engine, "TorrServer" for an external TorrServer. Read from the settings at the moment of use.
/// </summary>
public static class BackendNames
{
    public static bool UsesEmbedded(PluginConfiguration? config = null) =>
        ((config ?? Plugin.Instance?.Configuration)?.Engine ?? new EngineConfiguration()).Normalized().IsEmbedded;

    /// <summary>English, inside a sentence: "the built-in engine" or "TorrServer".</summary>
    public static string En(PluginConfiguration? config = null) => UsesEmbedded(config) ? "the built-in engine" : "TorrServer";

    /// <summary>English, at the start of a sentence: "The built-in engine" or "TorrServer".</summary>
    public static string EnTitle(PluginConfiguration? config = null) => UsesEmbedded(config) ? "The built-in engine" : "TorrServer";

    /// <summary>Ukrainian, at the start of a sentence: «Вбудований двигун» or «TorrServer» (both masculine).</summary>
    public static string UkTitle(PluginConfiguration? config = null) => UsesEmbedded(config) ? "Вбудований двигун" : "TorrServer";
}
