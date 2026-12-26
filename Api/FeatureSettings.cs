using System;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

namespace Jellyfin.Plugin.Torr2Jelly.Api;

/// <summary>
/// Validation of the settings of the quality profile, the preferred audio language, the next-episode prewarm and the
/// notifications (see <see cref="SettingsMerger"/>): unknown words fall back to the default, numbers are clamped.
/// </summary>
internal static class FeatureSettings
{
    private static readonly int[] Resolutions = { 0, 480, 576, 720, 1080, 1440, 2160 };
    private static readonly Regex BotToken = new(@"^\d{3,}:[A-Za-z0-9_-]{20,}$", RegexOptions.CultureInvariant);
    private static readonly Regex ChatId = new(@"^(?:-?\d{1,20}|@[A-Za-z0-9_]{4,64})$", RegexOptions.CultureInvariant);

    public static bool Normalize(PluginConfiguration current, PluginConfiguration config, out string? error)
    {
        error = null;
        var defaults = new PluginConfiguration();

        config.QualityUkrainianAudio = OneOf(config.QualityUkrainianAudio, defaults.QualityUkrainianAudio, "required", "preferred", "any");

        // An unknown language means none: the language is then not weighed at all.
        config.PreferredAudioLanguage = Search.AudioLanguages.Normalize(config.PreferredAudioLanguage);
        config.PreferredAudioMode = OneOf(config.PreferredAudioMode, defaults.PreferredAudioMode, "preferred", "required");
        config.QualityHdrPreference = OneOf(config.QualityHdrPreference, defaults.QualityHdrPreference, "prefer", "avoid", "any");

        // An odd number means "up to this": the nearest known step that does not exceed it.
        config.QualityMaxResolution = config.QualityMaxResolution <= 0 ? 0 : Resolutions.Where(r => r > 0 && r <= config.QualityMaxResolution).DefaultIfEmpty(480).Max();

        const int TenTerabytes = 10 * 1024 * 1024;
        config.QualityMinMovieSizeMb = Math.Clamp(config.QualityMinMovieSizeMb, 0, TenTerabytes);
        config.QualityMaxMovieSizeMb = Math.Clamp(config.QualityMaxMovieSizeMb, 0, TenTerabytes);
        config.QualityMaxEpisodeSizeMb = Math.Clamp(config.QualityMaxEpisodeSizeMb, 0, TenTerabytes);
        if (config.QualityMaxMovieSizeMb > 0 && config.QualityMinMovieSizeMb > config.QualityMaxMovieSizeMb)
        {
            error = $"{nameof(PluginConfiguration.QualityMinMovieSizeMb)} must not be larger than {nameof(PluginConfiguration.QualityMaxMovieSizeMb)}.";
            return false;
        }

        config.UkrUpgradeMaxPerRun = Math.Clamp(config.UkrUpgradeMaxPerRun, 1, 50);
        config.AudioUpgradeMaxPerRun = Math.Clamp(config.AudioUpgradeMaxPerRun, 1, 50);
        config.StaleCheckIntervalHours = Math.Clamp(config.StaleCheckIntervalHours, 6, 24 * 30);
        config.StaleSearchesPerRun = Math.Clamp(config.StaleSearchesPerRun, 1, 200);
        config.StaleReplacementsPerRun = Math.Clamp(config.StaleReplacementsPerRun, 0, 20);
        config.PrewarmMegabytes = Math.Clamp(config.PrewarmMegabytes, 8, 1024);
        config.PrewarmAfterSeconds = Math.Clamp(config.PrewarmAfterSeconds, 0, 3600);
        config.NotifyLowDiskSpaceGb = Math.Clamp(config.NotifyLowDiskSpaceGb, 0, 1_000_000);

        // Only a changed value is checked: a stored one must not block saving something else.
        if (config.TelegramBotToken.Length > 0 &&
            !string.Equals(config.TelegramBotToken, current.TelegramBotToken?.Trim(), StringComparison.Ordinal) &&
            !BotToken.IsMatch(config.TelegramBotToken))
        {
            error = "The Telegram bot token must look like 123456789:AAE... (as @BotFather gives it).";
            return false;
        }

        if (config.TelegramChatId.Length > 0 &&
            !string.Equals(config.TelegramChatId, current.TelegramChatId?.Trim(), StringComparison.Ordinal) &&
            !ChatId.IsMatch(config.TelegramChatId))
        {
            error = "The Telegram chat id must be a number (e.g. 123456789 or -1001234567890) or a @channel name.";
            return false;
        }

        return true;
    }

    private static string OneOf(string? value, string fallback, params string[] allowed)
    {
        var word = (value ?? string.Empty).Trim().ToLowerInvariant();
        return allowed.Contains(word, StringComparer.Ordinal) ? word : fallback;
    }
}
