using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using TelegramChatGptBridge.Security;
using TelegramChatGptBridge.Storage;
using TelegramChatGptBridge.Telegram;

namespace TelegramChatGptBridge.Tests;

public sealed class BridgeFlowTests
{
    [Fact]
    public async Task Signed_event_and_reply_complete_without_duplicate_sends()
    {
        using var f = new BridgeFixture();
        f.Link();
        await f.Subscribe();
        f.Bridge.Receive(f.Update(2, "Hello from Telegram"));
        f.Bridge.Receive(f.Update(2, "Hello from Telegram"));
        Assert.True(await f.Processor.ProcessOnceAsync(default));
        Assert.Single(f.Callbacks.Events);
        Assert.Equal("Hello from Telegram", f.Callbacks.Events[0]["data"]!["text"]!.GetValue<string>());
        f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(), "Hello back");
        f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(), "A replacement must not be sent");
        Assert.True(await f.Processor.ProcessOnceAsync(default));
        Assert.False(await f.Processor.ProcessOnceAsync(default));
        Assert.Equal(("42", "Hello back", "2"), Assert.Single(f.Telegram.Sent));
        Assert.Equal("completed", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId()).Status));
    }

    [Fact]
    public async Task Link_is_single_use_and_cannot_be_reused_to_revoke_monitoring()
    {
        using var f = new BridgeFixture();
        var code = JsonSerializer.SerializeToNode(f.Bridge.CreateLinkCode(BridgeFixture.Owner))!["code"]!.GetValue<string>();
        f.Bridge.Receive(f.Update(1, "/link " + code));
        await f.Subscribe();
        var version = f.Store.Read(s => s.Links.Single().Version);
        f.Bridge.Receive(f.Update(3, "/link " + code));
        Assert.Equal(version, f.Store.Read(s => s.Links.Single().Version));
        Assert.True(f.Store.Read(s => s.Subscriptions.Single().Active));
    }

    [Fact]
    public async Task Unauthorized_sender_and_owner_cannot_access_linked_chat()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe();
        f.Bridge.Receive(f.Update(2, "intruder", user: 99));
        Assert.DoesNotContain(f.Store.Read(s => s.Messages), m => m.Text == "intruder");
        await Assert.ThrowsAsync<McpProtocolException>(() => f.Bridge.SubscribeAsync("another-owner", f.Subscription(), default));
        f.Bridge.Receive(f.Update(3, "authorized"));
        Assert.Throws<McpException>(() => f.Bridge.QueueAnswer("another-owner", f.EventId(3), "wrong destination"));
    }

    [Fact]
    public async Task Challenge_failure_does_not_activate_subscription()
    {
        using var f = new BridgeFixture();
        f.Link(); f.Callbacks.FailChallenge = true;
        var error = await Assert.ThrowsAsync<McpProtocolException>(() => f.Subscribe());
        Assert.Equal(-32015, (int)error.ErrorCode);
        Assert.Empty(f.Store.Read(s => s.Subscriptions));
    }

    [Fact]
    public async Task Refresh_reuses_identity_and_competing_subscription_is_rejected()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe();
        var id = f.Store.Read(s => s.Subscriptions.Single().Id);
        await f.Subscribe();
        Assert.Equal(id, f.Store.Read(s => s.Subscriptions.Single().Id));
        await Assert.ThrowsAsync<McpProtocolException>(() => f.Bridge.SubscribeAsync(BridgeFixture.Owner,
            f.Subscription("https://callback.example.com/another-chat"), default));
    }

    [Fact]
    public async Task Requested_ttl_is_respected_and_expiry_cancels_pending_work()
    {
        using var f = new BridgeFixture();
        f.Link();
        var subscription = f.Subscription(); subscription["ttlMs"] = 1000;
        await f.Bridge.SubscribeAsync(BridgeFixture.Owner, subscription, default);
        f.Bridge.Receive(f.Update(2, "soon expired"));
        f.Clock.Now = f.Clock.Now.AddSeconds(2);
        Assert.False(await f.Processor.ProcessOnceAsync(default));
        Assert.Empty(f.Callbacks.Events);
        Assert.Equal("cancelled", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId()).Status));
    }

    [Fact]
    public async Task Unsubscribe_is_idempotent_and_cancels_pending_reply()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe(); f.Bridge.Receive(f.Update(2, "question"));
        f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(), "cancel me");
        f.Bridge.Unsubscribe(BridgeFixture.Owner, f.Subscription());
        f.Bridge.Unsubscribe(BridgeFixture.Owner, f.Subscription());
        Assert.False(await f.Processor.ProcessOnceAsync(default));
        Assert.Empty(f.Telegram.Sent);
    }

    [Fact]
    public async Task Unlink_revokes_old_events_even_after_relinking()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe(); f.Bridge.Receive(f.Update(2, "old request"));
        f.Bridge.Receive(f.Update(3, "/unlink"));
        var code = JsonSerializer.SerializeToNode(f.Bridge.CreateLinkCode(BridgeFixture.Owner))!["code"]!.GetValue<string>();
        f.Bridge.Receive(f.Update(4, "/link " + code)); await f.Subscribe();
        Assert.Throws<McpException>(() => f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(), "stale answer"));
    }

    [Theory]
    [InlineData(410)]
    [InlineData(413)]
    public async Task Permanent_callback_failures_are_not_retried(int status)
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe(); f.Callbacks.EventStatus = (HttpStatusCode)status;
        f.Bridge.Receive(f.Update(2, "question"));
        await f.Processor.ProcessOnceAsync(default);
        f.Clock.Now = f.Clock.Now.AddSeconds(30);
        Assert.False(await f.Processor.ProcessOnceAsync(default));
        Assert.Single(f.Callbacks.Events);
    }

    [Fact]
    public async Task Transient_callback_retry_preserves_event_identity()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe(); f.Callbacks.EventStatus = HttpStatusCode.ServiceUnavailable;
        f.Bridge.Receive(f.Update(2, "question"));
        await f.Processor.ProcessOnceAsync(default);
        Assert.False(await f.Processor.ProcessOnceAsync(default));
        f.Clock.Now = f.Clock.Now.AddSeconds(10); f.Callbacks.EventStatus = HttpStatusCode.Accepted;
        await f.Processor.ProcessOnceAsync(default);
        Assert.Equal(2, f.Callbacks.Events.Count);
        Assert.Equal(f.Callbacks.Events[0].ToJsonString(), f.Callbacks.Events[1].ToJsonString());
    }

    [Fact]
    public async Task Restart_marks_inflight_Telegram_send_ambiguous_without_retry()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe(); f.Bridge.Receive(f.Update(2, "question"));
        await f.Processor.ProcessOnceAsync(default);
        f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(), "answer");
        f.Store.Write(s => { s.Jobs.Single(j => j.Kind == "reply").Status = "sending"; return true; });
        f.Processor.RecoverAfterRestart();
        Assert.False(await f.Processor.ProcessOnceAsync(default));
        Assert.Empty(f.Telegram.Sent);
        Assert.Equal("ambiguous", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId()).Status));
    }

    [Fact]
    public async Task Rate_limit_delays_retry_and_preserves_the_first_answer()
    {
        using var f = new BridgeFixture();
        f.Link(); await f.Subscribe(); f.Bridge.Receive(f.Update(2, "question"));
        await f.Processor.ProcessOnceAsync(default);
        f.Bridge.QueueAnswer(BridgeFixture.Owner, f.EventId(), "answer");
        f.Telegram.NextStatus = "retry"; await f.Processor.ProcessOnceAsync(default);
        f.Clock.Now = f.Clock.Now.AddSeconds(59);
        Assert.False(await f.Processor.ProcessOnceAsync(default));
        f.Clock.Now = f.Clock.Now.AddSeconds(2); f.Telegram.NextStatus = "sent";
        Assert.True(await f.Processor.ProcessOnceAsync(default));
        Assert.Equal("completed", f.Store.Read(s => s.Messages.Single(m => m.EventId == f.EventId()).Status));
    }

    [Fact]
    public void Persisted_state_is_encrypted_and_reopens_with_persistent_keys()
    {
        using var f = new BridgeFixture();
        f.Link();
        var bytes = File.ReadAllBytes(Path.Combine(f.DirectoryPath, "bridge.db"));
        Assert.DoesNotContain("test-owner", System.Text.Encoding.UTF8.GetString(bytes));
        f.Store.Dispose();
        var protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(f.DirectoryPath, "keys")));
        using var reopened = new BridgeStore(Options.Create(f.Settings), protection);
        Assert.Equal(BridgeFixture.Owner, reopened.Read(s => s.Links.Single().Owner));
    }

    [Fact]
    public void Unicode_chunking_preserves_text_without_splitting_surrogates()
    {
        var text = new string('a', 3999) + "😀" + new string('b', 5000);
        var chunks = TelegramText.Chunks(text).ToArray();
        Assert.Equal(text, string.Concat(chunks));
        Assert.All(chunks, chunk => { Assert.InRange(chunk.Length, 1, 4000); Assert.False(char.IsHighSurrogate(chunk[^1])); Assert.False(char.IsLowSurrogate(chunk[0])); });
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Callback_destination_checks_exclude_private_and_reserved_addresses(string address, bool expected)
        => Assert.Equal(expected, SafeCallbackClient.IsPublic(IPAddress.Parse(address)));
}
