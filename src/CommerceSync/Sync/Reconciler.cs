using System.Text.Json;
using CommerceSync.Adapters;
using CommerceSync.Storage;
using Dapper;
using Npgsql;

namespace CommerceSync.Sync;

public enum MismatchKind
{
    OrderMissingInErp,
    OrderDuplicatedInErp,
    OrderUnknownInShop,
    OrderTotalDiffers,
    ItemMissingInShop,
    StockDiffers,
    PriceDiffers
}

/// <param name="SyncState">What the outbox knows about this order or item, or null if there is no open work.</param>
public record Mismatch(MismatchKind Kind, string Key, string Detail, string? SyncState);

public record ReconciliationReport(DateTimeOffset CreatedAt, IReadOnlyList<Mismatch> Mismatches);

public record SystemsSnapshot(
    IReadOnlyList<Order> ShopOrders, IReadOnlyList<ErpOrder> ErpOrders,
    IReadOnlyList<ShopProduct> ShopProducts, IReadOnlyList<ItemSnapshot> ErpItems,
    IReadOnlyDictionary<string, string> OpenWork);

/// <summary>
/// Compares the two systems directly instead of trusting our own tables. It reports and never
/// repairs: which side is right is a business decision.
/// </summary>
public class Reconciler(IShopClient shop, IErpClient erp, Outbox outbox, NpgsqlDataSource db, SyncOptions options)
{
    public async Task<ReconciliationReport> RunAsync(CancellationToken ct)
    {
        var mismatches = Compare(await ReadAsync(ct));
        if (mismatches.Count > 0)
        {
            // The systems are read one after the other while work goes on, so the first pass also
            // sees changes that are just in transit. Only what is still wrong later is reported.
            await Task.Delay(options.ReconcileConfirmDelay, ct);
            var firstPass = mismatches.Select(m => (m.Kind, m.Key)).ToHashSet();
            mismatches = Compare(await ReadAsync(ct)).Where(m => firstPass.Contains((m.Kind, m.Key))).ToList();
        }

        var report = new ReconciliationReport(DateTimeOffset.UtcNow, mismatches);
        await using var connection = await db.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(
            "insert into reconciliation_report (created_at, mismatches) values (@CreatedAt, @json::jsonb)",
            new { report.CreatedAt, json = JsonSerializer.Serialize(mismatches) });
        return report;
    }

    public static List<Mismatch> Compare(SystemsSnapshot s)
    {
        var result = new List<Mismatch>();
        void Add(MismatchKind kind, string prefix, string key, string detail) =>
            result.Add(new Mismatch(kind, key, detail, s.OpenWork.GetValueOrDefault($"{prefix}:{key}")));

        // ERP orders without an external id were typed in by hand and are none of our business.
        var erpOrders = s.ErpOrders.Where(o => o.ExternalId is not null).ToLookup(o => o.ExternalId!);
        foreach (var order in s.ShopOrders)
        {
            var matches = erpOrders[order.ExternalId].ToList();
            if (matches.Count == 0)
                Add(MismatchKind.OrderMissingInErp, "order", order.ExternalId, "The shop has this order, the ERP does not.");
            else if (matches.Count > 1)
                Add(MismatchKind.OrderDuplicatedInErp, "order", order.ExternalId, $"ERP documents: {string.Join(", ", matches.Select(m => m.DocumentNo))}.");
            else if (matches[0].Total != order.Total)
                Add(MismatchKind.OrderTotalDiffers, "order", order.ExternalId, FormattableString.Invariant($"Shop {order.Total}, ERP {matches[0].Total}."));
        }

        var shopIds = s.ShopOrders.Select(o => o.ExternalId).ToHashSet();
        foreach (var unknown in erpOrders.Where(o => !shopIds.Contains(o.Key)))
            Add(MismatchKind.OrderUnknownInShop, "order", unknown.Key, "The ERP names this shop order, the shop does not know it.");

        var products = s.ShopProducts.ToDictionary(p => p.Sku);
        foreach (var item in s.ErpItems)
        {
            if (!products.TryGetValue(item.Sku, out var product))
            {
                Add(MismatchKind.ItemMissingInShop, "item", item.Sku, "The ERP has this item, the shop does not.");
                continue;
            }
            if (product.Stock != item.Stock)
                Add(MismatchKind.StockDiffers, "item", item.Sku, $"Shop {product.Stock}, ERP {item.Stock}.");
            if (product.Price != item.Price)
                Add(MismatchKind.PriceDiffers, "item", item.Sku, FormattableString.Invariant($"Shop {product.Price}, ERP {item.Price}."));
        }
        return result;
    }

    private async Task<SystemsSnapshot> ReadAsync(CancellationToken ct)
    {
        var openWork = await outbox.GetOpenWorkAsync(ct);
        var erpOrders = await erp.GetOrdersAsync(ct);
        var erpItems = await erp.GetItemsAsync(ct);

        var shopOrders = new List<Order>();
        string? cursor = null;
        while (true)
        {
            var page = await shop.GetOrdersAsync(cursor, ct);
            shopOrders.AddRange(page.Items);
            if (page.Items.Count == 0 || page.NextCursor is null) break;
            cursor = page.NextCursor;
        }
        return new SystemsSnapshot(shopOrders, erpOrders, await shop.GetProductsAsync(ct), erpItems, openWork);
    }
}
