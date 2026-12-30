namespace FakeShop;

public record ShopLine(string Sku, int Quantity, decimal Price);

public record PlaceOrderRequest(string Currency, List<ShopLine> Lines);

public record ShopOrder(long Sequence, string Id, string Currency, List<ShopLine> Lines, decimal Total);

public record ShopProduct(string Sku, int Available, decimal Price);

public record SetProductRequest(int Available, decimal Price);

public class ShopState
{
    private readonly Lock _lock = new();
    private readonly List<ShopOrder> _orders = [];
    private readonly Dictionary<string, ShopProduct> _products = [];
    private int _failNextUpdates;

    public ShopOrder PlaceOrder(PlaceOrderRequest request)
    {
        lock (_lock)
        {
            var sequence = _orders.Count + 1;
            var order = new ShopOrder(sequence, $"WEB-{1000 + sequence}", request.Currency, request.Lines,
                request.Lines.Sum(l => l.Quantity * l.Price));
            _orders.Add(order);
            foreach (var line in request.Lines)
            {
                if (_products.TryGetValue(line.Sku, out var product))
                    _products[line.Sku] = product with { Available = product.Available - line.Quantity };
            }
            return order;
        }
    }

    public List<ShopOrder> OrdersAfter(long sequence, int limit = int.MaxValue)
    {
        lock (_lock)
            return _orders.Where(o => o.Sequence > sequence).Take(limit).ToList();
    }

    public List<ShopProduct> Products()
    {
        lock (_lock)
            return _products.Values.OrderBy(p => p.Sku, StringComparer.Ordinal).ToList();
    }

    public ShopProduct SetProduct(string sku, SetProductRequest request)
    {
        lock (_lock)
            return _products[sku] = new ShopProduct(sku, request.Available, request.Price);
    }

    public void FailNextUpdates(int count)
    {
        lock (_lock)
            _failNextUpdates = count;
    }

    public bool ShouldFailUpdate()
    {
        lock (_lock)
        {
            if (_failNextUpdates == 0) return false;
            _failNextUpdates--;
            return true;
        }
    }
}

/// <summary>A stand-in web shop. It sells products and accepts absolute stock and price values.</summary>
public static class FakeShopApp
{
    public static WebApplication Create(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton<ShopState>();
        var app = builder.Build();

        app.MapGet("/health", () => "ok");
        app.MapPost("/orders", (PlaceOrderRequest request, ShopState shop) => shop.PlaceOrder(request));
        app.MapGet("/orders", (long after, int limit, ShopState shop) => shop.OrdersAfter(after, limit));
        app.MapGet("/products", (ShopState shop) => shop.Products());
        app.MapPut("/products/{sku}", (string sku, SetProductRequest request, ShopState shop) =>
            shop.ShouldFailUpdate()
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(shop.SetProduct(sku, request)));

        return app;
    }
}
