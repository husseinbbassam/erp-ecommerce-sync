using System.Text.Json;
using Dapper;
using Npgsql;

namespace CommerceSync.Storage;

public static class MessageType
{
    public const string CreateOrder = "create-order";
    public const string PushItem = "push-item";
}

public record OutboxMessage(
    long Id, string Type, string PartitionKey, string IdempotencyKey, string Payload, int Attempts, int AttemptLimit, Guid LeaseId)
{
    public T Read<T>() => JsonSerializer.Deserialize<T>(Payload)!;
}

public record DeadLetter(long Id, string Type, string IdempotencyKey, int Attempts, string? LastError, DateTime CreatedAt);

/// <summary>All state changes of an outbox message. Times come from the database clock only.</summary>
public class Outbox(NpgsqlDataSource db, SyncOptions options)
{
    /// <summary>
    /// Takes the next due message, or one whose worker disappeared. The attempt is counted here,
    /// before the call, so a message that crashes the process still runs out of attempts.
    /// </summary>
    public async Task<OutboxMessage?> ClaimAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        try
        {
            return await connection.QuerySingleOrDefaultAsync<OutboxMessage>(
                """
                update outbox
                set status = 'in_flight', attempts = attempts + 1, lease_id = gen_random_uuid(), lease_until = now() + @Lease
                where id = (
                    select o.id from outbox o
                    where ((o.status = 'pending' and o.next_attempt_at <= now())
                        or (o.status = 'in_flight' and o.lease_until < now()))
                      and not exists (
                        select 1 from outbox other
                        where other.partition_key = o.partition_key and other.id <> o.id
                          and (other.status = 'in_flight' or (other.status = 'pending' and other.id < o.id)))
                    order by o.next_attempt_at, o.id
                    limit 1
                    for update skip locked)
                returning id, type, partition_key as PartitionKey, idempotency_key as IdempotencyKey, payload::text as Payload,
                          attempts, attempt_limit as AttemptLimit, lease_id as LeaseId
                """,
                new { options.Lease });
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Another worker took a message with the same key at the same instant. Try again later.
            return null;
        }
    }

    public Task CompleteOrderAsync(OutboxMessage message, string externalId, string documentNo, CancellationToken ct) =>
        CompleteAsync(message, "update imported_order set erp_document_no = @documentNo where external_id = @externalId",
            new { externalId, documentNo }, ct);

    public Task CompleteItemAsync(OutboxMessage message, ItemSnapshot item, CancellationToken ct) =>
        CompleteAsync(message,
            """
            insert into pushed_item (sku, version) values (@Sku, @Version)
            on conflict (sku) do update set version = greatest(pushed_item.version, excluded.version)
            """,
            new { item.Sku, item.Version }, ct);

    public async Task<long> GetPushedVersionAsync(string sku, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<long>("select version from pushed_item where sku = @sku", new { sku });
    }

    private async Task CompleteAsync(OutboxMessage message, string resultSql, object result, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(resultSql, result, transaction);
        await connection.ExecuteAsync(
            """
            update outbox set status = 'done', completed_at = now(), last_error = null, lease_id = null, lease_until = null
            where id = @Id and lease_id = @LeaseId
            """,
            new { message.Id, message.LeaseId }, transaction);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Schedules another attempt. A throttled attempt is given back: the message did nothing wrong.</summary>
    public Task RetryAsync(OutboxMessage message, TimeSpan delay, string error, bool refundAttempt, CancellationToken ct) =>
        ReleaseAsync(message,
            """
            update outbox
            set status = 'pending', next_attempt_at = now() + @delay, last_error = @error,
                attempt_limit = attempt_limit + @refund, lease_id = null, lease_until = null
            where id = @Id and lease_id = @LeaseId
            """,
            new { message.Id, message.LeaseId, delay, error, refund = refundAttempt ? 1 : 0 }, ct);

    public Task DeadLetterAsync(OutboxMessage message, string error, CancellationToken ct) =>
        ReleaseAsync(message,
            """
            update outbox set status = 'dead', last_error = @error, lease_id = null, lease_until = null
            where id = @Id and lease_id = @LeaseId
            """,
            new { message.Id, message.LeaseId, error }, ct);

    // Every release checks lease_id: a worker that was too slow no longer owns the row and changes nothing.
    private async Task ReleaseAsync(OutboxMessage message, string sql, object parameters, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(sql, parameters);
    }

    public async Task<IReadOnlyList<DeadLetter>> GetDeadLettersAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        return (await connection.QueryAsync<DeadLetter>(
            """
            select id, type, idempotency_key as IdempotencyKey, attempts, last_error as LastError, created_at as CreatedAt
            from outbox where status = 'dead' order by id
            """)).AsList();
    }

    /// <summary>
    /// Puts dead messages back in the queue with a fresh set of attempts; null means all of them.
    /// The idempotency key stays the same and the attempt counter keeps growing, so the sender
    /// still knows that this message may already have arrived.
    /// </summary>
    public async Task<int> ReplayAsync(long? id, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        return await connection.ExecuteAsync(
            """
            update outbox set status = 'pending', next_attempt_at = now(), attempt_limit = attempts + @MaxAttempts
            where status = 'dead' and (@id::bigint is null or id = @id)
            """,
            new { id, options.MaxAttempts });
    }

    public async Task<IReadOnlyDictionary<string, long>> CountByStatusAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        var rows = await connection.QueryAsync<(string Status, long Count)>("select status, count(*) from outbox group by status");
        return rows.ToDictionary(r => r.Status, r => r.Count);
    }

    /// <summary>For each order or item with unfinished work: what state that work is in.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetOpenWorkAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        var rows = await connection.QueryAsync<(string Key, string State)>(
            """
            select distinct on (partition_key) partition_key, status || coalesce(': ' || last_error, '')
            from outbox where status in ('pending', 'in_flight', 'dead') order by partition_key, id desc
            """);
        return rows.ToDictionary(r => r.Key, r => r.State);
    }
}
