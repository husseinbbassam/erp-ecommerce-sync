using System.Diagnostics;
using CommerceSync;
using CommerceSync.Adapters;
using CommerceSync.Storage;
using CommerceSync.Sync;
using Dapper;
using FakeErp;
using FakeShop;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace IntegrationTests;

/// <summary>
/// One test's private world: a fake ERP and a fake shop on real HTTP ports, and an empty
/// database. All tests share one PostgreSQL container, which Testcontainers removes at the end.
/// </summary>
public sealed class TestSystem : IAsyncDisposable
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Postgres = new(async () =>
    {
        var container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await container.StartAsync();
        return container;
    });

    private readonly WebApplication _erpApp;
    private readonly WebApplication _shopApp;

    public ErpState Erp { get; }
    public Faults ErpFaults { get; }
    public ShopState Shop { get; }
    public SyncOptions Options { get; }
    public NpgsqlDataSource Db { get; }

    private TestSystem(WebApplication erpApp, WebApplication shopApp, string database)
    {
        (_erpApp, _shopApp) = (erpApp, shopApp);
        Erp = erpApp.Services.GetRequiredService<ErpState>();
        ErpFaults = erpApp.Services.GetRequiredService<Faults>();
        Shop = shopApp.Services.GetRequiredService<ShopState>();
        Db = NpgsqlDataSource.Create(database);
        Options = new SyncOptions
        {
            Database = database,
            ErpUrl = new Uri(erpApp.Urls.Single()),
            ShopUrl = new Uri(shopApp.Urls.Single()),
            HttpTimeout = TimeSpan.FromSeconds(5),
            RetryBaseDelay = TimeSpan.FromMilliseconds(5),
            ReconcileConfirmDelay = TimeSpan.FromMilliseconds(50)
        };
    }

    public static async Task<TestSystem> StartAsync()
    {
        var server = (await Postgres.Value).GetConnectionString();
        var name = $"test_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(server))
            await admin.ExecuteAsync($"create database {name}");
        // Small pools, because every test has its own database on one shared server.
        var database = new NpgsqlConnectionStringBuilder(server) { Database = name, MaxPoolSize = 15 }.ConnectionString;

        string[] anyPort = ["--urls", "http://127.0.0.1:0"];
        var erp = FakeErpApp.Create(anyPort);
        var shop = FakeShopApp.Create(anyPort);
        await Task.WhenAll(erp.StartAsync(), shop.StartAsync());

        var system = new TestSystem(erp, shop, database);
        await Database.CreateSchemaAsync(system.Db, default);
        system.Erp.SetItem("MUG-01", new SetItemRequest(100, 9.50m));
        return system;
    }

    /// <summary>A sync instance without background loops, so each test decides what happens when.</summary>
    public SyncNode CreateNode()
    {
        var erp = new HttpErpClient(Http(Options.ErpUrl!));
        var shop = new HttpShopClient(Http(Options.ShopUrl!));
        var store = new ImportStore(Db, Options);
        var outbox = new Outbox(Db, Options);
        var policy = new RetryPolicy(Options.MaxAttempts, Options.RetryBaseDelay, Options.RetryMaxDelay);
        return new SyncNode(erp, shop, store, outbox, new Importer(shop, erp, store),
            new Dispatcher(outbox, erp, shop, policy, NullLogger<Dispatcher>.Instance),
            new Reconciler(shop, erp, outbox, Db, Options));

        HttpClient Http(Uri url) => new() { BaseAddress = url, Timeout = Options.HttpTimeout };
    }

    public FakeShop.ShopOrder PlaceOrder(string sku = "MUG-01", int quantity = 1) =>
        Shop.PlaceOrder(new PlaceOrderRequest("EUR", [new ShopLine(sku, quantity, 9.50m)]));

    /// <summary>All statuses of the outbox messages for one order or item, oldest first.</summary>
    public async Task<string[]> StatusesAsync(string partitionKey)
    {
        await using var connection = await Db.OpenConnectionAsync();
        return (await connection.QueryAsync<string>(
            "select status from outbox where partition_key = @partitionKey order by id", new { partitionKey })).ToArray();
    }

    public async Task<int> AttemptsAsync(string partitionKey)
    {
        await using var connection = await Db.OpenConnectionAsync();
        return await connection.QuerySingleAsync<int>(
            "select attempts from outbox where partition_key = @partitionKey", new { partitionKey });
    }

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException($"Waited too long for {what}.");
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _erpApp.DisposeAsync();
        await _shopApp.DisposeAsync();
        await Db.DisposeAsync();
    }
}

public record SyncNode(IErpClient Erp, IShopClient Shop, ImportStore Store, Outbox Outbox,
    Importer Importer, Dispatcher Dispatcher, Reconciler Reconciler)
{
    /// <summary>Sends until nothing is pending or in flight. Dead letters stay where they are.</summary>
    public Task DrainAsync(int workers = 1) =>
        Task.WhenAll(Enumerable.Range(0, workers).Select(_ => TestSystem.WaitUntilAsync(async () =>
        {
            while (await Dispatcher.ProcessNextAsync(default)) { }
            var counts = await Outbox.CountByStatusAsync(default);
            return !counts.ContainsKey("pending") && !counts.ContainsKey("in_flight");
        }, "the outbox to drain")));
}
