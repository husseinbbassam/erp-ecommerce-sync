using CommerceSync.Adapters;
using CommerceSync.Storage;

namespace CommerceSync.Sync;

/// <summary>Reads both change feeds into the outbox. It never calls the receiving system.</summary>
public class Importer(IShopClient shop, IErpClient erp, ImportStore store)
{
    public Task<int> ImportOrdersAsync(CancellationToken ct) =>
        DrainAsync(ImportStore.OrdersFeed, shop.GetOrdersAsync, store.SaveOrdersAsync, ct);

    public Task<int> ImportItemChangesAsync(CancellationToken ct) =>
        DrainAsync(ImportStore.ItemsFeed, erp.GetItemChangesAsync, store.SaveItemChangesAsync, ct);

    private async Task<int> DrainAsync<T>(string feed,
        Func<string?, CancellationToken, Task<Page<T>>> read, Func<Page<T>, CancellationToken, Task<int>> save, CancellationToken ct)
    {
        var added = 0;
        var cursor = await store.GetCursorAsync(feed, ct);
        while (true)
        {
            var page = await read(cursor, ct);
            if (page.Items.Count == 0) return added;
            added += await save(page, ct);
            if (page.NextCursor is null || page.NextCursor == cursor) return added;
            cursor = page.NextCursor;
        }
    }
}
