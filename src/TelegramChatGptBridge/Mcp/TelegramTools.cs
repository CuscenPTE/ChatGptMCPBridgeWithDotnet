using System.ComponentModel;
using ModelContextProtocol.Server;
using TelegramChatGptBridge.Security;

namespace TelegramChatGptBridge.Mcp;

[McpServerToolType]
public sealed class TelegramTools(BridgeService bridge, IHttpContextAccessor http)
{
    private string Owner => BridgeIdentity.Owner(http.HttpContext?.User ?? throw new UnauthorizedAccessException());

    [McpServerTool(Name = "telegram.create_link_code", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Create a single-use code to link your private Telegram chat. Send /link CODE in Telegram within five minutes. Replaces your previous unused code.")]
    public object CreateLinkCode() => bridge.CreateLinkCode(Owner);

    [McpServerTool(Name = "telegram.get_linked_chat", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get your linked Telegram chat ID, monitoring status, subscription expiry and recent request statuses. Does not return message content.")]
    public object GetLinkedChat() => bridge.Status(Owner);

    [McpServerTool(Name = "telegram.send_message", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Send an answer to a telegram.message.received event back to its original linked private Telegram chat. Queues one immutable answer per event; repeated calls return existing status. Never accepts an arbitrary destination.")]
    public object SendMessage(
        [Description("The eventId of the received telegram.message.received event.")] string source_event_id,
        [Description("The plain-text answer, at most 32000 UTF-16 characters; long answers are split automatically.")] string text)
        => bridge.QueueAnswer(Owner, source_event_id, text);
}
