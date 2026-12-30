using System.Net;
using CommerceSync;
using CommerceSync.Adapters;

namespace UnitTests;

public class HttpClientTests
{
    private static readonly Order SampleOrder = new("WEB-1", "EUR", [new OrderLine("MUG-01", 2, 9.50m)], 19.00m);

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, FailureKind.Permanent)]
    [InlineData(HttpStatusCode.NotFound, FailureKind.Permanent)]
    [InlineData(HttpStatusCode.UnprocessableEntity, FailureKind.Permanent)]
    [InlineData(HttpStatusCode.TooManyRequests, FailureKind.Throttled)]
    [InlineData(HttpStatusCode.InternalServerError, FailureKind.Transient)]
    [InlineData(HttpStatusCode.ServiceUnavailable, FailureKind.Transient)]
    [InlineData(HttpStatusCode.RequestTimeout, FailureKind.Transient)]
    [InlineData(HttpStatusCode.Unauthorized, FailureKind.Transient)]
    public void Status_codes_are_sorted_by_whether_a_retry_can_help(HttpStatusCode status, FailureKind expected) =>
        Assert.Equal(expected, RemoteCallException.Classify(status));

    [Fact]
    public async Task Order_is_translated_to_the_erp_format_and_carries_its_key()
    {
        var handler = new StubHandler(_ => Json("""{"documentNo":"SO-00001","externalReference":"WEB-1","total":19.00}"""));

        var created = await Erp(handler).CreateOrderAsync(SampleOrder, "order:WEB-1", default);

        Assert.Equal(new ErpOrder("SO-00001", "WEB-1", 19.00m), created);
        Assert.Equal("order:WEB-1", handler.LastRequest!.Headers.GetValues("Idempotency-Key").Single());
        Assert.Equal(
            """{"externalReference":"WEB-1","currency":"EUR","lines":[{"itemNo":"MUG-01","quantity":2,"unitPrice":9.50}]}""",
            handler.LastBody);
    }

    [Fact]
    public async Task Timeout_becomes_a_transient_failure()
    {
        var handler = new StubHandler(async ct => { await Task.Delay(Timeout.Infinite, ct); return Json("{}"); });

        var error = await Assert.ThrowsAsync<RemoteCallException>(() =>
            Erp(handler, TimeSpan.FromMilliseconds(50)).CreateOrderAsync(SampleOrder, "k", default));

        Assert.Equal(FailureKind.Transient, error.Kind);
    }

    [Fact]
    public async Task Our_own_shutdown_is_not_reported_as_a_failure_of_the_other_system()
    {
        using var stopping = new CancellationTokenSource(50);
        var handler = new StubHandler(async ct => { await Task.Delay(Timeout.Infinite, ct); return Json("{}"); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Erp(handler).CreateOrderAsync(SampleOrder, "k", stopping.Token));
    }

    [Fact]
    public async Task Retry_after_header_is_read()
    {
        var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("slow down") };
            response.Headers.Add("Retry-After", "7");
            return Task.FromResult(response);
        });

        var error = await Assert.ThrowsAsync<RemoteCallException>(() => Erp(handler).GetItemsAsync(default));

        Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
    }

    private static HttpErpClient Erp(HttpMessageHandler handler, TimeSpan? timeout = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://erp.test/"), Timeout = timeout ?? TimeSpan.FromSeconds(30) });

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public StubHandler(Func<CancellationToken, HttpResponseMessage> respond) : this(ct => Task.FromResult(respond(ct))) { }

        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return await respond(ct);
        }
    }
}
