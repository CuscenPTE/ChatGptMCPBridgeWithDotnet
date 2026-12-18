using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge.Configuration;

namespace TelegramChatGptBridge.Telegram;

public interface ITelegramClient
{
    Task<TelegramSendResult> SendAsync(string chatId, string text, string? replyToMessageId, CancellationToken ct);
}
public sealed record TelegramSendResult(string Status, string? MessageId = null, int RetryAfterSeconds = 0);

public sealed class TelegramClient : ITelegramClient, IDisposable
{
    private readonly IOptions<BridgeOptions> options;
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    // Deliberately not using IHttpClientFactory: its default request logs include the token in Telegram URLs.
    private readonly HttpClient client;

    public TelegramClient(IOptions<BridgeOptions> options)
        : this(options, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    internal TelegramClient(IOptions<BridgeOptions> options, HttpMessageHandler handler)
    {
        this.options = options;
        client = new HttpClient(handler)
            { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 16384 };
    }

    public async Task<TelegramSendResult> SendAsync(string chatId, string text, string? replyToMessageId, CancellationToken ct)
    {
        if (options.Value.AuthenticationOnly || string.IsNullOrEmpty(options.Value.TelegramBotToken)) return new("failed");
        try
        {
            using var response = await client.PostAsJsonAsync(
                "https://api.telegram.org/bot" + options.Value.TelegramBotToken + "/sendMessage",
                new { chat_id = chatId, text,
                    link_preview_options = new { is_disabled = true },
                    reply_parameters = replyToMessageId is null ? null : new {
                        message_id = long.Parse(replyToMessageId, CultureInfo.InvariantCulture), allow_sending_without_reply = true } }, RequestJson, ct);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = document.RootElement;
            if (response.IsSuccessStatusCode && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                return new("sent", root.GetProperty("result").GetProperty("message_id").GetInt64().ToString(CultureInfo.InvariantCulture));
            if ((int)response.StatusCode == 429)
            {
                var retry = root.TryGetProperty("parameters", out var parameters) && parameters.TryGetProperty("retry_after", out var seconds)
                    ? Math.Clamp(seconds.GetInt32(), 1, 86400) : 30;
                return new("retry", RetryAfterSeconds: retry);
            }
            // A server error or a lost response may occur after Telegram has accepted the send.
            return new((int)response.StatusCode >= 500 ? "ambiguous" : "failed");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { return new("ambiguous"); }
    }

    public void Dispose() => client.Dispose();
}
