using System.Globalization;

namespace CommerceSync.Adapters;

/// <summary>Talks to the web shop and translates its field names.</summary>
public class HttpShopClient(HttpClient http) : IShopClient
{
    private const int PageSize = 100;

    private record LineDto(string Sku, int Quantity, decimal Price);
    private record OrderDto(long Sequence, string Id, string Currency, List<LineDto> Lines, decimal Total);
    private record ProductDto(string Sku, int Available, decimal Price);
    private record SetProductDto(int Available, decimal Price);

    public async Task<Page<Order>> GetOrdersAsync(string? cursor, CancellationToken ct)
    {
        var orders = await http.GetAsync<List<OrderDto>>($"orders?after={cursor ?? "0"}&limit={PageSize}", ct);
        var next = orders.Count == 0 ? null : orders[^1].Sequence.ToString(CultureInfo.InvariantCulture);
        return new Page<Order>(orders.ConvertAll(ToOrder), next);
    }

    public async Task<IReadOnlyList<ShopProduct>> GetProductsAsync(CancellationToken ct) =>
        (await http.GetAsync<List<ProductDto>>("products", ct)).ConvertAll(p => new ShopProduct(p.Sku, p.Available, p.Price));

    public Task SetStockAndPriceAsync(ItemSnapshot item, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"products/{Uri.EscapeDataString(item.Sku)}")
        {
            Content = JsonContent.Create(new SetProductDto(item.Stock, item.Price))
        };
        return http.SendAsync<ProductDto>(request, ct);
    }

    private static Order ToOrder(OrderDto o) =>
        new(o.Id, o.Currency, o.Lines.ConvertAll(l => new OrderLine(l.Sku, l.Quantity, l.Price)), o.Total);
}
