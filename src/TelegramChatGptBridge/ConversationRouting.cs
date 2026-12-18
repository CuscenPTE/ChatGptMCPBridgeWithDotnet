using System.Text.Json;
using TelegramChatGptBridge.Storage;

namespace TelegramChatGptBridge;

public sealed partial class BridgeService
{
    private EventSubscription? MessageSubscription(BridgeState state, LinkedChat link) =>
        state.Subscriptions.SingleOrDefault(s => s.Owner == link.Owner && s.ChatId == link.ChatId
            && s.LinkVersion == link.Version && s.EventName == EventName && s.ConversationId == link.ActiveConversationId
            && s.Active && s.ExpiresUtc > Now);

    internal DateTimeOffset ReplyDeadline(InboundMessage message) => message.DeadlineUtc
        ?? message.ReceivedUtc.AddSeconds(settings.ReplyTimeoutSeconds);

    private string RequestNewConversation(BridgeState state, LinkedChat? link, InboundMessage request)
    {
        if (link is null) return "Link this private Telegram chat from ChatGPT first using /link CODE.";
        var launcher = state.Subscriptions.SingleOrDefault(s => s.Owner == link.Owner && s.ChatId == link.ChatId
            && s.LinkVersion == link.Version && s.EventName == NewChatEventName && s.Active && s.ExpiresUtc > Now);
        if (launcher is null)
            return "The /new launcher is not configured. In ChatGPT, set up telegram.conversation.requested to start each run in a new chat first.";

        CancelConversationWork(state, link.ChatId, link.Version);
        var conversationId = "tgchat_" + Guid.NewGuid().ToString("N");
        link.ActiveConversationId = conversationId;
        state.Conversations.Add(new()
        {
            Id = conversationId, Owner = link.Owner, ChatId = link.ChatId, LinkVersion = link.Version,
            RequestEventId = request.EventId, CreatedUtc = Now
        });
        request.ConversationId = conversationId;
        request.EventName = NewChatEventName;
        request.DeadlineUtc = Now.AddSeconds(settings.NewChatTimeoutSeconds);
        EnqueueConversationEvent(state, request, launcher);
        return "Requested a new ChatGPT chat. Follow-up messages will wait here until its monitor is ready.";
    }

    private void EnqueueConversationEvent(BridgeState state, InboundMessage message, EventSubscription subscription)
    {
        message.SubscriptionId = subscription.Id;
        message.Status = "queued";
        var data = new Dictionary<string, string>
        {
            ["chat_id"] = message.ChatId, ["message_id"] = message.MessageId,
            ["sender_id"] = message.SenderId, ["text"] = message.Text
        };
        if (message.ConversationId is not null) data["conversation_id"] = message.ConversationId;
        var body = JsonSerializer.Serialize(new
        {
            eventId = message.EventId, name = message.EventName, timestamp = message.OccurredUtc,
            data, cursor = (string?)null
        });
        state.Jobs.Add(new()
        {
            Id = "event_" + message.EventId, Kind = "event", EventId = message.EventId, ChatId = message.ChatId,
            Body = body, SubscriptionId = subscription.Id, LinkVersion = message.LinkVersion,
            ConversationId = message.ConversationId, NextAttemptUtc = Now
        });
    }

    private static void CancelConversationWork(BridgeState state, string chatId, string linkVersion)
    {
        foreach (var message in state.Messages.Where(m => m.ChatId == chatId && m.LinkVersion == linkVersion
                     && m.Status is "queued" or "awaiting_reply" or "reply_queued" or "waiting_conversation"))
            message.Status = "cancelled";
        foreach (var job in state.Jobs.Where(j => j.ChatId == chatId && j.LinkVersion == linkVersion
                     && j.Kind != "system" && j.Status is "pending" or "sending"))
            job.Status = "cancelled";
        foreach (var conversation in state.Conversations.Where(c => c.ChatId == chatId && c.LinkVersion == linkVersion))
            conversation.State = "closed";
        foreach (var subscription in state.Subscriptions.Where(s => s.ChatId == chatId && s.LinkVersion == linkVersion
                     && s.ConversationId is not null))
            subscription.Active = false;
    }
}
