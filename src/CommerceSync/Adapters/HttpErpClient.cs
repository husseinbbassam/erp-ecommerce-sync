using System.Globalization;

namespace CommerceSync.Adapters;

/// <summary>Talks to the ERP and translates its field names.</summary>
public class HttpErpClient(HttpClient http) : IErpClient
{
    private const int PageSize = 100;

    private record LineDto(string ItemNo, int Quantity, decimal UnitPrice);
    private record NewOrderDto(string ExternalReference, string Currency, IEnumerable<LineDto> Lines);
    private record OrderDto(string DocumentNo, string? ExternalReference, decimal Total);
    private record ItemDto(string ItemNo, int QuantityOnHand, decimal UnitPrice, long Version);

    public async Task<Page<ItemSnapshot>> GetItemChangesAsync(string? cursor, CancellationToken ct)
    {
        var items = await http.GetAsync<List<ItemDto>>($"items/changes?after={cursor ?? "0"}&limit={PageSize}", ct);
        var next = items.Count == 0 ? null : items[^1].Version.ToString(CultureInfo.InvariantCulture);
        return new Page<ItemSnapshot>(items.ConvertAll(ToSnapshot), next);
    }

    public async Task<IReadOnlyList<ItemSnapshot>> GetItemsAsync(CancellationToken ct) =>
        (await http.GetAsync<List<ItemDto>>("items", ct)).ConvertAll(ToSnapshot);

    public async Task<IReadOnlyList<ErpOrder>> GetOrdersAsync(CancellationToken ct) =>
        (await http.GetAsync<List<OrderDto>>("orders", ct)).ConvertAll(ToOrder);

    public async Task<ErpOrder?> FindOrderAsync(string externalId, CancellationToken ct)
    {
        var url = $"orders?externalReference={Uri.EscapeDataString(externalId)}";
        return (await http.GetAsync<List<OrderDto>>(url, ct)).ConvertAll(ToOrder).FirstOrDefault();
    }

    public async Task<ErpOrder> CreateOrderAsync(Order order, string idempotencyKey, CancellationToken ct)
    {
        var body = new NewOrderDto(order.ExternalId, order.Currency,
            order.Lines.Select(l => new LineDto(l.Sku, l.Quantity, l.UnitPrice)));
        var request = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return ToOrder(await http.SendAsync<OrderDto>(request, ct));
    }

    private static ItemSnapshot ToSnapshot(ItemDto i) => new(i.ItemNo, i.QuantityOnHand, i.UnitPrice, i.Version);
    private static ErpOrder ToOrder(OrderDto o) => new(o.DocumentNo, o.ExternalReference, o.Total);
}
