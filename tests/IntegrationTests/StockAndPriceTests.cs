using FakeErp;

namespace IntegrationTests;

/// <summary>Stock and prices from the ERP to the shop.</summary>
public class StockAndPriceTests
{
    [Fact]
    public async Task Change_in_the_erp_reaches_the_shop()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        await node.Importer.ImportItemChangesAsync(default);
        await node.DrainAsync();

        system.Erp.SetItem("MUG-01", new SetItemRequest(42, 8.75m));
        await node.Importer.ImportItemChangesAsync(default);
        await node.DrainAsync();

        Assert.Equal(new FakeShop.ShopProduct("MUG-01", 42, 8.75m), Assert.Single(system.Shop.Products()));
    }

    [Fact]
    public async Task Reading_the_same_changes_again_queues_nothing()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        var page = await node.Erp.GetItemChangesAsync(null, default);

        Assert.Equal(1, await node.Store.SaveItemChangesAsync(page, default));
        Assert.Equal(0, await node.Store.SaveItemChangesAsync(page, default));
    }

    [Fact]
    public async Task Newer_change_replaces_older_ones_that_were_not_sent_yet()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        foreach (var stock in new[] { 30, 20, 10 })
        {
            system.Erp.SetItem("MUG-01", new SetItemRequest(stock, 9.50m));
            await node.Importer.ImportItemChangesAsync(default);
        }
        await node.DrainAsync();

        Assert.Equal(["superseded", "superseded", "done"], await system.StatusesAsync("item:MUG-01"));
        Assert.Equal(10, Assert.Single(system.Shop.Products()).Available);
    }

    [Fact]
    public async Task Two_changes_of_one_item_are_never_sent_at_the_same_time()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        await node.Importer.ImportItemChangesAsync(default);
        var first = await node.Outbox.ClaimAsync(default);
        system.Erp.SetItem("MUG-01", new SetItemRequest(5, 9.50m));
        await node.Importer.ImportItemChangesAsync(default);

        Assert.NotNull(first);
        Assert.Null(await node.Outbox.ClaimAsync(default));
    }

    [Fact]
    public async Task Replaying_an_old_dead_letter_does_not_overwrite_a_newer_value()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        await node.Importer.ImportItemChangesAsync(default);
        var old = await node.Outbox.ClaimAsync(default);
        system.Erp.SetItem("MUG-01", new SetItemRequest(5, 7.00m));
        await node.Importer.ImportItemChangesAsync(default);
        await node.Outbox.DeadLetterAsync(old!, "shop was down", default);
        await node.DrainAsync();

        Assert.Equal(1, await node.Outbox.ReplayAsync(old!.Id, default));
        await node.DrainAsync();

        Assert.Equal(["done", "done"], await system.StatusesAsync("item:MUG-01"));
        Assert.Equal(new FakeShop.ShopProduct("MUG-01", 5, 7.00m), Assert.Single(system.Shop.Products()));
    }

    [Fact]
    public async Task Failing_shop_is_retried()
    {
        await using var system = await TestSystem.StartAsync();
        system.Shop.FailNextUpdates(3);
        var node = system.CreateNode();
        await node.Importer.ImportItemChangesAsync(default);
        await node.DrainAsync();

        Assert.Equal(4, await system.AttemptsAsync("item:MUG-01"));
        Assert.Single(system.Shop.Products());
    }
}
