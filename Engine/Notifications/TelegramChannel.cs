using System.Net;
using System.Net.Http.Json;
using Jellyfin.Plugin.Torr2Jelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Torr2Jelly.Engine.Notifications;

/// <summary>
/// A Telegram bot (Bot API <c>sendMessage</c>), plain text. The token is part of the request URL, so neither the URL
/// nor an exception message is ever logged: only status codes and exception types.
/// </summary>
public sealed class TelegramChannel : INotificationChannel
{
    public const string HttpClientName = "Torr2JellyTelegram";

    private readonly IHttpClientFactory _factory;
    private readonly ILogger<TelegramChannel> _logger;

    public TelegramChannel(IHttpClientFactory factory, ILogger<TelegramChannel> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    /// <summary>The Bot API address (tests point it elsewhere).</summary>
    internal string ApiBase { get; set; } = "https://api.telegram.org";

    public string Name => "Telegram";

    public bool IsConfigured(PluginConfiguration config) =>
        config.TelegramEnabled && !string.IsNullOrWhiteSpace(config.TelegramBotToken) && !string.IsNullOrWhiteSpace(config.TelegramChatId);

    public async Task<string?> SendAsync(Notification notification, PluginConfiguration config, CancellationToken ct)
    {
        if (!IsConfigured(config))
        {
            return "not_configured";
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var client = _factory.CreateClient(HttpClientName);
            var url = $"{ApiBase}/bot{config.TelegramBotToken.Trim()}/sendMessage";
            var chat = config.TelegramChatId.Trim();
            object chatId = long.TryParse(chat, out var numeric) ? numeric : chat;
            using var response = await client.PostAsJsonAsync(url, new { chat_id = chatId, text = notification.Text, disable_web_page_preview = true }, timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            return response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.NotFound => "unauthorized",
                HttpStatusCode.BadRequest or HttpStatusCode.Forbidden => "chat_not_found",
                HttpStatusCode.TooManyRequests => "rate_limited",
                _ => "http_" + ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Telegram request failed ({Type})", ex.GetType().Name);
            return ex is OperationCanceledException ? "timeout" : "failed";
        }
    }
}
