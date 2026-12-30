using System.Text.Json;
using Dapper;
using Npgsql;

namespace CommerceSync.Storage;

/// <summary>
/// Writes what was read from a feed. Business row, outbox message and cursor are saved in one
/// transaction, so there is no moment where one exists without the others.
/// </summary>
public class ImportStore(NpgsqlDataSource db, SyncOptions options)
{
    public const string OrdersFeed = "shop-orders";
    public const string ItemsFeed = "erp-items";

    public async Task<string?> GetCursorAsync(string feed, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string>(
            "select position from sync_cursor where feed = @feed", new { feed });
    }

    /// <summary>Returns how many orders were new.</summary>
    public async Task<int> SaveOrdersAsync(Page<Order> page, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var added = 0;
        foreach (var order in page.Items)
        {
            var isNew = await connection.ExecuteAsync(
                "insert into imported_order (external_id) values (@ExternalId) on conflict do nothing",
                new { order.ExternalId }, transaction);
            if (isNew == 0) continue;

            await EnqueueAsync(connection, transaction, MessageType.CreateOrder, $"order:{order.ExternalId}", $"order:{order.ExternalId}", order);
            added++;
        }

        await SaveCursorAsync(connection, transaction, OrdersFeed, page.NextCursor);
        await transaction.CommitAsync(ct);
        return added;
    }

    /// <summary>Returns how many item changes were new.</summary>
    public async Task<int> SaveItemChangesAsync(Page<ItemSnapshot> page, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var added = 0;
        foreach (var item in page.Items)
        {
            var key = $"item:{item.Sku}";
            var isNew = await EnqueueAsync(connection, transaction, MessageType.PushItem, key, $"{key}:v{item.Version}", item);
            if (!isNew) continue;
            added++;

            // Values are absolute, so an older unsent change for this item is now pointless.
            await connection.ExecuteAsync(
                """
                update outbox set status = 'superseded', completed_at = now()
                where partition_key = @key and status in ('pending', 'dead') and idempotency_key <> @current
                  and (payload ->> 'Version')::bigint < @Version
                """,
                new { key, current = $"{key}:v{item.Version}", item.Version }, transaction);
        }

        await SaveCursorAsync(connection, transaction, ItemsFeed, page.NextCursor);
        await transaction.CommitAsync(ct);
        return added;
    }

    private async Task<bool> EnqueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string type, string partitionKey, string idempotencyKey, object payload) =>
        await connection.ExecuteAsync(
            """
            insert into outbox (type, partition_key, idempotency_key, payload, attempt_limit)
            values (@type, @partitionKey, @idempotencyKey, @payload::jsonb, @MaxAttempts)
            on conflict (idempotency_key) do nothing
            """,
            new { type, partitionKey, idempotencyKey, payload = JsonSerializer.Serialize(payload), options.MaxAttempts },
            transaction) == 1;

    private static async Task SaveCursorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string feed, string? position)
    {
        if (position is null) return;
        await connection.ExecuteAsync(
            """
            insert into sync_cursor (feed, position) values (@feed, @position)
            on conflict (feed) do update set position = excluded.position
            """,
            new { feed, position }, transaction);
    }
}
