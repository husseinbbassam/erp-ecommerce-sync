namespace CommerceSync.Sync;

/// <summary>Repeats a step forever. One failure is logged and never ends the loop.</summary>
public abstract class LoopService(ILogger log) : BackgroundService
{
    protected async Task RunLoopAsync(string name, TimeSpan delay, Func<CancellationToken, Task> step, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await step(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("{Loop} failed and will run again: {Error}", name, e.Message);
            }
            await Task.Delay(delay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}

public class ImportLoops(Importer importer, SyncOptions options, ILogger<ImportLoops> log) : LoopService(log)
{
    // Separate loops, so an ERP outage does not stop orders from being accepted.
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        RunLoopAsync("Order import", options.PollInterval, importer.ImportOrdersAsync, ct),
        RunLoopAsync("Item import", options.PollInterval, importer.ImportItemChangesAsync, ct));
}

public class DispatchLoops(Dispatcher dispatcher, SyncOptions options, ILogger<DispatchLoops> log) : LoopService(log)
{
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        Enumerable.Range(1, options.Workers).Select(n =>
            RunLoopAsync($"Worker {n}", options.IdleDelay, DrainAsync, ct)));

    private async Task DrainAsync(CancellationToken ct)
    {
        while (await dispatcher.ProcessNextAsync(ct)) { }
    }
}

public class ReconcileLoop(Reconciler reconciler, SyncOptions options, ILogger<ReconcileLoop> log) : LoopService(log)
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(options.ReconcileInterval, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await RunLoopAsync("Reconciliation", options.ReconcileInterval, async token =>
        {
            var report = await reconciler.RunAsync(token);
            if (report.Mismatches.Count > 0)
                log.LogWarning("Reconciliation found {Count} mismatches", report.Mismatches.Count);
        }, ct);
    }
}
