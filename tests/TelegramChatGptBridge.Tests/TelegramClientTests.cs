using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge.Configuration;
using TelegramChatGptBridge.Telegram;

namespace TelegramChatGptBridge.Tests;

public sealed class TelegramClientTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("42")]
    public async Task Send_uses_valid_optional_reply_parameters(string? replyTo)
    {
        var handler = new TelegramContractHandler();
        using var client = new TelegramClient(Options.Create(new BridgeOptions
            { TelegramBotToken = "123456:test-token" }), handler);

        var result = await client.SendAsync("12345", "Delivery test", replyTo, CancellationToken.None);

        Assert.Equal("sent", result.Status);
        Assert.Equal("99", result.MessageId);
        Assert.Equal("12345", handler.Request.GetProperty("chat_id").GetString());
        Assert.Equal("Delivery test", handler.Request.GetProperty("text").GetString());
        Assert.True(handler.Request.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
        if (replyTo is null)
            Assert.False(handler.Request.TryGetProperty("reply_parameters", out _));
        else
        {
            var reply = handler.Request.GetProperty("reply_parameters");
            Assert.Equal(42, reply.GetProperty("message_id").GetInt64());
            Assert.True(reply.GetProperty("allow_sending_without_reply").GetBoolean());
        }
    }

    private sealed class TelegramContractHandler : HttpMessageHandler
    {
        public JsonElement Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/sendMessage", request.RequestUri!.AbsolutePath);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Request = document.RootElement.Clone();
            // Telegram rejects an explicit JSON null for this optional object.
            var invalidReply = Request.TryGetProperty("reply_parameters", out var reply)
                && reply.ValueKind != JsonValueKind.Object;
            return new HttpResponseMessage(invalidReply ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            {
                Content = new StringContent(invalidReply
                    ? "{\"ok\":false,\"error_code\":400,\"description\":\"Bad Request: object expected as reply parameters\"}"
                    : "{\"ok\":true,\"result\":{\"message_id\":99}}", Encoding.UTF8, "application/json")
            };
        }
    }
}
