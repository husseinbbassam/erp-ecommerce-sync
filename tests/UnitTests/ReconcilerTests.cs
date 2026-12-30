using CommerceSync;
using CommerceSync.Sync;

namespace UnitTests;

public class ReconcilerTests
{
    private static readonly SystemsSnapshot InSync = new(
        [new Order("WEB-1", "EUR", [new OrderLine("MUG-01", 1, 9.5m)], 9.5m)],
        [new ErpOrder("SO-1", "WEB-1", 9.5m)],
        [new ShopProduct("MUG-01", 4, 9.5m)],
        [new ItemSnapshot("MUG-01", 4, 9.50m, 1)],
        new Dictionary<string, string>());

    [Fact]
    public void Equal_systems_have_no_mismatches() => Assert.Empty(Reconciler.Compare(InSync));

    [Fact]
    public void Missing_order_names_the_reason_from_the_outbox()
    {
        var found = Assert.Single(Reconciler.Compare(InSync with
        {
            ErpOrders = [],
            OpenWork = new Dictionary<string, string> { ["order:WEB-1"] = "dead: item unknown" }
        }));

        Assert.Equal((MismatchKind.OrderMissingInErp, "WEB-1", "dead: item unknown"), (found.Kind, found.Key, found.SyncState));
    }

    [Fact]
    public void Duplicate_order_lists_both_documents()
    {
        var found = Assert.Single(Reconciler.Compare(InSync with
        {
            ErpOrders = [new ErpOrder("SO-1", "WEB-1", 9.5m), new ErpOrder("SO-2", "WEB-1", 9.5m)]
        }));

        Assert.Equal(MismatchKind.OrderDuplicatedInErp, found.Kind);
        Assert.Contains("SO-1, SO-2", found.Detail);
    }

    [Fact]
    public void Different_total_is_reported() =>
        AssertKinds(InSync with { ErpOrders = [new ErpOrder("SO-1", "WEB-1", 9.4m)] }, MismatchKind.OrderTotalDiffers);

    [Fact]
    public void Erp_order_for_an_unknown_shop_order_is_reported() =>
        AssertKinds(InSync with { ShopOrders = [] }, MismatchKind.OrderUnknownInShop);

    [Fact]
    public void Orders_typed_into_the_erp_by_hand_are_ignored() =>
        AssertKinds(InSync with { ErpOrders = [.. InSync.ErpOrders, new ErpOrder("SO-9", null, 100m)] });

    [Fact]
    public void Item_differences_are_reported_separately() =>
        AssertKinds(InSync with { ShopProducts = [new ShopProduct("MUG-01", 5, 8m)] }, MismatchKind.StockDiffers, MismatchKind.PriceDiffers);

    [Fact]
    public void Item_missing_in_the_shop_is_reported() =>
        AssertKinds(InSync with { ShopProducts = [] }, MismatchKind.ItemMissingInShop);

    private static void AssertKinds(SystemsSnapshot snapshot, params MismatchKind[] expected) =>
        Assert.Equal(expected, Reconciler.Compare(snapshot).Select(m => m.Kind));
}
