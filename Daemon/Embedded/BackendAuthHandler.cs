using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// Authorizes the plugin's TorrServer-API calls:
/// <list type="bullet">
/// <item>to the embedded engine, with the engine's own token (the engine refuses mutating calls without it);</item>
/// <item>to the external backend, with <see cref="PluginConfiguration.ExternalTorrServerToken"/>: a token is sent as
/// <c>Bearer</c> (a t2j-stream run on its own), <c>user:password</c> as <c>Basic</c> (TorrServer accounts); without
/// it, the user and password of the URL (<c>http://user:password@host:8090</c>) as <c>Basic</c>.</item>
/// </list>
/// Nothing is added to any other address, so neither secret leaves for a host it does not belong to. Without a
/// secret the request goes out as before.
/// </summary>
public sealed class BackendAuthHandler : DelegatingHandler
{
    private readonly EnginePaths _paths;

    public BackendAuthHandler(EnginePaths paths)
    {
        _paths = paths;
    }

    // The token file is read again only when it changed (the handler sits on every TorrServer-API call).
    private static readonly object CacheLock = new();
    private static (string Path, DateTime WriteTime, string? Token) _cache;

    private string? Token()
    {
        DateTime written;
        try
        {
            written = System.IO.File.GetLastWriteTimeUtc(_paths.TokenFile);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }

        lock (CacheLock)
        {
            if (_cache.Path == _paths.TokenFile && _cache.WriteTime == written && _cache.Token != null)
            {
                return _cache.Token;
            }
        }

        var token = _paths.TryReadToken();
        lock (CacheLock)
        {
            _cache = (_paths.TokenFile, written, token);
        }

        return token;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization == null)
        {
            var config = Plugin.Instance?.Configuration;
            if (IsEngineRequest(request.RequestUri, config?.Engine))
            {
                var token = Token();
                if (token != null)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
            }
            else if (config != null && IsExternalRequest(request.RequestUri, config))
            {
                request.Headers.Authorization = ExternalAuthorization(config);
            }
        }

        return base.SendAsync(request, cancellationToken);
    }

    /// <summary>Whether the request goes to the external backend's address (scheme, host and port).</summary>
    internal static bool IsExternalRequest(Uri? uri, PluginConfiguration config)
    {
        if (uri == null || !uri.IsAbsoluteUri || !Uri.TryCreate(EngineEndpoints.ExternalApiBase(config), UriKind.Absolute, out var external))
        {
            return false;
        }

        return string.Equals(uri.Scheme, external.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.Host, external.Host, StringComparison.OrdinalIgnoreCase) &&
               uri.Port == external.Port;
    }

    /// <summary>The Authorization header for the external backend, or null when no secret is configured.</summary>
    internal static AuthenticationHeaderValue? ExternalAuthorization(PluginConfiguration config)
    {
        var secret = config.ExternalTorrServerToken?.Trim();
        if (string.IsNullOrEmpty(secret))
        {
            secret = EngineEndpoints.ExternalUrlCredentials(config);
        }

        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        return secret.Contains(':')
            ? new AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)))
            : new AuthenticationHeaderValue("Bearer", secret);
    }

    internal static bool IsEngineRequest(Uri? uri, EngineConfiguration? engine)
    {
        if (uri == null || engine == null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        var normalized = engine.Normalized();
        return normalized.ShouldRun &&
               uri.Scheme == Uri.UriSchemeHttp &&
               string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) &&
               uri.Port == normalized.ApiPort;
    }
}
