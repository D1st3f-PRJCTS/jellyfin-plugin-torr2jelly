using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Configuration;

/// <summary>The Telegram bot token and chat id are write-only settings, like the indexer and TMDb keys.</summary>
public static class Phase3SecretTests
{
    public static void Run(Action<bool, string> check)
    {
        var stored = new PluginConfiguration { TelegramBotToken = "123456789:AAEabcdefghijklmnopqrstuvwxyz012345", TelegramChatId = "-1001234567890" };
        var view = SettingsMerger.ToPublicView(stored);
        check((string?)view["TelegramBotToken"] == "" && (string?)view["TelegramChatId"] == "", "telegram: GET Settings blanks the bot token and the chat id");
        check((bool)view["HasTelegramBotToken"]! && (bool)view["HasTelegramChatId"]!, "telegram: Has* flags tell that both are stored");
        check(!view.ToJsonString().Contains("AAEabcdef", StringComparison.Ordinal) && !view.ToJsonString().Contains("1001234567890", StringComparison.Ordinal), "telegram: neither secret appears anywhere in GET Settings");

        bool Merge(string json, out PluginConfiguration merged)
        {
            using var doc = JsonDocument.Parse(json);
            return SettingsMerger.TryMerge(stored, doc.RootElement, out merged, out _);
        }

        check(Merge("{\"TelegramBotToken\":\"\",\"TelegramChatId\":\"\",\"NotifyFailures\":false}", out var kept) &&
              kept.TelegramBotToken == stored.TelegramBotToken && kept.TelegramChatId == stored.TelegramChatId && !kept.NotifyFailures,
              "telegram: saving the page with blank secrets keeps the stored ones");
        check(Merge("{\"ClearTelegramBotToken\":true}", out var cleared) && cleared.TelegramBotToken == "" && cleared.TelegramChatId == stored.TelegramChatId,
              "telegram: ClearTelegramBotToken removes only the token");
        check(Merge("{\"TelegramChatId\":\"@my_channel\"}", out var changed) && changed.TelegramChatId == "@my_channel" && changed.TelegramBotToken == stored.TelegramBotToken,
              "telegram: a new chat id replaces the stored one");
    }
}
