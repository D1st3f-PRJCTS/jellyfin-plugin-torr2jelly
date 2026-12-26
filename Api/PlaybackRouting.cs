using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>
/// Puts <see cref="PlaybackRoutingMiddleware"/> at the start of Jellyfin's request pipeline, ahead of the base URL
/// handling and response compression, so it sees PlaybackInfo requests and their JSON answers unencoded.
/// </summary>
public sealed class PlaybackRoutingStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<PlaybackRoutingMiddleware>();
            next(app);
        };
    }
}

/// <summary>
/// Makes clients play TorrServer .strm items the way that works on the first try.
/// </summary>
/// <remarks>
/// <para>
/// For a .strm Jellyfin answers PlaybackInfo with a media source <c>IsRemote=true, Protocol=Http</c>,
/// <c>Path=http://torrserver:8090/stream?...</c> and, when the codecs allow it, <c>SupportsDirectPlay=true</c>.
/// Clients that may play remote URLs themselves (Android TV: PlaybackManager.createStreamInfo,
/// <c>source.isRemote &amp;&amp; source.path != null -&gt; source.path</c>) then open the internal TorrServer address,
/// which is unreachable from their network; after ~3 s ExoPlayer gives up, the client asks again without direct play
/// and gets an HLS remux. Every start pays those seconds, logs a phantom session and scrobbles a stop at 0 %.
/// </para>
/// <para>
/// Jellyfin 10.11 and later: the source is presented as a library file (<c>IsRemote=false, Protocol=File</c>). Clients
/// then direct-play <c>/Videos/{id}/stream?static=true</c>, which the server answers by proxying the item's real path
/// with Range forwarding (FileStreamResponseHelpers.GetStaticRemoteStreamResult). No ffmpeg, seeking works, the player's
/// buffer paces the reads, TorrServer stays internal. The server never reads these fields back from the client: it
/// resolves the source again from its own database for the stream request. jellyfin-web sees no difference: it
/// already used that URL, because browsers may not play remote URLs; with <c>Protocol=Http</c> and
/// <c>IsRemote=false</c> it would instead try the raw path for in-network clients, hence <c>File</c>.
/// </para>
/// <para>
/// Jellyfin 10.9 and 10.10 proxy a remote source without Range (<c>Accept-Ranges: none</c>), so a direct play
/// through the server could neither seek nor resume. There the request gets <c>enableDirectPlay=false</c> (the query
/// value wins over the body in MediaInfoController.GetPostedPlaybackInfo), and the client starts the remux right away.
/// </para>
/// </remarks>
internal sealed class PlaybackRoutingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<PlaybackRoutingMiddleware> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly bool _proxyThroughServer;

    public PlaybackRoutingMiddleware(
        RequestDelegate next,
        ILogger<PlaybackRoutingMiddleware> logger,
        IServerApplicationHost appHost,
        ILibraryManager libraryManager)
    {
        _next = next;
        _logger = logger;
        _libraryManager = libraryManager;
        _proxyThroughServer = PlaybackInfoRewriter.ProxyThroughServer(appHost.ApplicationVersion);
        _logger.LogInformation(
            "Torr2Jelly playback routing for TorrServer streams on Jellyfin {Version}: {Mode}",
            appHost.ApplicationVersion,
            _proxyThroughServer ? "direct play through the server (static stream)" : "remux without a direct play attempt");
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var enabled = Plugin.Instance?.Configuration.RouteStreamsThroughJellyfin ?? false;
        var isPost = HttpMethods.IsPost(request.Method);
        if (!enabled
            || !(isPost || HttpMethods.IsGet(request.Method))
            || !PlaybackInfoRewriter.TryMatchPath(string.Concat(request.PathBase.Value, request.Path.Value), out var itemId))
        {
            await _next(context);
            return;
        }

        if (!_proxyThroughServer)
        {
            if (isPost && IsTorrServerItem(itemId))
            {
                request.QueryString = PlaybackInfoRewriter.ForceNoDirectPlay(request.QueryString);

                // Debug only: this runs before authentication, so any caller could fill the log.
                _logger.LogDebug("PlaybackInfo for {ItemId}: TorrServer stream, asking for a remux without a direct play attempt", itemId);
            }

            await _next(context);
            return;
        }

        // The answer has to reach this middleware as plain JSON.
        request.Headers.Remove(HeaderNames.AcceptEncoding);

        var response = context.Response;
        var originalBody = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await _next(context);
        }
        finally
        {
            response.Body = originalBody;
        }

        if (!buffer.TryGetBuffer(out var original))
        {
            original = new ArraySegment<byte>(buffer.ToArray());
        }

        ReadOnlyMemory<byte> payload = original;
        if (response.StatusCode == StatusCodes.Status200OK
            && response.ContentType is { } contentType
            && contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            && response.Headers.ContentEncoding.Count == 0)
        {
            try
            {
                var rewritten = PlaybackInfoRewriter.RewriteForProxy(original, out var count);
                if (rewritten != null)
                {
                    response.ContentLength = rewritten.Length;
                    payload = rewritten;
                    _logger.LogInformation("PlaybackInfo for {ItemId}: {Count} TorrServer source(s) offered as a direct play through the server", itemId, count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not rewrite the PlaybackInfo answer for {ItemId}; sending it unchanged", itemId);
            }
        }

        if (payload.Length > 0)
        {
            await originalBody.WriteAsync(payload, context.RequestAborted);
        }
    }

    private bool IsTorrServerItem(Guid itemId)
    {
        try
        {
            var path = _libraryManager.GetItemById(itemId)?.Path;
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            {
                return false;
            }

            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[4096];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return PlaybackInfoRewriter.IsTorrServerStreamUrl(new string(buffer, 0, read).Trim());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not inspect item {ItemId}", itemId);
            return false;
        }
    }
}

