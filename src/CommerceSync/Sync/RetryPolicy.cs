using CommerceSync.Adapters;

namespace CommerceSync.Sync;

public enum NextStep { Retry, RetryWithoutCounting, GiveUp }

public record RetryDecision(NextStep Step, TimeSpan Delay);

/// <summary>Decides what happens after a failed attempt. Pure, so every rule can be unit tested.</summary>
public class RetryPolicy(int maxAttempts, TimeSpan baseDelay, TimeSpan maxDelay, Func<double>? random = null)
{
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    /// <param name="attemptsLeft">Attempts still allowed after the one that just failed.</param>
    public RetryDecision Decide(FailureKind kind, int attemptsLeft, TimeSpan? retryAfter) => kind switch
    {
        FailureKind.Permanent => new RetryDecision(NextStep.GiveUp, TimeSpan.Zero),
        // Jitter on top, or every throttled message would come back in the same instant.
        FailureKind.Throttled => new RetryDecision(NextStep.RetryWithoutCounting, (retryAfter ?? baseDelay) + baseDelay * _random()),
        _ when attemptsLeft <= 0 => new RetryDecision(NextStep.GiveUp, TimeSpan.Zero),
        _ => new RetryDecision(NextStep.Retry, Max(retryAfter ?? TimeSpan.Zero, Backoff(maxAttempts - attemptsLeft)))
    };

    /// <summary>
    /// Doubles per counted failure up to the maximum, then picks a random point in the upper half.
    /// Throttled attempts and those before a replay are not counted, so they do not lengthen the wait.
    /// </summary>
    private TimeSpan Backoff(int failures)
    {
        var ceiling = Math.Min(baseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(failures, 1) - 1), maxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(ceiling * (0.5 + 0.5 * _random()));
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
