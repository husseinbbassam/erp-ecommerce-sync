using System.Text.Json;

namespace FakeErp;

public record ErpLine(string ItemNo, int Quantity, decimal UnitPrice);

public record CreateOrderRequest(string ExternalReference, string Currency, List<ErpLine> Lines);

public record ErpOrder(string DocumentNo, string ExternalReference, string Currency, List<ErpLine> Lines, decimal Total);

public record ErpItem(string ItemNo, int QuantityOnHand, decimal UnitPrice, long Version);

public record SetItemRequest(int QuantityOnHand, decimal UnitPrice);

/// <summary>Raised for requests that will never succeed as they are.</summary>
public class ErpValidationException(string message) : Exception(message);

/// <summary>The ERP's "database": in memory, guarded by one lock.</summary>
public class ErpState
{
    private readonly Lock _lock = new();
    private readonly List<ErpOrder> _orders = [];
    private readonly Dictionary<string, (string Body, ErpOrder Order)> _byIdempotencyKey = [];
    private readonly Dictionary<string, ErpItem> _items = [];
    private long _version;

    public ErpOrder CreateOrder(CreateOrderRequest request, string? idempotencyKey)
    {
        var body = JsonSerializer.Serialize(request);
        lock (_lock)
        {
            if (idempotencyKey is not null && _byIdempotencyKey.TryGetValue(idempotencyKey, out var earlier))
            {
                return earlier.Body == body
                    ? earlier.Order
                    : throw new ErpValidationException($"Idempotency key {idempotencyKey} was already used with a different body.");
            }

            if (request.Lines.Count == 0)
                throw new ErpValidationException("An order needs at least one line.");
            foreach (var line in request.Lines)
            {
                if (!_items.ContainsKey(line.ItemNo))
                    throw new ErpValidationException($"Item {line.ItemNo} does not exist.");
            }

            var order = new ErpOrder(
                $"SO-{_orders.Count + 1:D5}", request.ExternalReference, request.Currency, request.Lines,
                request.Lines.Sum(l => l.Quantity * l.UnitPrice));
            _orders.Add(order);
            if (idempotencyKey is not null)
                _byIdempotencyKey[idempotencyKey] = (body, order);

            foreach (var line in request.Lines)
            {
                var item = _items[line.ItemNo];
                _items[line.ItemNo] = item with { QuantityOnHand = item.QuantityOnHand - line.Quantity, Version = ++_version };
            }
            return order;
        }
    }

    public List<ErpOrder> Orders(string? externalReference = null)
    {
        lock (_lock)
            return _orders.Where(o => externalReference is null || o.ExternalReference == externalReference).ToList();
    }

    public ErpItem SetItem(string itemNo, SetItemRequest request)
    {
        lock (_lock)
            return _items[itemNo] = new ErpItem(itemNo, request.QuantityOnHand, request.UnitPrice, ++_version);
    }

    /// <summary>Items changed after the given version, oldest change first. An item appears once, with its latest values.</summary>
    public List<ErpItem> ItemsChangedAfter(long version, int limit = int.MaxValue)
    {
        lock (_lock)
            return _items.Values.Where(i => i.Version > version).OrderBy(i => i.Version).Take(limit).ToList();
    }
}
