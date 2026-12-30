namespace CommerceSync;

// The engine's own vocabulary. Each adapter translates its system's field names to these types.

public record OrderLine(string Sku, int Quantity, decimal UnitPrice);

public record Order(string ExternalId, string Currency, IReadOnlyList<OrderLine> Lines, decimal Total);

public record ErpOrder(string DocumentNo, string? ExternalId, decimal Total);

/// <summary>Stock and price of one item. The version grows with every change in the ERP.</summary>
public record ItemSnapshot(string Sku, int Stock, decimal Price, long Version);

public record ShopProduct(string Sku, int Stock, decimal Price);

/// <summary>One page of a change feed. Pass NextCursor to the next call; null means "nothing new".</summary>
public record Page<T>(IReadOnlyList<T> Items, string? NextCursor);
