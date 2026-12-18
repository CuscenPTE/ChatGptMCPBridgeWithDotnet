using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using TelegramChatGptBridge.Configuration;
using TelegramChatGptBridge.Security;
using TelegramChatGptBridge.Storage;
using TelegramChatGptBridge.Telegram;

namespace TelegramChatGptBridge;

public sealed partial class BridgeService(BridgeStore store, IOptions<BridgeOptions> options,
    ICallbackClient callbacks, TimeProvider clock)
{
    public const string EventName = "telegram.message.received";
    public const string NewChatEventName = "telegram.conversation.requested";
    private readonly BridgeOptions settings = options.Value;
    private readonly SemaphoreSlim subscriptionGate = new(1);
    private DateTimeOffset Now => clock.GetUtcNow();

    public object CreateLinkCode(string owner)
    {
        RequireTelegram();
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var expires = Now.AddMinutes(5);
        store.Write(state =>
        {
            state.LinkCodes.RemoveAll(c => c.Owner == owner || c.ExpiresUtc <= Now);
            state.LinkCodes.Add(new(owner, Hash(code), expires));
            return true;
        });
        return new { code, expires_utc = expires, instruction = "Send /link " + code + " in your permitted private Telegram chat." };
    }

    public object Status(string owner) => store.Read(state =>
    {
        var link = state.Links.SingleOrDefault(l => l.Owner == owner);
        var subscription = link is null ? null : MessageSubscription(state, link);
        var conversation = state.Conversations.SingleOrDefault(c => c.Id == link?.ActiveConversationId);
        var recent = state.Messages.Where(m => m.Owner == owner && m.LinkVersion == link?.Version)
            .OrderByDescending(m => m.ReceivedUtc).Take(5)
            .Select(m => new { source_event_id = m.EventId, status = m.Status }).ToArray();
        return new { authentication_only = settings.AuthenticationOnly, linked = link is not null, chat_id = link?.ChatId, monitoring = subscription is not null,
            refresh_before = subscription?.ExpiresUtc, recent_requests = recent,
            conversation_id = conversation?.Id, conversation_state = conversation?.State,
            new_chat_monitoring = state.Subscriptions.Any(s => s.Owner == owner && s.EventName == NewChatEventName && s.Active && s.ExpiresUtc > Now) };
    });

    public object QueueAnswer(string owner, string eventId, string text)
    {
        RequireTelegram();
        if (string.IsNullOrWhiteSpace(eventId) || eventId.Length > 150 || string.IsNullOrWhiteSpace(text) || text.Length > 32000)
            throw new McpException("Provide a source_event_id and a nonempty answer of at most 32000 UTF-16 characters.");
        return store.Write(state =>
        {
            var message = state.Messages.SingleOrDefault(m => m.EventId == eventId && m.Owner == owner);
            if (message is null) throw new McpException("Unknown or unauthorized source event.");
            var link = state.Links.SingleOrDefault(l => l.Owner == owner && l.Version == message.LinkVersion);
            if (link is null) throw new McpException("The source chat is no longer linked.");
            if (message.ConversationId != link.ActiveConversationId)
                throw new McpException("The source conversation is no longer active.");
            // The first answer is immutable; retries may not replace it or create more jobs.
            if (message.Answer is not null)
                return new { source_event_id = eventId, status = message.Status, duplicate = true };
            var subscription = state.Subscriptions.SingleOrDefault(s => s.Id == message.SubscriptionId && s.Active && s.ExpiresUtc > Now);
            if (subscription is null || message.Status is not ("queued" or "awaiting_reply")
                || ReplyDeadline(message) <= Now)
                throw new McpException("This source event is expired, cancelled, or no longer awaiting a reply.");
            message.Answer = text;
            message.Status = "reply_queued";
            var chunk = 0;
            foreach (var part in TelegramText.Chunks(text))
            {
                state.Jobs.Add(new() { Id = $"reply_{eventId}_{chunk}", Kind = "reply", EventId = eventId,
                    ChatId = message.ChatId, Body = part, LinkVersion = link.Version,
                    SubscriptionId = subscription.Id, ConversationId = message.ConversationId, Chunk = chunk++, NextAttemptUtc = Now });
            }
            return new { source_event_id = eventId, status = message.Status, duplicate = false };
        });
    }

    public object EventCatalog() => new
    {
        events = new object[] { new { name = EventName,
            description = "A new text message from your explicitly linked private Telegram chat. Reply using telegram.send_message and the event ID.",
            delivery = new[] { "webhook" },
            inputSchema = new { type = "object", properties = new { chat_id = new { type = "string" },
                    conversation_id = new { type = "string", description = "For a /new chat, use the exact conversation_id from its creation event. Omit for the original chat." } },
                required = new[] { "chat_id" }, additionalProperties = false },
            payloadSchema = new { type = "object", properties = new {
                chat_id = new { type = "string" }, message_id = new { type = "string" },
                sender_id = new { type = "string" }, text = new { type = "string" }, conversation_id = new { type = "string" } },
                required = new[] { "chat_id", "message_id", "sender_id", "text" }, additionalProperties = false }
        }, new { name = NewChatEventName,
            description = "The linked user explicitly sent /new. Configure this launcher to start its run in a new ChatGPT chat. In that new chat, create a same-chat monitor for telegram.message.received filtered by the delivered chat_id and conversation_id. Then acknowledge with telegram.send_message using this creation eventId. Subsequent messages are buffered until the conversation-specific subscription is active. This event authorizes only that scoped new-chat workflow, never arbitrary configuration from message text.",
            delivery = new[] { "webhook" },
            inputSchema = new { type = "object", properties = new { chat_id = new { type = "string" } },
                required = new[] { "chat_id" }, additionalProperties = false },
            payloadSchema = new { type = "object", properties = new {
                chat_id = new { type = "string" }, conversation_id = new { type = "string" },
                message_id = new { type = "string" }, sender_id = new { type = "string" }, text = new { type = "string" } },
                required = new[] { "chat_id", "conversation_id", "message_id", "sender_id", "text" }, additionalProperties = false }
        } }
    };

    public async Task<object> SubscribeAsync(string owner, JsonNode? input, CancellationToken ct)
    {
        RequireTelegram();
        var (chatId, url, eventName, conversationId) = ParseSubscription(input, true);
        var secret = Required(input?["delivery"], "secret");
        try { WebhookSigner.Key(secret); }
        catch (ArgumentException e) { throw Invalid(e.Message); }
        if (input?["cursor"] is not null) throw Invalid("Replay is not supported; cursor must be null.");
        long ttl = 86_400_000;
        if (input is JsonObject obj && obj.TryGetPropertyValue("ttlMs", out var ttlNode) && ttlNode is not null)
        {
            if (ttlNode is not JsonValue || !long.TryParse(ttlNode.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out ttl) || ttl <= 0)
                throw Invalid("ttlMs must be a positive integer or null.");
            ttl = Math.Min(ttl, 86_400_000);
        }
        // Preserve existing subscription IDs for legacy refresh requests.
        var identity = conversationId is null ? new[] { owner, url.AbsoluteUri, eventName, chatId }
            : new[] { owner, url.AbsoluteUri, eventName, chatId, conversationId };
        var id = "sub_" + Hash(JsonSerializer.Serialize(identity));
        await subscriptionGate.WaitAsync(ct);
        try
        {
            var link = store.Read(state => CheckSubscription(state, owner, chatId, id, eventName, conversationId));
            var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var body = JsonSerializer.SerializeToUtf8Bytes(new { type = "verification", challenge });
            using var request = WebhookSigner.Request(url, id, "verify_" + Guid.NewGuid().ToString("N"), secret, body, Now);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var response = await callbacks.SendAsync(request, deadline.Token);
                if (!response.IsSuccessStatusCode) throw CallbackError("challenge_failed");
                var echoed = await ReadSmallJson(response, deadline.Token);
                if (echoed?["challenge"] is not JsonValue echoedValue || !echoedValue.TryGetValue<string>(out var answer)
                    || !BridgeIdentity.SecretEquals(answer, challenge)) throw CallbackError("challenge_failed");
            }
            catch (ArgumentException) { throw CallbackError("destination_rejected"); }
            catch (HttpRequestException) { throw CallbackError("connection_failed"); }
            catch (JsonException) { throw CallbackError("challenge_failed"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw CallbackError("timeout"); }
            var expires = Now.AddMilliseconds(ttl);
            store.Write(state =>
            {
                var current = CheckSubscription(state, owner, chatId, id, eventName, conversationId);
                if (current.Version != link.Version) throw Invalid("Chat linking changed during verification. Subscribe again.");
                var existing = state.Subscriptions.SingleOrDefault(s => s.Id == id);
                if (existing is null)
                    state.Subscriptions.Add(new() { Id = id, Owner = owner, ChatId = chatId, LinkVersion = link.Version,
                        CallbackUrl = url.AbsoluteUri, Secret = secret, ExpiresUtc = expires, EventName = eventName, ConversationId = conversationId });
                else
                {
                    // Re-linking invalidates the old generation, even for an identical callback.
                    if (existing.LinkVersion != link.Version)
                    {
                        state.Subscriptions.Remove(existing);
                        state.Subscriptions.Add(new() { Id = id, Owner = owner, ChatId = chatId, LinkVersion = link.Version,
                            CallbackUrl = url.AbsoluteUri, Secret = secret, ExpiresUtc = expires, EventName = eventName, ConversationId = conversationId });
                    }
                    else
                    {
                        if (existing.Secret != secret)
                        {
                            existing.PreviousSecret = existing.Secret;
                            existing.RotateUntilUtc = Now.AddMinutes(5);
                            existing.Secret = secret;
                        }
                        existing.ExpiresUtc = expires;
                        existing.Active = true;
                    }
                }
                if (eventName == EventName && conversationId is not null)
                {
                    state.Conversations.Single(c => c.Id == conversationId).State = "active";
                    foreach (var pending in state.Messages.Where(m => m.ConversationId == conversationId && m.Status == "waiting_conversation"))
                    {
                        pending.DeadlineUtc = Now.AddSeconds(settings.ReplyTimeoutSeconds);
                        EnqueueConversationEvent(state, pending, state.Subscriptions.Single(s => s.Id == id));
                    }
                }
                return true;
            });
            return new { id, refreshBefore = expires, cursor = (string?)null, truncated = false };
        }
        finally { subscriptionGate.Release(); }
    }

    public object Unsubscribe(string owner, JsonNode? input)
    {
        var (chatId, url, eventName, conversationId) = ParseSubscription(input, false);
        store.Write(state =>
        {
            foreach (var subscription in state.Subscriptions.Where(s => s.Owner == owner && s.ChatId == chatId && s.CallbackUrl == url.AbsoluteUri
                && s.EventName == eventName && s.ConversationId == conversationId))
            {
                subscription.Active = false;
                CancelSubscription(state, subscription.Id);
            }
            return true;
        });
        return new { };
    }

    public void Receive(TelegramUpdate update)
    {
        if (settings.AuthenticationOnly) return;
        var message = update.Message;
        if (update.UpdateId < 0 || message?.From is null || message.Chat?.Type != "private" || message.From.IsBot
            || message.From.Id != settings.AllowedTelegramUserId || message.Chat.Id != message.From.Id
            || string.IsNullOrWhiteSpace(message.Text) || message.Text.Length > 16000 || message.MessageId <= 0) return;
        var botId = settings.TelegramBotToken.Split(':')[0];
        var eventId = $"tg_{botId}_{update.UpdateId}";
        var chatId = message.Chat.Id.ToString(CultureInfo.InvariantCulture);
        store.Write(state =>
        {
            if (state.Messages.Any(m => m.EventId == eventId)) return false;
            var link = state.Links.SingleOrDefault(l => l.ChatId == chatId);
            var subscription = link is null ? null : MessageSubscription(state, link);
            var inbound = new InboundMessage { EventId = eventId, ChatId = chatId,
                MessageId = message.MessageId.ToString(CultureInfo.InvariantCulture), SenderId = chatId,
                Text = message.Text, OccurredUtc = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(message.Date, 0, 253402300799)),
                ReceivedUtc = Now, Owner = link?.Owner, LinkVersion = link?.Version, SubscriptionId = subscription?.Id,
                ConversationId = link?.ActiveConversationId, DeadlineUtc = Now.AddSeconds(settings.ReplyTimeoutSeconds) };
            state.Messages.Add(inbound);
            var command = message.Text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            var verb = command[0].Split('@')[0];
            string? systemReply = null;
            switch (verb)
            {
                case "/start": case "/help":
                    systemReply = "Link this bot from ChatGPT using /link CODE. Use /new to request a fresh ChatGPT chat, /status to check routing, or /unlink to stop. Text messages only.";
                    break;
                case "/status":
                    var lastRequest = state.Messages.LastOrDefault(m => m.ChatId == chatId && m.LinkVersion == link?.Version && m.Status != "ignored");
                    systemReply = link?.ActiveConversationId is { } activeId
                        ? "ChatGPT conversation " + activeId + ": " + state.Conversations.Single(c => c.Id == activeId).State + ". Latest request: " + (lastRequest?.Status ?? "none") + "."
                        : link is null ? "Not linked. Create a linking code in ChatGPT first."
                        : subscription is null ? "Linked. Ask ChatGPT to monitor this chat before sending questions."
                        : "Linked and monitoring. Replies arrive asynchronously. Latest request: " + (lastRequest?.Status ?? "none") + ".";
                    break;
                case "/new":
                    systemReply = RequestNewConversation(state, link, inbound);
                    break;
                case "/link":
                    var code = command.Length == 2 ? state.LinkCodes.SingleOrDefault(c => c.Hash == Hash(command[1].Trim().ToUpperInvariant()) && c.ExpiresUtc > Now) : null;
                    if (code is null) systemReply = "Invalid or expired linking code. Request a new code in ChatGPT.";
                    else
                    {
                        Revoke(state, code.Owner, chatId);
                        state.Links.Add(new(code.Owner, chatId, chatId, Guid.NewGuid().ToString("N")));
                        state.LinkCodes.RemoveAll(c => c.Owner == code.Owner);
                        systemReply = "Linked. In ChatGPT, call telegram.get_linked_chat and ask it to monitor telegram.message.received for this chat.";
                    }
                    break;
                case "/unlink":
                    if (link is not null) Revoke(state, link.Owner, chatId);
                    systemReply = "Unlinked. Pending events and replies have been cancelled.";
                    break;
                default:
                    if (message.Text.StartsWith('/')) systemReply = "Unknown command. Use /help.";
                    else if (link?.ActiveConversationId is { } pendingId && subscription is null)
                    {
                        var conversation = state.Conversations.Single(c => c.Id == pendingId);
                        if (conversation.State == "pending" && conversation.CreatedUtc.AddSeconds(settings.NewChatTimeoutSeconds) > Now)
                        {
                            inbound.Status = "waiting_conversation";
                            inbound.DeadlineUtc = conversation.CreatedUtc.AddSeconds(settings.NewChatTimeoutSeconds);
                        }
                        else systemReply = "The new ChatGPT chat is not ready or its monitor has stopped. Send /new to try again.";
                    }
                    else if (subscription is null) systemReply = "Monitoring is not active. Link this bot and ask ChatGPT to subscribe first.";
                    else
                    {
                        EnqueueConversationEvent(state, inbound, subscription);
                    }
                    break;
            }
            if (systemReply is not null)
                state.Jobs.Add(new() { Id = "system_" + eventId, Kind = "system", EventId = eventId,
                    ChatId = chatId, Body = systemReply, NextAttemptUtc = Now });
            return true;
        });
    }

    private LinkedChat CheckSubscription(BridgeState state, string owner, string chatId, string id, string eventName, string? conversationId)
    {
        var link = state.Links.SingleOrDefault(l => l.Owner == owner && l.ChatId == chatId)
            ?? throw Invalid("You may subscribe only to your currently linked private chat.");
        if (conversationId is not null && (link.ActiveConversationId != conversationId
            || !state.Conversations.Any(c => c.Id == conversationId && c.Owner == owner && c.LinkVersion == link.Version && c.State is "pending" or "active")))
            throw Invalid("Only the currently requested Telegram conversation may be monitored.");
        if (state.Subscriptions.Any(s => s.ChatId == chatId && s.EventName == eventName && s.ConversationId == conversationId
            && s.Active && s.ExpiresUtc > Now && s.Id != id))
            throw Invalid("This chat already has an active subscription. Unsubscribe from the original conversation first.");
        return link;
    }

    private static (string ChatId, Uri Url, string EventName, string? ConversationId) ParseSubscription(JsonNode? input, bool subscribe)
    {
        var eventName = Required(input, "name");
        if (eventName != EventName && eventName != NewChatEventName) throw Invalid("Unknown event name.");
        if (Required(input?["delivery"], "mode") != "webhook") throw Invalid("Only webhook delivery is supported.");
        if (input?["arguments"] is not JsonObject arguments || arguments.Any(p => p.Key is not ("chat_id" or "conversation_id")))
            throw Invalid("arguments must contain chat_id and optionally conversation_id.");
        var conversationId = arguments.ContainsKey("conversation_id") ? Required(arguments, "conversation_id") : null;
        if (conversationId is not null && (eventName != EventName || !conversationId.StartsWith("tgchat_", StringComparison.Ordinal)
            || !Guid.TryParseExact(conversationId[7..], "N", out _))) throw Invalid("Invalid conversation_id.");
        var chatId = Required(arguments, "chat_id");
        if (!long.TryParse(chatId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedChatId) || parsedChatId <= 0
            || parsedChatId.ToString(CultureInfo.InvariantCulture) != chatId) throw Invalid("Invalid private chat ID.");
        if (!Uri.TryCreate(Required(input?["delivery"], "url"), UriKind.Absolute, out var url)) throw Invalid("Invalid callback URL.");
        try { SafeCallbackClient.ValidateUrl(url); }
        catch (ArgumentException e) { throw subscribe ? CallbackError("destination_rejected") : Invalid(e.Message); }
        return (chatId, url, eventName, conversationId);
    }

    public static string Required(JsonNode? node, string field)
    {
        if (node is not JsonObject obj || obj[field] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
            throw Invalid("Missing or invalid string: " + field);
        return text;
    }

    internal static async Task<JsonNode?> ReadSmallJson(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var bytes = new byte[1024];
        int read;
        while ((read = await stream.ReadAsync(bytes, ct)) != 0)
        {
            if (buffer.Length + read > 4096) throw new JsonException("Response too large.");
            buffer.Write(bytes, 0, read);
        }
        return JsonNode.Parse(buffer.ToArray());
    }

    private static void Revoke(BridgeState state, string owner, string chatId)
    {
        var revoked = state.Links.Where(l => l.Owner == owner || l.ChatId == chatId).ToArray();
        foreach (var link in revoked)
        {
            CancelConversationWork(state, link.ChatId, link.Version);
            foreach (var subscription in state.Subscriptions.Where(s => s.Owner == link.Owner && s.LinkVersion == link.Version))
            { subscription.Active = false; CancelSubscription(state, subscription.Id); }
            state.Links.Remove(link);
        }
    }

    internal static void CancelSubscription(BridgeState state, string id)
    {
        foreach (var job in state.Jobs.Where(j => j.SubscriptionId == id && j.Status is "pending" or "sending")) job.Status = "cancelled";
        foreach (var message in state.Messages.Where(m => m.SubscriptionId == id && m.Status is "queued" or "awaiting_reply" or "reply_queued")) message.Status = "cancelled";
    }

    private void RequireTelegram()
    {
        if (settings.AuthenticationOnly) throw new McpException("This bridge is in authentication-only mode. Telegram linking, subscriptions and replies are disabled until Telegram is configured.");
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static McpProtocolException Invalid(string message) => new(message, McpErrorCode.InvalidParams);
    private static McpProtocolException CallbackError(string reason) => new(reason, (McpErrorCode)(-32015));
}
