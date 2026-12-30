namespace CommerceSync.Adapters;

/// <summary>
/// Sends one request and turns every failure into a RemoteCallException. It never retries:
/// retries belong to the outbox, where they survive a restart and are counted once.
/// </summary>
internal static class HttpCalls
{
    public static async Task<T> SendAsync<T>(this HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                throw new RemoteCallException(
                    RemoteCallException.Classify(response.StatusCode),
                    $"{request.Method} {request.RequestUri} returned {(int)response.StatusCode}: {body[..Math.Min(body.Length, 500)]}",
                    RetryAfter(response));
            }
            return await response.Content.ReadFromJsonAsync<T>(ct)
                ?? throw new RemoteCallException(FailureKind.Transient, $"{request.Method} {request.RequestUri} returned an empty body.");
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new RemoteCallException(FailureKind.Transient, $"{request.Method} {request.RequestUri} timed out.", inner: e);
        }
        catch (HttpRequestException e)
        {
            throw new RemoteCallException(FailureKind.Transient, $"{request.Method} {request.RequestUri} failed: {e.Message}", inner: e);
        }
    }

    public static Task<T> GetAsync<T>(this HttpClient http, string url, CancellationToken ct) =>
        http.SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, url), ct);

    private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } when date > DateTimeOffset.UtcNow => date - DateTimeOffset.UtcNow,
            _ => null
        };
}
