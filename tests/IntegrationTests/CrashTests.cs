namespace IntegrationTests;

/// <summary>
/// The service stops at the worst possible moments. A crash is simulated by abandoning a node:
/// it stops without cleaning up, and a new node has only the database to continue from.
/// </summary>
public class CrashTests
{
    [Fact]
    public async Task Crash_between_commit_and_publish_loses_nothing()
    {
        await using var system = await TestSystem.StartAsync();
        var order = system.PlaceOrder();

        // The first node commits the import and is never heard of again.
        await system.CreateNode().Importer.ImportOrdersAsync(default);
        Assert.Empty(system.Erp.Orders());
        Assert.Equal(["pending"], await system.StatusesAsync($"order:{order.Id}"));

        var restarted = system.CreateNode();
        await restarted.Importer.ImportOrdersAsync(default);
        await restarted.DrainAsync();

        Assert.Single(system.Erp.Orders(order.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Crash_while_the_erp_is_answering_does_not_duplicate_the_order(bool erpIgnoresKeys)
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.Lease = TimeSpan.FromSeconds(2);
        system.ErpFaults.Settings = new() { HangAfterCommitNext = 1, IgnoreIdempotencyKeys = erpIgnoresKeys };
        var order = system.PlaceOrder();
        var first = system.CreateNode();
        await first.Importer.ImportOrdersAsync(default);

        // Stop the first node after the ERP saved the order, but before the answer arrives.
        using var crash = new CancellationTokenSource();
        var sending = first.Dispatcher.ProcessNextAsync(crash.Token);
        await TestSystem.WaitUntilAsync(() => Task.FromResult(system.Erp.Orders(order.Id).Count == 1), "the ERP to save the order");
        await crash.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        Assert.Equal(["in_flight"], await system.StatusesAsync($"order:{order.Id}"));

        // The new node gets the message only when the lease of the first one has ended.
        var restarted = system.CreateNode();
        Assert.False(await restarted.Dispatcher.ProcessNextAsync(default));
        await restarted.DrainAsync();

        Assert.Single(system.Erp.Orders(order.Id));
        Assert.Equal(["done"], await system.StatusesAsync($"order:{order.Id}"));
        Assert.Equal(2, await system.AttemptsAsync($"order:{order.Id}"));
    }

    [Fact]
    public async Task Message_that_keeps_crashing_the_worker_ends_as_a_dead_letter()
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.MaxAttempts = 2;
        system.Options.Lease = TimeSpan.FromMilliseconds(50);
        var order = system.PlaceOrder();
        var node = system.CreateNode();
        await node.Importer.ImportOrdersAsync(default);

        // Claiming without ever finishing is what the database sees when a worker crashes.
        for (var i = 0; i < 2; i++)
        {
            Assert.NotNull(await node.Outbox.ClaimAsync(default));
            await Task.Delay(150);
        }
        await node.Dispatcher.ProcessNextAsync(default);

        Assert.Equal(["dead"], await system.StatusesAsync($"order:{order.Id}"));
        Assert.Empty(system.Erp.Orders());
    }

    [Fact]
    public async Task Worker_that_lost_its_lease_cannot_change_the_message()
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.Lease = TimeSpan.FromMilliseconds(50);
        var order = system.PlaceOrder();
        var node = system.CreateNode();
        await node.Importer.ImportOrdersAsync(default);

        var slow = await node.Outbox.ClaimAsync(default);
        await Task.Delay(150);
        system.Options.Lease = TimeSpan.FromMinutes(1);
        var current = await node.Outbox.ClaimAsync(default);
        Assert.Equal(slow!.Id, current!.Id);

        await node.Outbox.DeadLetterAsync(slow, "too late", default);

        Assert.Equal(["in_flight"], await system.StatusesAsync($"order:{order.Id}"));
    }
}
