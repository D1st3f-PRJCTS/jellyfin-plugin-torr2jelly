using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>
/// Applies a (possibly partial) settings payload to the stored configuration. The settings page only sends the
/// fields it has controls for; everything it leaves out keeps its stored value instead of falling back to a default.
/// </summary>
internal static class SettingsMerger
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = true
    };

    // Properties the client may not change.
    private static readonly HashSet<string> ReadOnlyProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(PluginConfiguration.ConfigVersion),
        nameof(PluginConfiguration.AudioSettingsVersion),

        // The engine and its mode change only through the Engine API: switching the mode rewrites the .strm files.
        nameof(PluginConfiguration.Engine)
    };

    /// <summary>
    /// Secrets: never returned by <c>GET Settings</c> (see <see cref="ToPublicView"/>), and only written when the
    /// payload carries a non-empty value, or <c>Clear{Name}: true</c> to remove the stored one.
    /// </summary>
    internal static readonly string[] SecretProperties =
    {
        nameof(PluginConfiguration.ProwlarrApiKey),
        nameof(PluginConfiguration.TorznabApiKey),
        nameof(PluginConfiguration.TmdbApiKey),
        nameof(PluginConfiguration.TelegramBotToken),
        nameof(PluginConfiguration.TelegramChatId),
        nameof(PluginConfiguration.ExternalTorrServerToken)
    };

    /// <summary>
    /// The configuration as <c>GET Settings</c> returns it: every secret blanked, with <c>Has{Name}</c> telling
    /// whether one is stored.
    /// </summary>
    public static JsonObject ToPublicView(PluginConfiguration config)
    {
        var node = JsonSerializer.SerializeToNode(config, JsonOptions) as JsonObject ?? new JsonObject();
        foreach (var name in SecretProperties)
        {
            var value = typeof(PluginConfiguration).GetProperty(name)?.GetValue(config) as string;
            node[name] = string.Empty;
            node["Has" + name] = !string.IsNullOrWhiteSpace(value);
        }

        return node;
    }

    private static readonly PropertyInfo[] StringProperties = typeof(PluginConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.PropertyType == typeof(string) && p.CanRead && p.CanWrite)
        .ToArray();

    /// <summary>
    /// Overlays the top-level properties of <paramref name="incoming"/> (matched case-insensitively, unknown ones
    /// ignored, <c>null</c> values ignored) onto a copy of <paramref name="current"/>, then normalises and validates
    /// the result. <paramref name="current"/> itself is never modified.
    /// </summary>
    public static bool TryMerge(PluginConfiguration current, JsonElement incoming, out PluginConfiguration merged, out string? error)
    {
        merged = current;
        error = null;

        if (incoming.ValueKind != JsonValueKind.Object)
        {
            error = "The settings payload must be a JSON object.";
            return false;
        }

        if (JsonSerializer.SerializeToNode(current, JsonOptions) is not JsonObject node)
        {
            error = "The stored settings could not be read.";
            return false;
        }

        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in node)
        {
            keys[pair.Key] = pair.Key;
        }

        foreach (var property in incoming.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Null ||
                ReadOnlyProperties.Contains(property.Name) ||
                !keys.TryGetValue(property.Name, out var key))
            {
                continue;
            }

            // A blank secret means "not passed": the page never receives the stored value, so it cannot send it back.
            if (SecretProperties.Contains(key, StringComparer.Ordinal) &&
                (property.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.Value.GetString())))
            {
                continue;
            }

            node[key] = JsonNode.Parse(property.Value.GetRawText());
        }

        foreach (var name in SecretProperties)
        {
            var passed = incoming.EnumerateObject().Any(p =>
                p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()));
            var clear = incoming.EnumerateObject().Any(p =>
                p.Name.Equals("Clear" + name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.True);
            if (clear && !passed)
            {
                node[name] = string.Empty;
            }
        }

        PluginConfiguration? result;
        try
        {
            result = node.Deserialize<PluginConfiguration>(JsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"Invalid value for '{ex.Path}'.";
            return false;
        }

        if (result == null)
        {
            error = "The settings payload could not be read.";
            return false;
        }

        if (!Normalize(current, result, out error))
        {
            return false;
        }

        merged = result;
        return true;
    }

    private static bool Normalize(PluginConfiguration current, PluginConfiguration config, out string? error)
    {
        error = null;

        config.ConfigVersion = current.ConfigVersion;

        foreach (var property in StringProperties)
        {
            var value = (string?)property.GetValue(config);
            property.SetValue(config, value?.Trim() ?? string.Empty);
        }

        // A blank template would produce nameless files and folders.
        var defaults = new PluginConfiguration();
        if (config.MovieFolderTemplate.Length == 0) config.MovieFolderTemplate = defaults.MovieFolderTemplate;
        if (config.MovieFileTemplate.Length == 0) config.MovieFileTemplate = defaults.MovieFileTemplate;
        if (config.ShowFolderTemplate.Length == 0) config.ShowFolderTemplate = defaults.ShowFolderTemplate;
        if (config.ShowSeasonFolderTemplate.Length == 0) config.ShowSeasonFolderTemplate = defaults.ShowSeasonFolderTemplate;
        if (config.ShowEpisodeFileTemplate.Length == 0) config.ShowEpisodeFileTemplate = defaults.ShowEpisodeFileTemplate;

        var numbers = new (string Name, int Value, int Max)[]
        {
            (nameof(PluginConfiguration.CacheSizeMb), config.CacheSizeMb, int.MaxValue),
            (nameof(PluginConfiguration.PreloadCachePercent), config.PreloadCachePercent, 100),
            (nameof(PluginConfiguration.ReaderReadAHeadPercent), config.ReaderReadAHeadPercent, 100),
            (nameof(PluginConfiguration.TorrentDisconnectTimeout), config.TorrentDisconnectTimeout, int.MaxValue),
            (nameof(PluginConfiguration.UploadRateLimitKbps), config.UploadRateLimitKbps, int.MaxValue),
            (nameof(PluginConfiguration.AutoSyncIntervalMinutes), config.AutoSyncIntervalMinutes, int.MaxValue)
        };

        foreach (var (name, value, max) in numbers)
        {
            if (value < 0 || value > max)
            {
                error = max == int.MaxValue
                    ? $"{name} must not be negative."
                    : $"{name} must be between 0 and {max}.";
                return false;
            }
        }

        // TorrServer stores these normalised (SetBTSets): ReaderReadAHead 5..100, CacheSize 0 -> 64 MiB,
        // TorrentDisconnectTimeout 0 -> 30 s. Keep the plugin's values within what TorrServer keeps.
        config.ReaderReadAHeadPercent = Math.Clamp(config.ReaderReadAHeadPercent, 5, 100);
        config.CacheSizeMb = Math.Max(1, config.CacheSizeMb);
        config.TorrentDisconnectTimeout = Math.Max(1, config.TorrentDisconnectTimeout);

        // Only a changed URL is validated: a value that was stored earlier must not block saving something else.
        var urls = new (string Name, string New, string Old)[]
        {
            (nameof(PluginConfiguration.ExternalTorrServerUrl), config.ExternalTorrServerUrl, current.ExternalTorrServerUrl),
            (nameof(PluginConfiguration.TorrServerStreamUrl), config.TorrServerStreamUrl, current.TorrServerStreamUrl),
            (nameof(PluginConfiguration.ProwlarrUrl), config.ProwlarrUrl, current.ProwlarrUrl),
            (nameof(PluginConfiguration.TorznabUrl), config.TorznabUrl, current.TorznabUrl)
        };

        foreach (var (name, newValue, oldValue) in urls)
        {
            if (newValue.Length > 0 &&
                !string.Equals(newValue, oldValue?.Trim(), StringComparison.Ordinal) &&
                !IsHttpUrl(newValue))
            {
                error = $"{name} must be an http:// or https:// URL.";
                return false;
            }
        }

        if (config.ForwardedPortFilePath.Length > 0 &&
            !string.Equals(config.ForwardedPortFilePath, current.ForwardedPortFilePath?.Trim(), StringComparison.Ordinal) &&
            !config.ForwardedPortFilePath
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .All(System.IO.Path.IsPathRooted))
        {
            error = $"{nameof(PluginConfiguration.ForwardedPortFilePath)} must be an absolute path (several paths may be separated by ';').";
            return false;
        }

        // Lists: a hand-written or older client payload may contain null entries.
        config.DisabledTrackers = (config.DisabledTrackers ?? new List<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // New episodes: TMDb ids are positive numbers; the interval and the per-run limit stay within sane bounds.
        config.AutoEpisodesDisabledSeries = (config.AutoEpisodesDisabledSeries ?? new List<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Where(t => t.Length <= 10 && t.All(char.IsAsciiDigit))
            .Distinct(StringComparer.Ordinal)
            .Take(2000)
            .ToList();
        config.AutoEpisodesIntervalMinutes = Math.Clamp(config.AutoEpisodesIntervalMinutes, 15, 7 * 24 * 60);
        config.AutoEpisodesMaxSeriesPerRun = Math.Clamp(config.AutoEpisodesMaxSeriesPerRun, 1, 100);
        config.AutoMoviesMaxPerRun = Math.Clamp(config.AutoMoviesMaxPerRun, 1, 50);
        config.RequestsPerUserLimit = Math.Clamp(config.RequestsPerUserLimit, 0, 1000);
        config.RequestsPerUserDays = Math.Clamp(config.RequestsPerUserDays, 1, 365);

        if (!FeatureSettings.Normalize(current, config, out error))
        {
            return false;
        }

        var rules = new List<TrackerRule>();
        foreach (var rule in config.TrackerRules ?? new List<TrackerRule>())
        {
            if (rule == null || string.IsNullOrWhiteSpace(rule.Tracker))
            {
                continue;
            }

            rule.Tracker = rule.Tracker.Trim();
            rule.AllowedTags = (rule.AllowedTags ?? new List<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToList();
            rules.Add(rule);
        }

        config.TrackerRules = rules;

        var categories = new List<CategoryMapping>();
        foreach (var category in config.Categories ?? new List<CategoryMapping>())
        {
            if (category == null)
            {
                continue;
            }

            category.Name = (category.Name ?? string.Empty).Trim();
            category.Folder = (category.Folder ?? string.Empty).Trim();
            if (category.Name.Length == 0 && category.Folder.Length == 0)
            {
                continue;
            }

            if (category.Name.Length == 0 || category.Folder.Length == 0)
            {
                error = "Every category needs both a name and a folder.";
                return false;
            }

            category.Type = string.Equals(category.Type, "show", StringComparison.OrdinalIgnoreCase) ? "show" : "movie";
            category.ProwlarrCategories = (category.ProwlarrCategories ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();
            categories.Add(category);
        }

        config.Categories = categories;

        config.DeduplicateCategories();
        config.NormalizeTrackerRules();
        return true;
    }

    private static bool IsHttpUrl(string value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host);
    }
}
