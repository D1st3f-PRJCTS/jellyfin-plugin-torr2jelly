using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine;

public partial class StrmEngine
{
    // ------------------------------------------------------------------------------------------------------------
    // File writing
    // ------------------------------------------------------------------------------------------------------------

    private static async Task<bool> WriteNfoAsync(FileTransaction tx, string path, string content, bool preserveExisting, CancellationToken ct)
    {
        if (preserveExisting && File.Exists(path))
        {
            return false;
        }

        return await tx.WriteTextIfChangedAsync(path, content, ct);
    }

    /// <summary>
    /// Downloads a poster (http(s), an image, at most <see cref="MaxPosterBytes"/>) into a temporary file in the plugin's
    /// data folder, outside the engine lock. Returns the temporary file, or null when there is no usable poster.
    /// </summary>
    private async Task<string?> DownloadPosterToTemporaryAsync(string posterUrl, CancellationToken ct)
    {
        string? tmpPath = null;
        try
        {
            if (!Uri.TryCreate(posterUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                _logger.LogWarning("Ignoring poster URL that is not http(s)");
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Poster download from {Host} failed with HTTP {Status}", uri.Host, (int)response.StatusCode);
                return null;
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType == null || !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Ignoring poster from {Host}: content type '{Type}' is not an image", uri.Host, mediaType);
                return null;
            }

            if (response.Content.Headers.ContentLength is long declared && declared > MaxPosterBytes)
            {
                _logger.LogWarning("Ignoring poster from {Host}: {Size} bytes is over the {Max} byte limit", uri.Host, declared, MaxPosterBytes);
                return null;
            }

            var dir = Path.Combine(_appPaths.DataPath, "torr2jelly", "tmp");
            Directory.CreateDirectory(dir);
            tmpPath = Path.Combine(dir, $"poster-{Guid.NewGuid():N}.tmp");
            long total = 0;

            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using (var destination = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(), ct)) > 0)
                {
                    total += read;
                    if (total > MaxPosterBytes)
                    {
                        _logger.LogWarning("Ignoring poster from {Host}: it is over the {Max} byte limit", uri.Host, MaxPosterBytes);
                        return null;
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            if (total == 0)
            {
                return null;
            }

            var done = tmpPath;
            tmpPath = null;
            return done;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to download poster");
            return null;
        }
        finally
        {
            if (tmpPath != null)
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch (Exception)
                {
                    // best effort
                }
            }
        }
    }

