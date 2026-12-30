using CommerceSync.Sync;
using FakeErp;

namespace IntegrationTests;

/// <summary>Orders from the shop to the ERP.</summary>
public class OrderDeliveryTests
{
    [Fact]
    public async Task Order_arrives_with_its_lines_and_lowers_the_erp_stock()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        var order = system.PlaceOrder(quantity: 3);

        await node.Importer.ImportOrdersAsync(default);
        await node.DrainAsync();

        var created = Assert.Single(system.Erp.Orders(order.Id));
        Assert.Equal(28.50m, created.Total);
        Assert.Equal(new ErpLine("MUG-01", 3, 9.50m), Assert.Single(created.Lines));
        Assert.Equal(97, Assert.Single(system.Erp.ItemsChangedAfter(0)).QuantityOnHand);
    }

    [Fact]
    public async Task Duplicate_delivery_from_the_shop_creates_one_order()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        var order = system.PlaceOrder();

        // The same page arrives ten times at the same moment.
        var page = await node.Shop.GetOrdersAsync(null, default);
        var added = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => node.Store.SaveOrdersAsync(page, default)));
        await node.DrainAsync(workers: 4);

        Assert.Equal(1, added.Sum());
        Assert.Equal(["done"], await system.StatusesAsync($"order:{order.Id}"));
        Assert.Single(system.Erp.Orders(order.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Erp_timeout_after_the_order_was_created_does_not_duplicate_it(bool erpIgnoresKeys)
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.HttpTimeout = TimeSpan.FromSeconds(1);
        system.ErpFaults.Settings = new() { HangAfterCommitNext = 1, IgnoreIdempotencyKeys = erpIgnoresKeys };
        var node = system.CreateNode();
        var order = system.PlaceOrder();
        await node.Importer.ImportOrdersAsync(default);

        // First attempt: the ERP saves the order, but we only see a timeout.
        await node.Dispatcher.ProcessNextAsync(default);
        Assert.Single(system.Erp.Orders(order.Id));
        Assert.Equal(["pending"], await system.StatusesAsync($"order:{order.Id}"));

        await node.DrainAsync();

        Assert.Single(system.Erp.Orders(order.Id));
        Assert.Equal(["done"], await system.StatusesAsync($"order:{order.Id}"));
        Assert.Equal(2, await system.AttemptsAsync($"order:{order.Id}"));
    }

    /// <summary>Bypasses the dispatcher to show that the danger is real when nothing protects the call.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Sending_twice_without_a_lookup_is_only_safe_if_the_erp_honours_the_key(bool erpIgnoresKeys, int expectedOrders)
    {
        await using var system = await TestSystem.StartAsync();
        system.ErpFaults.Settings = new() { IgnoreIdempotencyKeys = erpIgnoresKeys };
        var node = system.CreateNode();
        system.PlaceOrder();
        var order = (await node.Shop.GetOrdersAsync(null, default)).Items.Single();

        await node.Erp.CreateOrderAsync(order, "order:X", default);
        await node.Erp.CreateOrderAsync(order, "order:X", default);

        Assert.Equal(expectedOrders, system.Erp.Orders(order.ExternalId).Count);
        var report = await node.Reconciler.RunAsync(default);
        Assert.Equal(erpIgnoresKeys, report.Mismatches.Any(m => m.Kind == MismatchKind.OrderDuplicatedInErp));
    }

    [Fact]
    public async Task Rejected_order_is_dead_lettered_at_once_and_succeeds_after_repair_and_replay()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        var order = system.PlaceOrder(sku: "NEW-99");
        await node.Importer.ImportOrdersAsync(default);
        await node.DrainAsync();

        var dead = Assert.Single(await node.Outbox.GetDeadLettersAsync(default));
        Assert.Equal(1, dead.Attempts);
        Assert.Contains("NEW-99 does not exist", dead.LastError);

        system.Erp.SetItem("NEW-99", new SetItemRequest(10, 9.50m));
        Assert.Equal(1, await node.Outbox.ReplayAsync(dead.Id, default));
        await node.DrainAsync();

        Assert.Single(system.Erp.Orders(order.Id));
        Assert.Empty(await node.Outbox.GetDeadLettersAsync(default));
    }

    [Fact]
    public async Task Long_outage_ends_in_dead_letters_and_replay_delivers_them_once()
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.MaxAttempts = 3;
        var node = system.CreateNode();
        for (var i = 0; i < 5; i++) system.PlaceOrder();
        await node.Importer.ImportOrdersAsync(default);

        system.ErpFaults.Settings = new() { ErrorRate = 1 };
        await node.DrainAsync();
        var dead = await node.Outbox.GetDeadLettersAsync(default);
        Assert.Equal([3, 3, 3, 3, 3], dead.Select(d => d.Attempts));

        system.ErpFaults.Settings = new();
        Assert.Equal(5, await node.Outbox.ReplayAsync(null, default));
        await node.DrainAsync();

        AssertEachOrderOnce(system, 5);
    }

    [Fact]
    public async Task Rate_limit_slows_delivery_down_but_uses_up_no_attempts()
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.MaxAttempts = 1;
        system.ErpFaults.Settings = new() { RateLimitPerSecond = 10 };
        var node = system.CreateNode();
        for (var i = 0; i < 20; i++) system.PlaceOrder();
        await node.Importer.ImportOrdersAsync(default);

        await node.DrainAsync(workers: 4);

        Assert.Empty(await node.Outbox.GetDeadLettersAsync(default));
        AssertEachOrderOnce(system, 20);
    }

    [Fact]
    public async Task Many_workers_on_a_failing_erp_deliver_every_order_exactly_once()
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.MaxAttempts = 50;
        system.Options.HttpTimeout = TimeSpan.FromSeconds(2);
        system.ErpFaults.Settings = new() { ErrorRate = 0.3, HangAfterCommitNext = 5 };
        for (var i = 0; i < 150; i++) system.PlaceOrder();
        var nodes = Enumerable.Range(0, 3).Select(_ => system.CreateNode()).ToList();

        await Task.WhenAll(nodes.Select(async node =>
        {
            await node.Importer.ImportOrdersAsync(default);
            await node.DrainAsync(workers: 4);
        }));

        AssertEachOrderOnce(system, 150);
    }

    private static void AssertEachOrderOnce(TestSystem system, int expected)
    {
        var references = system.Erp.Orders().Select(o => o.ExternalReference).ToList();
        Assert.Equal(expected, references.Count);
        Assert.Equal(expected, references.Distinct().Count());
    }
}
