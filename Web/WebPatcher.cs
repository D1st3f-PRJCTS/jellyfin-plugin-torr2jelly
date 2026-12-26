using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Web;

public static class WebPatcher
{
    // Web client folders to try when the host does not report one (typical Docker / Debian / package layouts).
    private static readonly string[] CandidateWebDirs =
    {
        "/jellyfin/jellyfin-web",
        "/usr/share/jellyfin/web",
        "/var/lib/jellyfin/web"
    };

    // Every script tag an earlier release (or this one) injected, whatever its attributes or URL form.
    internal static readonly Regex ExistingScriptTag = new(
        @"<script\b[^>]*(?:/Plugins/Torr2Jelly/search\.js|torr2jellysearch)[^>]*>\s*</script>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The tag that loads the search integration. The URL is relative to <c>index.html</c> (<c>/web/index.html</c>),
    /// so it resolves to <c>{BaseUrl}/Plugins/Torr2Jelly/search.js</c> whatever base URL Jellyfin runs under; the
    /// version query makes a browser fetch a new script after a plugin update.
    /// </summary>
    internal static string BuildScriptTag()
    {
        var version = typeof(WebPatcher).Assembly.GetName().Version?.ToString() ?? "0";
        return $"<script defer src=\"../Plugins/Torr2Jelly/search.js?v={version}\"></script>";
    }

    /// <summary>
    /// The script is added while the page is served (<see cref="WebIndexInjectionMiddleware"/>); the file on disk is
    /// never patched. Releases up to 1.2.3 wrote the tag into <c>index.html</c> itself: such a tag is removed here once,
    /// with an atomic replace, so an uninstalled plugin leaves no tag behind that loads a missing script. A read-only
    /// web folder (the official Docker image) is left alone: it was never patched.
    /// </summary>
    public static void RemoveLegacyScriptTags(ILogger logger, string? webPath = null)
    {
        try
        {
            foreach (var dir in GetCandidateDirs(webPath))
            {
                var indexPath = Path.Combine(dir, "index.html");
                if (File.Exists(indexPath))
                {
                    CleanIndexHtml(indexPath, logger);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to inspect the Jellyfin web client index.html for an old Torr2Jelly script tag");
        }
    }

    private static IEnumerable<string> GetCandidateDirs(string? webPath)
    {
        if (!string.IsNullOrWhiteSpace(webPath))
        {
            yield return webPath;
        }

        foreach (var dir in CandidateWebDirs)
        {
            yield return dir;
        }
    }

    /// <summary>
    /// Returns <paramref name="html"/> with exactly one <paramref name="tag"/>: an older Torr2Jelly script tag is
    /// replaced (further copies are removed), otherwise the tag is added before <c>&lt;/head&gt;</c>. Returns
    /// <c>null</c> when there is nowhere to put it. <paramref name="changed"/> says whether the text differs.
    /// </summary>
    internal static string? ApplyScriptTag(string html, string tag, out bool changed)
    {
        changed = false;

        var matches = ExistingScriptTag.Matches(html);
        if (matches.Count == 1 && string.Equals(matches[0].Value, tag, StringComparison.Ordinal))
        {
            return html;
        }

        if (matches.Count > 0)
        {
            var first = true;
            var replaced = ExistingScriptTag.Replace(html, _ =>
            {
                if (first)
                {
                    first = false;
                    return tag;
                }

                return string.Empty;
            });

            changed = true;
            return replaced;
        }

        var headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headEnd < 0)
        {
            return null;
        }

        changed = true;
        return html.Insert(headEnd, tag);
    }

    /// <summary>
    /// Returns <paramref name="html"/> without any Torr2Jelly script tag; <paramref name="changed"/> says whether one
    /// was there.
    /// </summary>
    internal static string RemoveScriptTags(string html, out bool changed)
    {
        changed = ExistingScriptTag.IsMatch(html);
        return changed ? ExistingScriptTag.Replace(html, string.Empty) : html;
    }

    private static void CleanIndexHtml(string indexPath, ILogger logger)
    {
        var content = File.ReadAllText(indexPath);
        var cleaned = RemoveScriptTags(content, out var changed);
        if (!changed)
        {
            return;
        }

        // Written next to the page and moved over it: a crash or a full disk leaves either the old or the new page,
        // never a truncated one.
        var temp = indexPath + ".t2j-tmp";
        try
        {
            File.WriteAllText(temp, cleaned);
            File.Move(temp, indexPath, overwrite: true);
            logger.LogInformation("Removed the old Torr2Jelly script tag from {Path}; the script is now added while the page is served", indexPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            logger.LogInformation("{Path} still carries an old Torr2Jelly script tag and is read-only; the served page gets the current tag instead", indexPath);
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception cleanup) when (cleanup is UnauthorizedAccessException or IOException)
            {
                logger.LogDebug(cleanup, "Could not remove {Temp}", temp);
            }
        }
    }
}
