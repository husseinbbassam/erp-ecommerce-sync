namespace FakeErp;

/// <summary>What should go wrong. Sent to PUT /faults; a missing field means "off".</summary>
public record FaultSettings
{
    /// <summary>Added to every request.</summary>
    public int LatencyMs { get; init; }

    /// <summary>Share of requests (0 to 1) that fail with 503 before any work is done.</summary>
    public double ErrorRate { get; init; }

    /// <summary>Requests allowed per second; above it the ERP answers 429 with Retry-After. 0 means unlimited.</summary>
    public int RateLimitPerSecond { get; init; }

    /// <summary>The next N requests fail with 503 before any work is done.</summary>
    public int FailNext { get; init; }

    /// <summary>The next N order creations are saved, but the response never arrives.</summary>
    public int HangAfterCommitNext { get; init; }

    /// <summary>Many real ERPs ignore idempotency keys. Set this to behave like one of them.</summary>
    public bool IgnoreIdempotencyKeys { get; init; }
}

public class Faults
{
    private readonly Lock _lock = new();
    private readonly Random _random = new(42);
    private FaultSettings _settings = new();
    private int _failNext;
    private int _hangNext;
    private long _window;
    private int _requestsInWindow;

    public FaultSettings Settings
    {
        get { lock (_lock) return _settings with { FailNext = _failNext, HangAfterCommitNext = _hangNext }; }
        set
        {
            lock (_lock)
            {
                _settings = value;
                _failNext = value.FailNext;
                _hangNext = value.HangAfterCommitNext;
            }
        }
    }

    public bool ShouldFail()
    {
        lock (_lock)
        {
            if (_failNext > 0)
            {
                _failNext--;
                return true;
            }
            return _random.NextDouble() < _settings.ErrorRate;
        }
    }

    public bool ShouldHangAfterCommit()
    {
        lock (_lock)
        {
            if (_hangNext == 0) return false;
            _hangNext--;
            return true;
        }
    }

    public bool IsRateLimited()
    {
        lock (_lock)
        {
            if (_settings.RateLimitPerSecond == 0) return false;
            var window = Environment.TickCount64 / 1000;
            if (window != _window)
            {
                _window = window;
                _requestsInWindow = 0;
            }
            return ++_requestsInWindow > _settings.RateLimitPerSecond;
        }
    }
}
