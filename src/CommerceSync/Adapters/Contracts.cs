using System.Net;

namespace CommerceSync.Adapters;

public interface IShopClient
{
    Task<Page<Order>> GetOrdersAsync(string? cursor, CancellationToken ct);
    Task<IReadOnlyList<ShopProduct>> GetProductsAsync(CancellationToken ct);
    Task SetStockAndPriceAsync(ItemSnapshot item, CancellationToken ct);
}

public interface IErpClient
{
    Task<Page<ItemSnapshot>> GetItemChangesAsync(string? cursor, CancellationToken ct);
    Task<IReadOnlyList<ItemSnapshot>> GetItemsAsync(CancellationToken ct);
    Task<IReadOnlyList<ErpOrder>> GetOrdersAsync(CancellationToken ct);

    /// <summary>Finds an order by the shop's order number, or returns null.</summary>
    Task<ErpOrder?> FindOrderAsync(string externalId, CancellationToken ct);

    Task<ErpOrder> CreateOrderAsync(Order order, string idempotencyKey, CancellationToken ct);
}

public enum FailureKind
{
    /// <summary>May work later: timeouts, connection problems, 5xx. The call may even have succeeded.</summary>
    Transient,

    /// <summary>The other system asked us to slow down.</summary>
    Throttled,

    /// <summary>The request itself is wrong. Sending it again cannot help.</summary>
    Permanent
}

public class RemoteCallException(FailureKind kind, string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public FailureKind Kind { get; } = kind;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    public static FailureKind Classify(HttpStatusCode status) => status switch
    {
        HttpStatusCode.TooManyRequests => FailureKind.Throttled,
        // A wrong or expired credential is our configuration problem, not a problem of this message.
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout => FailureKind.Transient,
        >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => FailureKind.Permanent,
        _ => FailureKind.Transient
    };
}
