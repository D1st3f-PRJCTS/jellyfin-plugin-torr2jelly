using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Engine;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>Outcome of <c>PATCH /t2j/config</c>.</summary>
public sealed record EnginePatchResult(IReadOnlyList<string> Applied, IReadOnlyList<string> RestartRequired);

/// <summary>An engine call that failed with a message fit for the admin page (never a secret, never a stack).</summary>
public sealed class EngineApiException : Exception
{
    public EngineApiException(string message, HttpStatusCode? status = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode? Status { get; }
}

/// <summary>
/// The engine's management API (<c>/t2j/*</c>, engine API 1) plus the TorrServer-compatible list call, used for both
/// backends. Mutating calls carry the plugin's token.
/// </summary>
public class EngineApiClient
{
    public const string HttpClientName = "Torr2JellyEngine";

    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ImportTimeout = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EnginePaths _paths;

    public EngineApiClient(IHttpClientFactory httpClientFactory, EnginePaths paths)
    {
        _httpClientFactory = httpClientFactory;
        _paths = paths;
    }

    public static string BaseUrl(EngineConfiguration engine) => "http://" + EngineConfigBuilder.ListenAddress(engine.Normalized());

    private HttpClient Client()
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        client.Timeout = Timeout.InfiniteTimeSpan; // per call, below
        return client;
    }

    private HttpRequestMessage Request(HttpMethod method, string url, bool authorize)
    {
        var request = new HttpRequestMessage(method, url);
        if (authorize)
        {
            var token = _paths.TryReadToken();
            if (token != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            return await Client().SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EngineApiException($"The engine did not answer within {timeout.TotalSeconds:0} s.", null, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new EngineApiException("The engine is not reachable.", null, ex);
        }
    }

    public async Task<EngineHealth?> GetHealthAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var request = Request(HttpMethod.Get, baseUrl + "/t2j/health", authorize: false);
            using var response = await SendAsync(request, TimeSpan.FromSeconds(3), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return EngineHealth.Parse(await ReadBoundedAsync(response, 256 * 1024, cancellationToken));
        }
        catch (EngineApiException)
        {
            return null;
        }
    }

    public async Task<EnginePatchResult> PatchConfigAsync(string baseUrl, JsonObject patch, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Patch, baseUrl + "/t2j/config", authorize: true);
        request.Content = new StringContent(patch.ToJsonString(), Encoding.UTF8, "application/merge-patch+json");
        using var response = await SendAsync(request, ShortTimeout, cancellationToken);
        var body = await ReadBoundedAsync(response, 256 * 1024, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new EngineApiException($"The engine refused the settings: HTTP {(int)response.StatusCode} {Describe(body)}", response.StatusCode);
        }

        var root = TryParse(body);
        return new EnginePatchResult(StringList(root?["applied"]), StringList(root?["restart_required"]));
    }

    public async Task<bool> ShutdownAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var request = Request(HttpMethod.Post, baseUrl + "/t2j/shutdown", authorize: true);
            using var response = await SendAsync(request, ShortTimeout, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (EngineApiException)
        {
            return false;
        }
    }

