using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// Adds the engine's token to the plugin's TorrServer-API calls when they go to the embedded engine: the engine
/// refuses mutating calls (add, remove, set, settings) without it. Calls to an external TorrServer are left alone,
/// so the token never leaves this machine's engine.
/// </summary>
public sealed class EngineAuthHandler : DelegatingHandler
{
    private readonly EnginePaths _paths;

    public EngineAuthHandler(EnginePaths paths)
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
        if (request.Headers.Authorization == null && IsEngineRequest(request.RequestUri, Plugin.Instance?.Configuration?.Engine))
        {
            var token = Token();
            if (token != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return base.SendAsync(request, cancellationToken);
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
