using Dapper;
using Npgsql;

namespace CommerceSync.Storage;

public static class Database
{
    /// <summary>Creates missing tables. The advisory lock keeps two starting instances from colliding.</summary>
    public static async Task CreateSchemaAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        using var reader = new StreamReader(typeof(Database).Assembly.GetManifestResourceStream("schema.sql")!);
        var schema = await reader.ReadToEndAsync(ct);

        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync("select pg_advisory_xact_lock(727001)", transaction: transaction);
        await connection.ExecuteAsync(schema, transaction: transaction);
        await transaction.CommitAsync(ct);
    }
}
