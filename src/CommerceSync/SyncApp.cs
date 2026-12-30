using System.Text.Json.Serialization;
using CommerceSync.Adapters;
using CommerceSync.Storage;
using CommerceSync.Sync;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CommerceSync;

public static class SyncApp
{
    public static WebApplication Create(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        builder.Services.AddOptions<SyncOptions>().BindConfiguration("Sync").ValidateDataAnnotations().ValidateOnStart();
        builder.Services.AddSingleton(s => s.GetRequiredService<IOptions<SyncOptions>>().Value);
        builder.Services.AddSingleton(s => NpgsqlDataSource.Create(s.GetRequiredService<SyncOptions>().Database));

        AddClient<IErpClient, HttpErpClient>(builder.Services, o => o.ErpUrl!);
        AddClient<IShopClient, HttpShopClient>(builder.Services, o => o.ShopUrl!);

        builder.Services.AddSingleton<ImportStore>();
        builder.Services.AddSingleton<Outbox>();
        builder.Services.AddSingleton(s =>
        {
            var options = s.GetRequiredService<SyncOptions>();
            return new RetryPolicy(options.MaxAttempts, options.RetryBaseDelay, options.RetryMaxDelay);
        });
        builder.Services.AddSingleton<Importer>();
        builder.Services.AddSingleton<Dispatcher>();
        builder.Services.AddSingleton<Reconciler>();
        builder.Services.AddHostedService<SchemaSetup>();
        builder.Services.AddHostedService<ImportLoops>();
        builder.Services.AddHostedService<DispatchLoops>();
        builder.Services.AddHostedService<ReconcileLoop>();

        var app = builder.Build();
        app.MapGet("/health", () => "ok");
        app.MapGet("/status", (Outbox outbox, CancellationToken ct) => outbox.CountByStatusAsync(ct));
        app.MapGet("/dead-letters", (Outbox outbox, CancellationToken ct) => outbox.GetDeadLettersAsync(ct));
        app.MapPost("/dead-letters/replay", async (Outbox outbox, CancellationToken ct) =>
            new { Replayed = await outbox.ReplayAsync(null, ct) });
        app.MapPost("/dead-letters/{id:long}/replay", async (long id, Outbox outbox, CancellationToken ct) =>
            await outbox.ReplayAsync(id, ct) == 1 ? Results.Accepted() : Results.NotFound());
        app.MapPost("/reconciliations", (Reconciler reconciler, CancellationToken ct) => reconciler.RunAsync(ct));
        return app;
    }

    // The clients live as long as the process, so the handler renews its connections itself to follow DNS changes.
    private static void AddClient<TInterface, TClient>(IServiceCollection services, Func<SyncOptions, Uri> url)
        where TInterface : class where TClient : class, TInterface =>
        services.AddSingleton<TInterface>(s =>
        {
            var options = s.GetRequiredService<SyncOptions>();
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                BaseAddress = url(options),
                Timeout = options.HttpTimeout
            };
            return ActivatorUtilities.CreateInstance<TClient>(s, http);
        });

    /// <summary>Hosted services start in order, so the tables exist before any loop runs.</summary>
    private class SchemaSetup(NpgsqlDataSource db) : IHostedService
    {
        public Task StartAsync(CancellationToken ct) => Database.CreateSchemaAsync(db, ct);
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
