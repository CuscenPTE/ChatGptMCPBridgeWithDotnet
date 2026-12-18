using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge.Configuration;
using TelegramChatGptBridge.Security;
using TelegramChatGptBridge.Storage;
using TelegramChatGptBridge.Telegram;
using TelegramChatGptBridge.Workers;

namespace TelegramChatGptBridge.Tests;

public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 3, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class FakeCallbacks : ICallbackClient
{
    public string Secret { get; } = "whsec_" + Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
    public List<JsonNode> Events { get; } = [];
    public HttpStatusCode EventStatus { get; set; } = HttpStatusCode.Accepted;
    public bool FailChallenge { get; set; }

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        var id = request.Headers.GetValues("webhook-id").Single();
        var timestamp = request.Headers.GetValues("webhook-timestamp").Single();
        var key = Convert.FromBase64String(Secret[6..]);
        var signed = Encoding.UTF8.GetBytes(id + "." + timestamp + ".").Concat(body).ToArray();
        var expected = "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed));
        Assert.Contains(expected, request.Headers.GetValues("webhook-signature").Single());
        Assert.NotEmpty(request.Headers.GetValues("X-MCP-Subscription-Id").Single());
        var node = JsonNode.Parse(body)!;
        if (node["type"]?.GetValue<string>() == "verification")
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
                challenge = FailChallenge ? "wrong" : node["challenge"]!.GetValue<string>() })) };
        Events.Add(node);
        return new(EventStatus);
    }
}

public sealed class FakeTelegram : ITelegramClient
{
    public List<(string ChatId, string Text, string? ReplyTo)> Sent { get; } = [];
    public string NextStatus { get; set; } = "sent";
    public Task<TelegramSendResult> SendAsync(string chatId, string text, string? replyToMessageId, CancellationToken ct)
    {
        Sent.Add((chatId, text, replyToMessageId));
        return Task.FromResult(new TelegramSendResult(NextStatus, "100", NextStatus == "retry" ? 60 : 0));
    }
}

public sealed class BridgeFixture : IDisposable
{
    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "telegram-bridge-tests", Guid.NewGuid().ToString("N"));
    public TestClock Clock { get; } = new();
    public FakeCallbacks Callbacks { get; } = new();
    public FakeTelegram Telegram { get; } = new();
    public BridgeOptions Settings { get; }
    public BridgeStore Store { get; }
    public BridgeService Bridge { get; }
    public DeliveryProcessor Processor { get; }
    public const string Owner = "test-owner";

    public BridgeFixture()
    {
        Settings = new() { DataDirectory = DirectoryPath, AllowedTelegramUserId = 42,
            TelegramBotToken = "123:fake-bot-token", TelegramWebhookSecret = new('s', 40) };
        var protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(DirectoryPath, "keys")));
        Store = new(Options.Create(Settings), protection);
        Bridge = new(Store, Options.Create(Settings), Callbacks, Clock);
        Processor = new(Store, Callbacks, Telegram, Options.Create(Settings), Clock, NullLogger<DeliveryProcessor>.Instance);
    }

    public TelegramUpdate Update(long id, string text, long user = 42) => new(id,
        new(id, Clock.Now.ToUnixTimeSeconds(), text, new(user, false), new(user, "private")));

    public void Link()
    {
        var code = JsonSerializer.SerializeToNode(Bridge.CreateLinkCode(Owner))!["code"]!.GetValue<string>();
        Bridge.Receive(Update(1, "/link " + code));
        // Command acknowledgements are tested separately; keep event delivery assertions focused.
        Store.Write(state => { state.Jobs.Clear(); return true; });
    }

    public JsonNode Subscription(string url = "https://callback.example.com/events") => JsonSerializer.SerializeToNode(new {
        name = BridgeService.EventName, arguments = new { chat_id = "42" },
        delivery = new { mode = "webhook", url, secret = Callbacks.Secret }, cursor = (string?)null })!;

    public async Task Subscribe() => await Bridge.SubscribeAsync(Owner, Subscription(), CancellationToken.None);
    public string EventId(long id = 2) => "tg_123_" + id;

    public void Dispose()
    {
        Store.Dispose();
        Directory.Delete(DirectoryPath, recursive: true);
    }
}
