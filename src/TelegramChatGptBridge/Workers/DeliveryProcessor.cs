using System.Text;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge.Configuration;
using TelegramChatGptBridge.Security;
using TelegramChatGptBridge.Storage;
using TelegramChatGptBridge.Telegram;

namespace TelegramChatGptBridge.Workers;

public sealed class DeliveryProcessor(BridgeStore store, ICallbackClient callbacks, ITelegramClient telegram,
    IOptions<BridgeOptions> options, TimeProvider clock, ILogger<DeliveryProcessor> logger)
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly BridgeOptions settings = options.Value;
    private DateTimeOffset Now => clock.GetUtcNow();

    public void RecoverAfterRestart() => store.Write(state =>
    {
        foreach (var job in state.Jobs.Where(j => j.Status == "sending"))
        {
            job.Status = job.Kind == "event" ? "pending" : "ambiguous";
            if (job.Kind != "event")
            {
                job.LastError = "restart_during_send";
                state.Messages.Single(m => m.EventId == job.EventId).Status = "ambiguous";
            }
        }
        return true;
    });

    public async Task<bool> ProcessOnceAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var job = store.Write(state =>
            {
                Maintain(state);
                foreach (var candidate in state.Jobs.Where(j => j.Status == "pending" && j.NextAttemptUtc <= Now))
                {
                    if (candidate.Kind == "reply")
                    {
                        var earlier = state.Jobs.Where(j => j.EventId == candidate.EventId && j.Kind == "reply" && j.Chunk < candidate.Chunk).ToArray();
                        if (earlier.Any(j => j.Status is "ambiguous" or "failed" or "cancelled"))
                        { candidate.Status = "cancelled"; continue; }
                        if (earlier.Any(j => j.Status != "sent")) continue;
                    }
                    if (candidate.Kind != "system" && !IsAuthorized(state, candidate))
                    { candidate.Status = "cancelled"; continue; }
                    candidate.Status = "sending";
                    candidate.Attempts++;
                    return candidate;
                }
                return null;
            });
            if (job is null) return false;
            if (job.Kind == "event") await DeliverEventAsync(job, ct);
            else await DeliverTelegramAsync(job, ct);
            return true;
        }
        finally { gate.Release(); }
    }

    private async Task DeliverEventAsync(DeliveryJob job, CancellationToken ct)
    {
        var subscription = store.Read(state => IsAuthorized(state, job)
            ? state.Subscriptions.Single(s => s.Id == job.SubscriptionId) : null);
        if (subscription is null) { Finish(job.Id, "cancelled"); return; }
        var result = "failed";
        string? error = null;
        var retrySeconds = 0;
        var deactivate = false;
        try
        {
            using var request = WebhookSigner.Request(new Uri(subscription.CallbackUrl), subscription.Id,
                job.EventId, subscription.Secret, Encoding.UTF8.GetBytes(job.Body), Now,
                subscription.RotateUntilUtc > Now ? subscription.PreviousSecret : null);
            using var response = await callbacks.SendAsync(request, ct);
            var code = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) result = "accepted";
            else
            {
                error = "callback_http_" + code;
                if (code == 429 || code >= 500)
                {
                    result = "retry";
                    retrySeconds = response.Headers.RetryAfter?.Delta is { } delta
                        ? (int)Math.Clamp(delta.TotalSeconds, 1, 86400) : 0;
                }
                deactivate = code is 401 or 403 or 410;
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        { result = "retry"; error = "callback_unavailable"; }
        catch (ArgumentException) { error = "callback_destination_or_body_rejected"; }
        ApplyResult(job, result, error, retrySeconds, null, deactivate);
    }

    private async Task DeliverTelegramAsync(DeliveryJob job, CancellationToken ct)
    {
        var permitted = store.Read(state => job.Kind == "system" || IsAuthorized(state, job));
        if (!permitted) { Finish(job.Id, "cancelled"); return; }
        var source = store.Read(state => state.Messages.Single(m => m.EventId == job.EventId));
        var result = await telegram.SendAsync(job.ChatId, job.Body, job.Kind == "reply" ? source.MessageId : null, ct);
        ApplyResult(job, result.Status, result.Status is "sent" or "retry" ? null : "telegram_" + result.Status,
            result.RetryAfterSeconds, result.MessageId, false);
    }

    private void ApplyResult(DeliveryJob snapshot, string result, string? error, int retrySeconds, string? messageId, bool deactivate)
    {
        store.Write(state =>
        {
            var job = state.Jobs.Single(j => j.Id == snapshot.Id);
            if (job.Status != "sending") return false;
            if (result == "retry")
            {
                if (job.Attempts >= settings.MaxDeliveryAttempts) result = "failed";
                else
                {
                    result = "pending";
                    var backoff = Math.Min(300, Math.Pow(2, job.Attempts)) + Random.Shared.NextDouble();
                    job.NextAttemptUtc = Now.AddSeconds(Math.Max(retrySeconds, backoff));
                }
            }
            job.Status = result;
            job.LastError = error;
            job.TelegramMessageId = messageId;
            var message = state.Messages.Single(m => m.EventId == job.EventId);
            if (job.Kind == "event" && message.Status is "queued" or "awaiting_reply")
                message.Status = result == "accepted" ? "awaiting_reply" : result == "pending" ? "queued" : "failed";
            if (job.Kind == "reply")
            {
                if (result is "failed" or "ambiguous") message.Status = result;
                else if (state.Jobs.Where(j => j.EventId == job.EventId && j.Kind == "reply").All(j => j.Status == "sent"))
                    message.Status = "completed";
            }
            if (deactivate)
            {
                state.Subscriptions.Single(s => s.Id == job.SubscriptionId).Active = false;
                BridgeService.CancelSubscription(state, snapshot.SubscriptionId!);
            }
            return true;
        });
        if (result is "failed" or "ambiguous")
            logger.LogWarning("Delivery {DeliveryId} ended with {Status}; reason {Reason}.", snapshot.Id, result, error);
    }

    private void Maintain(BridgeState state)
    {
        foreach (var subscription in state.Subscriptions.Where(s => s.Active && s.ExpiresUtc <= Now))
        { subscription.Active = false; BridgeService.CancelSubscription(state, subscription.Id); }
        foreach (var subscription in state.Subscriptions.Where(s => s.RotateUntilUtc <= Now))
        { subscription.PreviousSecret = null; subscription.RotateUntilUtc = null; }
        foreach (var message in state.Messages.Where(m => m.Status is "queued" or "awaiting_reply" or "waiting_conversation"
            && (m.DeadlineUtc ?? m.ReceivedUtc.AddSeconds(settings.ReplyTimeoutSeconds)) <= Now))
        {
            message.Status = "timed_out";
            foreach (var job in state.Jobs.Where(j => j.EventId == message.EventId && j.Status == "pending")) job.Status = "cancelled";
        }
        foreach (var conversation in state.Conversations.Where(c => c.State == "pending"
                     && c.CreatedUtc.AddSeconds(settings.NewChatTimeoutSeconds) <= Now))
        {
            conversation.State = "failed";
            foreach (var pending in state.Messages.Where(m => m.ConversationId == conversation.Id && m.Status == "waiting_conversation"))
                pending.Status = "timed_out";
        }
        var cutoff = Now.AddDays(-settings.RetentionDays);
        var expired = state.Messages.Where(m => m.ReceivedUtc < cutoff).Select(m => m.EventId).ToHashSet();
        state.Jobs.RemoveAll(j => expired.Contains(j.EventId));
        state.Messages.RemoveAll(m => expired.Contains(m.EventId));
        state.LinkCodes.RemoveAll(c => c.ExpiresUtc <= Now);
        state.Subscriptions.RemoveAll(s => !s.Active && s.ExpiresUtc < cutoff);
    }

    private bool IsAuthorized(BridgeState state, DeliveryJob job) =>
        state.Links.Any(l => l.ChatId == job.ChatId && l.Version == job.LinkVersion && l.ActiveConversationId == job.ConversationId)
        && state.Subscriptions.Any(s => s.Id == job.SubscriptionId && s.Active && s.ExpiresUtc > Now && s.LinkVersion == job.LinkVersion)
        && state.Messages.Any(m => m.EventId == job.EventId && m.Status is not ("timed_out" or "cancelled" or "failed" or "ambiguous"));

    private void Finish(string id, string status) => store.Write(state => { state.Jobs.Single(j => j.Id == id).Status = status; return true; });
}

public sealed class DeliveryWorker(DeliveryProcessor processor, IOptions<BridgeOptions> options, ILogger<DeliveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.WorkerEnabled || options.Value.AuthenticationOnly) return;
        processor.RecoverAfterRestart();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await processor.ProcessOnceAsync(stoppingToken)) await Task.Delay(1000, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                logger.LogError("Worker failed with {ExceptionType}; restart is required for safe recovery.", e.GetType().Name);
                throw;
            }
        }
    }
}
