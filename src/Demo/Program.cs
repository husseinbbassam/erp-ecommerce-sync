using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

// Plays a short working day against the running systems and checks the outcome.
// The exit code is 0 only if every check passed.

var erp = Connect("ERP_URL", "http://localhost:47180");
var shop = Connect("SHOP_URL", "http://localhost:47181");
var sync = Connect("SYNC_URL", "http://localhost:47182");
var failures = 0;

Step("1. The ERP gets three items; stock and prices appear in the shop");
await SetErpItem("MUG-01", 500, 9.50m);
await SetErpItem("TEA-02", 500, 4.20m);
await SetErpItem("POT-03", 500, 24.90m);
await Check("the shop shows all three items", async () => (await Products()).Count == 3);

Step("2. 40 orders arrive while the ERP is slow, limited to 25 requests/s and failing 20% of calls");
await SetFaults(new { latencyMs = 50, errorRate = 0.2, rateLimitPerSecond = 25 });
var watch = Stopwatch.StartNew();
for (var i = 0; i < 40; i++) await PlaceOrder(i % 2 == 0 ? "MUG-01" : "TEA-02");
await Check("all 40 orders are in the ERP exactly once", async () => await EachOrderOnce(40));
Console.WriteLine($"   took {watch.Elapsed.TotalSeconds:0.0}s");

Step("3. The ERP saves the next 3 orders but never answers");
await SetFaults(new { hangAfterCommitNext = 3 });
for (var i = 0; i < 3; i++) await PlaceOrder("POT-03");
await Check("the ERP has each of them exactly once", async () => await EachOrderOnce(43));

Step("4. An order contains an item the ERP does not know");
await PlaceOrder("CUP-04");
await Check("it is dead-lettered with the reason", async () =>
    (await sync.GetStringAsync("dead-letters")).Contains("CUP-04 does not exist"));
Console.WriteLine($"   {await sync.GetStringAsync("dead-letters")}");
await SetErpItem("CUP-04", 50, 6.00m);
await sync.PostAsync("dead-letters/replay", null);
await Check("after creating the item and replaying, the ERP has the order", async () => await EachOrderOnce(44));

Step("5. A price changes in the ERP");
await SetErpItem("TEA-02", 300, 3.90m);
await Check("the shop shows the new price", async () =>
    (await Products()).Any(p => p.GetProperty("sku").GetString() == "TEA-02" && p.GetProperty("price").GetDecimal() == 3.90m));

Step("6. Reconciliation");
await Check("both systems agree", async () => (await Reconcile()).Count == 0);
await shop.PutAsJsonAsync("products/MUG-01", new { available = 999, price = 1.00m });
Console.WriteLine("   somebody edits MUG-01 directly in the shop");
var mismatches = await Reconcile();
foreach (var m in mismatches) Console.WriteLine($"   {m.GetProperty("kind").GetString()} {m.GetProperty("key").GetString()}: {m.GetProperty("detail").GetString()}");
await Check("the report shows the wrong stock and the wrong price", () => Task.FromResult(mismatches.Count == 2));

Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} checks FAILED.");
return failures == 0 ? 0 : 1;

HttpClient Connect(string variable, string fallback) =>
    new() { BaseAddress = new Uri(Environment.GetEnvironmentVariable(variable) ?? fallback) };

void Step(string title) => Console.WriteLine($"\n{title}");

async Task Check(string what, Func<Task<bool>> condition)
{
    var limit = Stopwatch.StartNew();
    bool ok;
    while (!(ok = await condition()) && limit.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(250);
    Console.WriteLine($"   [{(ok ? "ok" : "FAILED")}] {what}");
    if (!ok) failures++;
}

async Task SetErpItem(string itemNo, int quantity, decimal price) =>
    (await erp.PutAsJsonAsync($"items/{itemNo}", new { quantityOnHand = quantity, unitPrice = price })).EnsureSuccessStatusCode();

async Task SetFaults(object faults) => (await erp.PutAsJsonAsync("faults", faults)).EnsureSuccessStatusCode();

async Task<string> PlaceOrder(string sku)
{
    var price = (await Products()).Where(p => p.GetProperty("sku").GetString() == sku)
        .Select(p => p.GetProperty("price").GetDecimal()).FirstOrDefault(6.00m);
    var response = await shop.PostAsJsonAsync("orders", new { currency = "EUR", lines = new[] { new { sku, quantity = 1, price } } });
    return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
}

async Task<List<JsonElement>> Products() => (await shop.GetFromJsonAsync<List<JsonElement>>("products"))!;

async Task<bool> EachOrderOnce(int expected)
{
    // The demo reads through the same unreliable API, so a failed read just means "ask again".
    using var response = await erp.GetAsync("orders");
    if (!response.IsSuccessStatusCode) return false;
    var references = (await response.Content.ReadFromJsonAsync<List<JsonElement>>())!
        .Select(o => o.GetProperty("externalReference").GetString()).ToList();
    return references.Count == expected && references.Distinct().Count() == expected;
}

async Task<List<JsonElement>> Reconcile()
{
    var response = await sync.PostAsync("reconciliations", null);
    return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mismatches").EnumerateArray().ToList();
}
