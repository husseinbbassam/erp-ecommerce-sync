using CommerceSync.Sync;
using Dapper;
using FakeShop;

namespace IntegrationTests;

public class ReconciliationTests
{
    [Fact]
    public async Task Value_changed_directly_in_the_shop_is_reported_and_stored()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        await node.Importer.ImportItemChangesAsync(default);
        await node.DrainAsync();
        Assert.Empty((await node.Reconciler.RunAsync(default)).Mismatches);

        system.Shop.SetProduct("MUG-01", new SetProductRequest(100, 1.00m));
        var found = Assert.Single((await node.Reconciler.RunAsync(default)).Mismatches);

        Assert.Equal((MismatchKind.PriceDiffers, "MUG-01"), (found.Kind, found.Key));
        await using var connection = await system.Db.OpenConnectionAsync();
        Assert.Equal([0, 1], await connection.QueryAsync<int>(
            "select jsonb_array_length(mismatches) from reconciliation_report order by id"));
    }

    [Fact]
    public async Task Order_stuck_as_a_dead_letter_is_reported_with_its_error()
    {
        await using var system = await TestSystem.StartAsync();
        var node = system.CreateNode();
        await node.Importer.ImportItemChangesAsync(default);
        var order = system.PlaceOrder(sku: "NEW-99");
        await node.Importer.ImportOrdersAsync(default);
        await node.DrainAsync();

        var found = Assert.Single((await node.Reconciler.RunAsync(default)).Mismatches);

        Assert.Equal((MismatchKind.OrderMissingInErp, order.Id), (found.Kind, found.Key));
        Assert.StartsWith("dead: ", found.SyncState);
        Assert.Contains("NEW-99 does not exist", found.SyncState);
    }

    [Fact]
    public async Task Order_that_is_only_in_transit_is_not_reported()
    {
        await using var system = await TestSystem.StartAsync();
        system.Options.ReconcileConfirmDelay = TimeSpan.FromSeconds(3);
        var node = system.CreateNode();
        await node.Importer.ImportItemChangesAsync(default);
        await node.DrainAsync();
        system.PlaceOrder();

        var running = node.Reconciler.RunAsync(default);
        await Task.Delay(1000); // by now the first comparison has seen the order as missing
        await node.Importer.ImportOrdersAsync(default);
        await node.DrainAsync();

        Assert.Empty((await running).Mismatches);
    }
}
