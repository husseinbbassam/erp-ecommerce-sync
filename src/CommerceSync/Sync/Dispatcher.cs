using CommerceSync.Adapters;
using CommerceSync.Storage;

namespace CommerceSync.Sync;

/// <summary>Sends one outbox message at a time and records what happened.</summary>
public class Dispatcher(Outbox outbox, IErpClient erp, IShopClient shop, RetryPolicy retryPolicy, ILogger<Dispatcher> log)
{
    /// <summary>Returns false when nothing was due.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var message = await outbox.ClaimAsync(ct);
        if (message is null) return false;

        if (message.Attempts > message.AttemptLimit)
        {
            await GiveUpAsync(message, "The worker stopped during the last allowed attempt.", ct);
            return true;
        }

        try
        {
            await SendAsync(message, ct);
            log.LogInformation("Sent {Key} on attempt {Attempt}", message.IdempotencyKey, message.Attempts);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // An unexpected exception is retried like a transient one; if it is a real bug, the attempts run out.
            var remote = e as RemoteCallException;
            var decision = retryPolicy.Decide(remote?.Kind ?? FailureKind.Transient, message.Attempts,
                message.AttemptLimit - message.Attempts, remote?.RetryAfter);

            if (decision.Step == NextStep.GiveUp)
            {
                await GiveUpAsync(message, e.Message, ct);
                return true;
            }

            log.LogWarning("Attempt {Attempt} for {Key} failed, next try in {Delay:0.0}s: {Error}",
                message.Attempts, message.IdempotencyKey, decision.Delay.TotalSeconds, e.Message);
            await outbox.RetryAsync(message, decision.Delay, e.Message, decision.Step == NextStep.RetryWithoutCounting, ct);
        }
        return true;
    }

    private Task SendAsync(OutboxMessage message, CancellationToken ct) => message.Type switch
    {
        MessageType.CreateOrder => CreateOrderAsync(message, message.Read<Order>(), ct),
        MessageType.PushItem => PushItemAsync(message, message.Read<ItemSnapshot>(), ct),
        _ => throw new RemoteCallException(FailureKind.Permanent, $"Unknown message type {message.Type}.")
    };

    private async Task CreateOrderAsync(OutboxMessage message, Order order, CancellationToken ct)
    {
        // From the second attempt on, the ERP may already have the order even though we never
        // saw the answer. The key covers ERPs that support it; the lookup covers those that do not.
        var existing = message.Attempts > 1 ? await erp.FindOrderAsync(order.ExternalId, ct) : null;
        var created = existing ?? await erp.CreateOrderAsync(order, message.IdempotencyKey, ct);
        await outbox.CompleteOrderAsync(message, order.ExternalId, created.DocumentNo, ct);
    }

    private async Task PushItemAsync(OutboxMessage message, ItemSnapshot item, CancellationToken ct)
    {
        // A replayed dead letter may be older than what the shop already has.
        if (item.Version > await outbox.GetPushedVersionAsync(item.Sku, ct))
            await shop.SetStockAndPriceAsync(item, ct);
        await outbox.CompleteItemAsync(message, item, ct);
    }

    private async Task GiveUpAsync(OutboxMessage message, string error, CancellationToken ct)
    {
        log.LogError("Dead-lettered {Key} after {Attempt} attempts: {Error}", message.IdempotencyKey, message.Attempts, error);
        await outbox.DeadLetterAsync(message, error, ct);
    }
}
