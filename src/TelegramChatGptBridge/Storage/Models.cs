namespace TelegramChatGptBridge.Storage;

public sealed class BridgeState
{
    public int Version { get; set; } = 2;
    public List<LinkCode> LinkCodes { get; set; } = [];
    public List<LinkedChat> Links { get; set; } = [];
    public List<EventSubscription> Subscriptions { get; set; } = [];
    public List<InboundMessage> Messages { get; set; } = [];
    public List<DeliveryJob> Jobs { get; set; } = [];
    public List<TelegramConversation> Conversations { get; set; } = [];
}

public sealed record LinkCode(string Owner, string Hash, DateTimeOffset ExpiresUtc);
public sealed record LinkedChat(string Owner, string ChatId, string SenderId, string Version)
{
    public string? ActiveConversationId { get; set; }
}
public sealed class TelegramConversation
{
    public required string Id { get; init; }
    public required string Owner { get; init; }
    public required string ChatId { get; init; }
    public required string LinkVersion { get; init; }
    public required string RequestEventId { get; init; }
    public required DateTimeOffset CreatedUtc { get; init; }
    public string State { get; set; } = "pending";
}
public sealed class EventSubscription
{
    public required string Id { get; init; }
    public required string Owner { get; init; }
    public required string ChatId { get; init; }
    public required string LinkVersion { get; init; }
    public required string CallbackUrl { get; init; }
    public required string Secret { get; set; }
    public string EventName { get; init; } = "telegram.message.received";
    public string? ConversationId { get; init; }
    public string? PreviousSecret { get; set; }
    public DateTimeOffset? RotateUntilUtc { get; set; }
    public DateTimeOffset ExpiresUtc { get; set; }
    public bool Active { get; set; } = true;
}

public sealed class InboundMessage
{
    public required string EventId { get; init; }
    public required string ChatId { get; init; }
    public required string MessageId { get; init; }
    public required string SenderId { get; init; }
    public required string Text { get; init; }
    public required DateTimeOffset OccurredUtc { get; init; }
    public required DateTimeOffset ReceivedUtc { get; init; }
    public string? Owner { get; init; }
    public string? LinkVersion { get; init; }
    public string? SubscriptionId { get; set; }
    public string EventName { get; set; } = "telegram.message.received";
    public string? ConversationId { get; set; }
    public DateTimeOffset? DeadlineUtc { get; set; }
    public string Status { get; set; } = "ignored";
    public string? Answer { get; set; }
}

public sealed class DeliveryJob
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string EventId { get; init; }
    public required string Body { get; init; }
    public required string ChatId { get; init; }
    public string? SubscriptionId { get; init; }
    public string? LinkVersion { get; init; }
    public string? ConversationId { get; init; }
    public int Chunk { get; init; }
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptUtc { get; set; }
    public string? LastError { get; set; }
    public string? TelegramMessageId { get; set; }
}
