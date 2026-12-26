using System;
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

        return ExternalApiBase(config);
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

        return ExternalStreamBase(config);
    }

    /// <summary>
    /// The external TorrServer's API, whatever the mode (import, switching back), without a user and password in it:
    /// those are sent as an Authorization header (see BackendAuthHandler), never shown on the status page.
    /// </summary>
    public static string ExternalApiBase(PluginConfiguration config) => WithoutCredentials(RawExternalUrl(config));

    /// <summary>
    /// The .strm base of the external TorrServer, whatever the mode. It keeps a user and password written into the
    /// URL: ffmpeg sends them when Jellyfin opens the stream.
    /// </summary>
    public static string ExternalStreamBase(PluginConfiguration config) =>
        !string.IsNullOrWhiteSpace(config.TorrServerStreamUrl)
            ? config.TorrServerStreamUrl.Trim().TrimEnd('/')
            : RawExternalUrl(config);

    /// <summary>The <c>user:password</c> written into the external TorrServer URL, decoded; null without one.</summary>
    public static string? ExternalUrlCredentials(PluginConfiguration config)
    {
        if (!Uri.TryCreate(RawExternalUrl(config), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        var info = Uri.UnescapeDataString(uri.UserInfo);
        return info.Contains(':') ? info : info + ":";
    }

    private static string RawExternalUrl(PluginConfiguration config) =>
        string.IsNullOrWhiteSpace(config.ExternalTorrServerUrl)
            ? DefaultTorrServerUrl
            : config.ExternalTorrServerUrl.Trim().TrimEnd('/');

    internal static string WithoutCredentials(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.UserInfo))
        {
            return url;
        }

        var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };
        return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