    /// <summary>
    /// Hashes of the torrents a TorrServer-compatible backend stores (<c>/torrents list</c>: never loads a torrent).
    /// Null if the backend could not be asked.
    /// </summary>
    public async Task<HashSet<string>?> ListHashesAsync(string baseUrl, CancellationToken cancellationToken)
    {
        var torrents = await ListAsync(baseUrl, cancellationToken);
        return torrents?.Select(t => TorrentHash.Normalize(t.Hash)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<List<TorrTorrent>?> ListAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var request = Request(HttpMethod.Post, baseUrl + "/torrents", authorize: false);
            request.Content = JsonContent.Create(new { action = "list" });
            using var response = await SendAsync(request, TimeSpan.FromSeconds(15), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var list = JsonSerializer.Deserialize<List<TorrTorrent>>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return list?.Where(t => TorrentHash.IsValid(t.Hash)).ToList();
        }
        catch (Exception ex) when (ex is EngineApiException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Imports a copy of TorrServer's config.db the engine can read at <paramref name="path"/>.</summary>
    public async Task<JsonObject> ImportTorrServerFromPathAsync(string baseUrl, string path, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, baseUrl + "/t2j/import/torrserver", authorize: true);
        request.Content = JsonContent.Create(new { path });
        return await ImportCallAsync(request, cancellationToken);
    }

    /// <summary>Imports an uploaded copy of TorrServer's config.db.</summary>
    public async Task<JsonObject> ImportTorrServerUploadAsync(string baseUrl, Stream db, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, baseUrl + "/t2j/import/torrserver", authorize: true);
        var form = new MultipartFormDataContent();
        var file = new StreamContent(db);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "db", "config.db");
        request.Content = form;
        return await ImportCallAsync(request, cancellationToken);
    }

    /// <summary>Starts copying TorrServer's piece cache (hash-checked) into the engine. Null: the engine cannot do it yet.</summary>
    public async Task<JsonObject?> ImportCacheAsync(string baseUrl, string path, IReadOnlyCollection<string>? hashes, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, baseUrl + "/t2j/import/torrserver-cache", authorize: true);
        var body = new JsonObject { ["path"] = path };
        if (hashes is { Count: > 0 })
        {
            body["hashes"] = new JsonArray(hashes.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray());
        }

        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await SendAsync(request, ShortTimeout, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return null;
        }

        var text = await ReadBoundedAsync(response, 256 * 1024, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new EngineApiException($"The engine refused the cache import: HTTP {(int)response.StatusCode} {Describe(text)}", response.StatusCode);
        }

        return TryParse(text) ?? new JsonObject();
    }

    /// <summary>Progress of the cache import. Null: the engine has no such import (yet).</summary>
    public async Task<JsonObject?> GetImportStatusAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var request = Request(HttpMethod.Get, baseUrl + "/t2j/import/status", authorize: true);
            using var response = await SendAsync(request, ShortTimeout, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return TryParse(await ReadBoundedAsync(response, 256 * 1024, cancellationToken));
        }
        catch (EngineApiException)
        {
            return null;
        }
    }

    /// <summary>
    /// The registered domains of the trackers of the engine's private torrents (the real announce hosts, from their
    /// metadata), as a suggestion for <c>PrivateTrackerHosts</c>. Null: this engine version has no such list.
    /// </summary>
    public async Task<JsonObject?> GetPrivateTrackerHostsAsync(string baseUrl, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, baseUrl + "/t2j/trackers/private-hosts", authorize: true);
        using var response = await SendAsync(request, TimeSpan.FromSeconds(15), cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return null;
        }

        var text = await ReadBoundedAsync(response, 1024 * 1024, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new EngineApiException($"The engine refused the tracker list: HTTP {(int)response.StatusCode} {Describe(text)}", response.StatusCode);
        }

        return TryParse(text) ?? new JsonObject();
    }

    private async Task<JsonObject> ImportCallAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(request, ImportTimeout, cancellationToken);
        var text = await ReadBoundedAsync(response, 1024 * 1024, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new EngineApiException($"The engine refused the import: HTTP {(int)response.StatusCode} {Describe(text)}", response.StatusCode);
        }

        return TryParse(text) ?? new JsonObject();
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[Math.Min(maxBytes, 64 * 1024)];
        using var ms = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length >= maxBytes)
            {
                break;
            }
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static JsonObject? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> StringList(JsonNode? node)
    {
        var list = new List<string>();
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    list.Add(s);
                }
            }
        }

        return list;
    }

    // The engine's error message ("error" of a JSON body, or the first line of plain text), short.
    private static string Describe(string body)
    {
        var root = TryParse(body);
        var text = root?["error"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : body;
        text = (text ?? string.Empty).Trim().Split('\n')[0].Trim();
        return text.Length > 300 ? text[..300] : text;
    }
}