/// <summary>The request and response edits of <see cref="PlaybackRoutingMiddleware"/>, free of HTTP plumbing.</summary>
internal static class PlaybackInfoRewriter
{
    private static readonly Regex PlaybackInfoPath = new(
        @"/Items/(?<id>[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/PlaybackInfo/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Every TorrServer stream URL contains it; JSON escapes neither '/' nor '?'.
    private static readonly byte[] StreamMarker = Encoding.ASCII.GetBytes("/stream?");

    /// <summary>True on the releases whose static stream proxies a remote source with Range (10.11.0 and later).</summary>
    public static bool ProxyThroughServer(Version? jellyfinVersion)
        => jellyfinVersion != null && jellyfinVersion >= new Version(10, 11, 0);

    /// <summary><c>{BaseUrl}/Items/{id}/PlaybackInfo</c>, the GET and POST route of MediaInfoController.</summary>
    public static bool TryMatchPath(string? path, out Guid itemId)
    {
        itemId = Guid.Empty;
        var match = PlaybackInfoPath.Match(path ?? string.Empty);
        return match.Success && Guid.TryParse(match.Groups["id"].Value, out itemId);
    }

    /// <summary>An http(s) TorrServer stream URL as the plugin writes it: <c>{base}/stream?link={hash}&amp;index={id}&amp;play</c>.</summary>
    public static bool IsTorrServerStreamUrl(string? url)
    {
        return !string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.AbsolutePath.EndsWith("/stream", StringComparison.OrdinalIgnoreCase)
            && TorrentHash.TryExtractFromStrm(uri.Query, out _);
    }

    /// <summary>The query with every <c>enableDirectPlay</c> replaced by <c>enableDirectPlay=false</c>.</summary>
    public static QueryString ForceNoDirectPlay(QueryString query)
    {
        var pairs = QueryHelpers.ParseQuery(query.Value)
            .Where(p => !p.Key.Equals("enableDirectPlay", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p.Value.Select(v => new KeyValuePair<string, string?>(p.Key, v)))
            .Append(new KeyValuePair<string, string?>("enableDirectPlay", "false"));
        return QueryString.Create(pairs);
    }

    /// <summary>
    /// The PlaybackInfo answer with every TorrServer source (<c>IsRemote=true</c>, a TorrServer stream URL as path)
    /// turned into <c>IsRemote=false, Protocol=File</c>; null when there is none. Property names are matched
    /// regardless of case (clients may ask for camelCase JSON).
    /// </summary>
    public static byte[]? RewriteForProxy(ReadOnlySpan<byte> json, out int count)
    {
        count = 0;

        // Most answers carry no TorrServer URL at all: skip parsing them.
        if (json.IndexOf(StreamMarker) < 0 || JsonNode.Parse(json) is not JsonObject root || Find(root, "MediaSources") is not JsonArray sources)
        {
            return null;
        }

        foreach (var source in sources.OfType<JsonObject>())
        {
            if (!IsTorrServerStreamUrl(ReadString(source, "Path")) || !IsTrue(Find(source, "IsRemote")))
            {
                continue;
            }

            Set(source, "IsRemote", JsonValue.Create(false));
            var protocol = Find(source, "Protocol");
            if (protocol is JsonValue value && value.TryGetValue<int>(out _))
            {
                Set(source, "Protocol", JsonValue.Create(0));
            }
            else
            {
                Set(source, "Protocol", JsonValue.Create("File"));
            }

            count++;
        }

        return count == 0 ? null : Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions));
    }

    private static JsonNode? Find(JsonObject obj, string name)
    {
        foreach (var (key, value) in obj)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static void Set(JsonObject obj, string name, JsonNode value)
    {
        var key = obj.Select(p => p.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
        obj[key] = value;
    }

    private static string? ReadString(JsonObject obj, string name)
        => Find(obj, name) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsTrue(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
