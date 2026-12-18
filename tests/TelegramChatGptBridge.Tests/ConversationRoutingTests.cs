using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using TelegramChatGptBridge.Storage;

namespace TelegramChatGptBridge.Tests;

public sealed class ConversationRoutingTests
{
    private static JsonNode Launcher(BridgeFixture f)
    {
        var input = f.Subscription("https://callback.example.com/new-chat-launcher");
        input["name"] = BridgeService.NewChatEventName;
        return input;
    }

    private static JsonNode FollowUps(BridgeFixture f, string id)
    {
        var input = f.Subscription("https://callback.example.com/" + id);
        input["arguments"]!["conversation_id"] = id;
        return input;
    }

    private static string ActiveId(BridgeFixture f) => f.Store.Read(s => s.Links.Single().ActiveConversationId!);

    [Fact]
    public async Task New_without_launcher_keeps_the_existing_chat_route()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe();
        f.Bridge.Receive(f.Update(2, "/new"));
        Assert.Null(ActiveId(f));
        Assert.Empty(f.Store.Read(s => s.Conversations));
        f.Bridge.Receive(f.Update(3, "Still in the original chat"));
        Assert.Equal("queued", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId(3)).Status));
    }

    [Fact]
    public async Task New_chat_buffers_followups_then_routes_them_only_to_its_subscription()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe();
        await f.Bridge.SubscribeAsync(BridgeFixture.Owner, Launcher(f), default);
        f.Bridge.Receive(f.Update(2, "/new"));
        f.Bridge.Receive(f.Update(2, "/new"));
        var id = ActiveId(f);
        Assert.Single(f.Store.Read(s => s.Conversations));
        f.Bridge.Receive(f.Update(3, "Remember the word mango"));
        f.Bridge.Receive(f.Update(4, "What word did I give you?"));
        Assert.All(f.Store.Read(s => s.Messages.Where(m => m.EventId == f.EventId(3) || m.EventId == f.EventId(4)).ToArray()),
            m => Assert.Equal("waiting_conversation", m.Status));
        Assert.Single(f.Store.Read(s => s.Jobs.Where(j => j.Kind == "event").ToArray()));

        // Even a slower new-chat launch must give buffered messages their full reply window.
        f.Clock.Now = f.Clock.Now.AddSeconds(f.Settings.ReplyTimeoutSeconds + 1);
        await f.Bridge.SubscribeAsync(BridgeFixture.Owner, FollowUps(f, id), default);
        var newSubscription = f.Store.Read(s => s.Subscriptions.Single(s => s.ConversationId == id).Id);
        var jobs = f.Store.Read(s => s.Jobs.Where(j => j.EventId == f.EventId(3) || j.EventId == f.EventId(4)).ToArray());
        Assert.Equal(2, jobs.Length);
        Assert.All(jobs, j => Assert.Equal(newSubscription, j.SubscriptionId));
        Assert.All(jobs, j => Assert.Equal(id, JsonNode.Parse(j.Body)!["data"]!["conversation_id"]!.GetValue<string>()));
        Assert.Equal("active", f.Store.Read(s => s.Conversations.Single().State));
        f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(3), "Mango remembered");
        f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(4), "Mango");
        for (var step = 0; step < 10 && await f.Processor.ProcessOnceAsync(default); step++) { }
        Assert.Equal("completed", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId(4)).Status));
        Assert.Equal("Mango", f.Telegram.Sent.Last().Text);
        Assert.All(f.Callbacks.Events.Where(e => e["name"]!.GetValue<string>() == BridgeService.EventName),
            e => Assert.Equal(id, e["data"]!["conversation_id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Second_new_cancels_old_work_and_rejects_old_chat_refresh_or_answers()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Bridge.SubscribeAsync(BridgeFixture.Owner, Launcher(f), default);
        f.Bridge.Receive(f.Update(2, "/new"));
        var first = ActiveId(f);
        await f.Bridge.SubscribeAsync(BridgeFixture.Owner, FollowUps(f, first), default);
        f.Bridge.Receive(f.Update(3, "Old question"));
        f.Bridge.Receive(f.Update(4, "/new"));
        var second = ActiveId(f);
        Assert.NotEqual(first, second);
        Assert.Equal("cancelled", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId(3)).Status));
        Assert.Throws<McpException>(() => f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(3), "Stale answer"));
        await Assert.ThrowsAsync<McpProtocolException>(() => f.Bridge.SubscribeAsync(BridgeFixture.Owner, FollowUps(f, first), default));
        await f.Bridge.SubscribeAsync(BridgeFixture.Owner, FollowUps(f, second), default);
        f.Bridge.Receive(f.Update(5, "New question"));
        Assert.Equal(second, f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId(5)).ConversationId));
    }

    [Fact]
    public async Task New_is_private_owner_scoped_and_unlink_cancels_buffered_messages()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Bridge.SubscribeAsync(BridgeFixture.Owner, Launcher(f), default);
        f.Bridge.Receive(f.Update(2, "/new", user: 99));
        Assert.Empty(f.Store.Read(s => s.Conversations));
        f.Bridge.Receive(f.Update(3, "/new"));
        var id = ActiveId(f);
        await Assert.ThrowsAsync<McpProtocolException>(() => f.Bridge.SubscribeAsync("another-owner", FollowUps(f, id), default));
        f.Bridge.Receive(f.Update(4, "Waiting"));
        f.Bridge.Receive(f.Update(5, "/unlink"));
        Assert.Equal("cancelled", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId(4)).Status));
        Assert.Empty(f.Store.Read(s => s.Links));
        Assert.False(f.Store.Read(s => s.Subscriptions.Any(s => s.Active)));
    }

    [Fact]
    public async Task Expired_launch_fails_closed_instead_of_delivering_into_original_chat()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe(); await f.Bridge.SubscribeAsync(BridgeFixture.Owner, Launcher(f), default);
        f.Bridge.Receive(f.Update(2, "/new"));
        f.Bridge.Receive(f.Update(3, "Must not leak into original chat"));
        f.Clock.Now = f.Clock.Now.AddSeconds(f.Settings.NewChatTimeoutSeconds + 1);
        await f.Processor.ProcessOnceAsync(default);
        Assert.Equal("failed", f.Store.Read(s => s.Conversations.Single().State));
        Assert.Equal("timed_out", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId(3)).Status));
        Assert.Empty(f.Callbacks.Events);
        await Assert.ThrowsAsync<McpProtocolException>(() => f.Bridge.SubscribeAsync(BridgeFixture.Owner, FollowUps(f, ActiveId(f)), default));
    }

    [Fact]
    public async Task Conversation_routing_survives_restart_and_legacy_state_migrates()
    {
        using var f = new BridgeFixture();
        f.Link();
        f.Store.Write(s => { s.Version = 1; return true; });
        Assert.Equal(2, f.Store.Read(s => s.Version));
        await f.Bridge.SubscribeAsync(BridgeFixture.Owner, Launcher(f), default);
        f.Bridge.Receive(f.Update(2, "/new"));
        var id = ActiveId(f);
        f.Bridge.Receive(f.Update(3, "Buffered across restart"));
        f.Store.Dispose();
        var protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(f.DirectoryPath, "keys")));
        using var reopened = new BridgeStore(Options.Create(f.Settings), protection);
        Assert.Equal(id, reopened.Read(s => s.Links.Single().ActiveConversationId));
        Assert.Equal("waiting_conversation", reopened.Read(s => s.Messages.Single(m => m.EventId == f.EventId(3)).Status));
        Assert.Equal(2, reopened.Read(s => s.Version));
    }
}
