using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// The addresses of the backend the plugin uses: the external TorrServer, or the embedded engine on 127.0.0.1.
/// Everything that talks to the backend or writes a .strm file goes through these two.
/// </summary>
public static class EngineEndpoints
{
    public const string DefaultTorrServerUrl = "http://torrserver:8090";

    /// <summary>Base URL of the backend's API.</summary>
    public static string ApiBase(PluginConfiguration config)
    {
        var engine = (config.Engine ?? new EngineConfiguration()).Normalized();
        if (engine.IsEmbedded)
        {
            return EngineApiClient.BaseUrl(engine);
        }

        return string.IsNullOrWhiteSpace(config.ExternalTorrServerUrl)
            ? DefaultTorrServerUrl
            : config.ExternalTorrServerUrl.Trim().TrimEnd('/');
    }

    /// <summary>
    /// Base URL written into the .strm files. In the embedded mode it is the engine on 127.0.0.1: Jellyfin reads the
    /// stream on the server (remux, transcode, probing), where the loopback address is the engine.
    /// </summary>
    public static string StreamBase(PluginConfiguration config)
    {
        var engine = (config.Engine ?? new EngineConfiguration()).Normalized();
        if (engine.IsEmbedded)
        {
            return EngineApiClient.BaseUrl(engine);
        }

        return !string.IsNullOrWhiteSpace(config.TorrServerStreamUrl)
            ? config.TorrServerStreamUrl.Trim().TrimEnd('/')
            : ApiBase(config);
    }

    /// <summary>The external TorrServer's API, whatever the mode (import, switching back).</summary>
    public static string ExternalApiBase(PluginConfiguration config) =>
        string.IsNullOrWhiteSpace(config.ExternalTorrServerUrl)
            ? DefaultTorrServerUrl
            : config.ExternalTorrServerUrl.Trim().TrimEnd('/');

    /// <summary>The .strm base of the external TorrServer, whatever the mode.</summary>
    public static string ExternalStreamBase(PluginConfiguration config) =>
        !string.IsNullOrWhiteSpace(config.TorrServerStreamUrl)
            ? config.TorrServerStreamUrl.Trim().TrimEnd('/')
            : ExternalApiBase(config);
}
