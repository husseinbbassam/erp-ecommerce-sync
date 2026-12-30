using System.Globalization;

namespace FakeErp;

/// <summary>A stand-in ERP with its own field names and its own bad habits.</summary>
public static class FakeErpApp
{
    public static WebApplication Create(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton<ErpState>();
        builder.Services.AddSingleton<Faults>();
        var app = builder.Build();

        app.MapGet("/health", () => "ok");
        app.MapGet("/faults", (Faults faults) => faults.Settings);
        app.MapPut("/faults", (FaultSettings settings, Faults faults) => faults.Settings = settings);

        // Used by the demo and tests to change master data, so faults do not apply.
        app.MapPut("/items/{itemNo}", (string itemNo, SetItemRequest request, ErpState erp) => erp.SetItem(itemNo, request));

        var api = app.MapGroup("").AddEndpointFilter(ApplyFaults);

        api.MapPost("/orders", async (CreateOrderRequest request, HttpContext http, ErpState erp, Faults faults) =>
        {
            var key = faults.Settings.IgnoreIdempotencyKeys ? null : http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            try
            {
                var order = erp.CreateOrder(request, key);
                if (faults.ShouldHangAfterCommit())
                    await Task.Delay(TimeSpan.FromMinutes(2), http.RequestAborted);
                return Results.Ok(order);
            }
            catch (ErpValidationException e)
            {
                return Results.Text(e.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        api.MapGet("/orders", (string? externalReference, ErpState erp) => erp.Orders(externalReference));
        api.MapGet("/items", (ErpState erp) => erp.ItemsChangedAfter(0));
        api.MapGet("/items/changes", (long after, int limit, ErpState erp) => erp.ItemsChangedAfter(after, limit));

        return app;
    }

    private static async ValueTask<object?> ApplyFaults(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var faults = http.RequestServices.GetRequiredService<Faults>();

        if (faults.Settings.LatencyMs is > 0 and var latency)
            await Task.Delay(latency, http.RequestAborted);
        if (faults.IsRateLimited())
        {
            http.Response.Headers.RetryAfter = 1.ToString(CultureInfo.InvariantCulture);
            return Results.Text("Rate limit exceeded.", statusCode: StatusCodes.Status429TooManyRequests);
        }
        if (faults.ShouldFail())
            return Results.Text("ERP is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);

        return await next(context);
    }
}