    /// <summary>Puts a downloaded poster in place as <c>poster.jpg</c> when the folder has none yet.</summary>
    private bool PlacePoster(FileTransaction tx, string targetDir, string? posterFile)
    {
        if (posterFile == null || !File.Exists(posterFile))
        {
            return false;
        }

        try
        {
            var posterPath = Path.Combine(targetDir, "poster.jpg");
            if (File.Exists(posterPath))
            {
                return false;
            }

            // A copy next to its final place first: the move into place is then a rename on the same disk.
            var staged = Path.Combine(targetDir, $".poster-{Guid.NewGuid():N}.tmp");
            tx.EnsureDirectory(targetDir);
            File.Copy(posterFile, staged);
            try
            {
                return tx.CreateFromTemporary(staged, posterPath);
            }
            finally
            {
                if (File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to save the poster in {Dir}", targetDir);
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // NFO
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The movie.nfo of a folder with one movie (and its versions); Jellyfin reads it before any other NFO there. Absent:
    /// written with what the plugin knows. Present (the plugin's from the add, Jellyfin's NFO saver's, the user's): kept
    /// as it is, only the ids it lacks go in, and the probed stream details when they are written at all (see
    /// <see cref="MovieNfoIds"/>, <see cref="StreamDetailsNfo"/>); with <paramref name="createOnly"/> it is not touched.
    /// No "{folder}.nfo" is written next to it: Jellyfin never reads one where a movie.nfo is.
    /// </summary>
    private async Task<bool> WriteMovieNfoAsync(
        FileTransaction tx,
        string movieDir,
        string title,
        string? originalTitle,
        int? year,
        int? tmdbId,
        string? imdbId,
        bool createOnly,
        CancellationToken ct,
        MediaProbeResult? streamDetails = null)
    {
        try
        {
            var tmdb = tmdbId.HasValue && tmdbId.Value > 0 ? tmdbId : null;
            var imdb = NormalizeImdbId(imdbId);
            var movieNfoPath = Path.Combine(movieDir, "movie.nfo");
            if (!File.Exists(movieNfoPath))
            {
                var nfoContent = StreamDetailsNfo.Merge(BuildMovieNfoXml(title, originalTitle, year, tmdb, imdb), streamDetails);
                return await tx.WriteTextIfChangedAsync(movieNfoPath, nfoContent, ct);
            }

            if (createOnly)
            {
                return false;
            }

            // Only a file the plugin can write back exactly as it was, apart from its additions: the size of an NFO, in
            // UTF-8 (as the plugin writes it). Anything else is left as it is.
            if (new FileInfo(movieNfoPath).Length > MaxNfoBytes)
            {
                _logger.LogDebug("Not adding ids to {File}: it is larger than an .nfo should be", movieNfoPath);
                return false;
            }

            var current = LibraryIndex.ReadText(movieNfoPath, MaxNfoBytes);
            if (current == null || !MovieNfoIds.IsUtf8(current))
            {
                return false;
            }

            // The ids it lacks; stream details only when it has none of its own (Jellyfin's NFO saver writes its own,
            // and replacing them on every sync would make the two take turns rewriting the file).
            var updated = MovieNfoIds.AddMissing(current, tmdb, imdb) ?? current;
            if (streamDetails != null && !MovieNfoIds.HasFileInfo(updated))
            {
                updated = StreamDetailsNfo.Merge(updated, streamDetails);
            }

            return !string.Equals(updated, current, StringComparison.Ordinal) && await tx.WriteTextIfChangedAsync(movieNfoPath, updated, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write movie NFO for {Title}", title);
            return false;
        }
    }

    private async Task<bool> WriteMovieItemNfoAsync(
        FileTransaction tx,
        string movieDir,
        string itemBaseName,
        string title,
        string? originalTitle,
        int? year,
        CancellationToken ct)
    {
        try
        {
            // Per-item NFOs of a collection carry no ids, so an existing one is never replaced.
            var nfoContent = BuildMovieNfoXml(title, originalTitle, year, null, null);
            var itemNfoPath = Path.Combine(movieDir, $"{itemBaseName}.nfo");
            return await WriteNfoAsync(tx, itemNfoPath, nfoContent, preserveExisting: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write movie item NFO for {Title}", title);
            return false;
        }
    }

    private async Task<bool> WriteShowNfoAsync(
        FileTransaction tx,
        string showDir,
        string title,
        string? originalTitle,
        int? year,
        int? tmdbId,
        string? imdbId,
        CancellationToken ct,
        int? tvdbId = null,
        bool createOnly = false)
    {
        try
        {
            var tmdb = tmdbId.HasValue && tmdbId.Value > 0 ? tmdbId : null;
            var tvdb = tvdbId.HasValue && tvdbId.Value > 0 ? tvdbId : null;
            var imdb = NormalizeImdbId(imdbId);
            var hasId = tmdb.HasValue || tvdb.HasValue || imdb != null;

            var sb = new StringBuilder();
            AppendLine(sb, "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>");
            AppendLine(sb, "<tvshow>");
            AppendTitleBlock(sb, title, originalTitle, year, hasId);
            if (tmdb.HasValue)
            {
                AppendLine(sb, $"  <uniqueid type=\"tmdb\" default=\"true\">{tmdb.Value.ToString(CultureInfo.InvariantCulture)}</uniqueid>");
                AppendLine(sb, $"  <tmdbid>{tmdb.Value.ToString(CultureInfo.InvariantCulture)}</tmdbid>");
            }
            if (tvdb.HasValue)
            {
                AppendLine(sb, $"  <uniqueid type=\"tvdb\"{(tmdb.HasValue ? string.Empty : " default=\"true\"")}>{tvdb.Value.ToString(CultureInfo.InvariantCulture)}</uniqueid>");
                AppendLine(sb, $"  <tvdbid>{tvdb.Value.ToString(CultureInfo.InvariantCulture)}</tvdbid>");
            }
            if (imdb != null)
            {
                // Never a bare <id>: Jellyfin reads that as the TVDB id of a series.
                AppendLine(sb, $"  <uniqueid type=\"imdb\"{(tmdb.HasValue || tvdb.HasValue ? string.Empty : " default=\"true\"")}>{Xml(imdb)}</uniqueid>");
                AppendLine(sb, $"  <imdb_id>{Xml(imdb)}</imdb_id>");
            }
            AppendLine(sb, "</tvshow>");

            var nfoPath = Path.Combine(showDir, "tvshow.nfo");
            return await WriteNfoAsync(tx, nfoPath, sb.ToString(), preserveExisting: createOnly || !hasId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write show NFO for {Title}", title);
            return false;
        }
    }

    private static string BuildMovieNfoXml(string title, string? originalTitle, int? year, int? tmdbId, string? imdbId)
    {
        var hasId = tmdbId.HasValue || imdbId != null;
        var sb = new StringBuilder();
        AppendLine(sb, "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>");
        AppendLine(sb, "<movie>");
        AppendTitleBlock(sb, title, originalTitle, year, hasId);
        if (tmdbId.HasValue)
        {
            AppendLine(sb, $"  <uniqueid type=\"tmdb\" default=\"true\">{tmdbId.Value.ToString(CultureInfo.InvariantCulture)}</uniqueid>");
            AppendLine(sb, $"  <tmdbid>{tmdbId.Value.ToString(CultureInfo.InvariantCulture)}</tmdbid>");
        }
        if (imdbId != null)
        {
            AppendLine(sb, $"  <uniqueid type=\"imdb\"{(tmdbId.HasValue ? string.Empty : " default=\"true\"")}>{Xml(imdbId)}</uniqueid>");
            AppendLine(sb, $"  <imdbid>{Xml(imdbId)}</imdbid>");
            AppendLine(sb, $"  <id>{Xml(imdbId)}</id>");
        }
        AppendLine(sb, "</movie>");
        return sb.ToString();
    }

    /// <summary>
    /// Writes the title/originaltitle/year elements (each at most once).
    /// If external IDs exist, title/originaltitle are omitted so Jellyfin fetches metadata in the library's language.
    /// Without an external ID: a Cyrillic title is written as &lt;title&gt; (already localized); a Latin title is
    /// written only as &lt;originaltitle&gt;, so Jellyfin matches against TMDB and fills in the localized title.
    /// </summary>
    private static void AppendTitleBlock(StringBuilder sb, string title, string? originalTitle, int? year, bool hasId)
    {
        title ??= string.Empty;
        var hasCyrillic = title.Any(c => (c >= 0x0400 && c <= 0x04FF) || (c >= 0x0500 && c <= 0x052F));
        if (hasCyrillic)
        {
            AppendLine(sb, $"  <title>{Xml(title)}</title>");
        }

        string? originalToWrite = null;
        if (!string.IsNullOrWhiteSpace(originalTitle) && !originalTitle.Equals(title, StringComparison.OrdinalIgnoreCase))
        {
            originalToWrite = originalTitle;
        }
        else if (!hasCyrillic && !hasId && !string.IsNullOrWhiteSpace(title))
        {
            originalToWrite = title;
        }

        if (originalToWrite != null)
        {
            AppendLine(sb, $"  <originaltitle>{Xml(originalToWrite)}</originaltitle>");
        }

        if (year.HasValue)
        {
            AppendLine(sb, $"  <year>{year.Value.ToString(CultureInfo.InvariantCulture)}</year>");
        }
    }

    private static void AppendLine(StringBuilder sb, string line)
    {
        sb.Append(line).Append('\n');
    }

    /// <summary>Strips characters that are invalid in XML 1.0, then escapes the rest.</summary>
    private static string Xml(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                sb.Append(c).Append(value[i + 1]);
                i++;
            }
            else if (XmlConvert.IsXmlChar(c))
            {
                sb.Append(c);
            }
        }

        return SecurityElement.Escape(sb.ToString()) ?? string.Empty;
    }

    /// <summary>"tt0700603", "TT0700603" or a bare number become "tt0700603"; anything else is dropped (null).</summary>
    private static string? NormalizeImdbId(string? imdbId)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return null;
        }

        var id = imdbId.Trim();
        if (id.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            id = "tt" + id[2..];
        }
        else if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
        {
            id = "tt" + number.ToString("D7", CultureInfo.InvariantCulture);
        }

        return Regex.IsMatch(id, @"^tt\d{1,10}$") ? id : null;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
