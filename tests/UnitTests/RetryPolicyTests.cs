using CommerceSync.Adapters;
using CommerceSync.Sync;

namespace UnitTests;

public class RetryPolicyTests
{
    private static readonly TimeSpan Base = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Max = TimeSpan.FromSeconds(10);

    private static RetryPolicy Policy(double random) => new(Base, Max, () => random);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 8)]
    [InlineData(5, 10)]   // 16 s, capped
    [InlineData(500, 10)] // must not overflow
    public void Backoff_doubles_until_the_maximum(int attempt, double expectedSeconds)
    {
        var decision = Policy(random: 1).Decide(FailureKind.Transient, attempt, attemptsLeft: 1, retryAfter: null);

        Assert.Equal(NextStep.Retry, decision.Step);
        Assert.Equal(expectedSeconds, decision.Delay.TotalSeconds, precision: 3);
    }

    [Fact]
    public void Jitter_never_goes_below_half_of_the_backoff() =>
        Assert.Equal(4, Policy(random: 0).Decide(FailureKind.Transient, 4, 1, null).Delay.TotalSeconds, precision: 3);

    [Fact]
    public void Gives_up_when_no_attempts_are_left() =>
        Assert.Equal(NextStep.GiveUp, Policy(0).Decide(FailureKind.Transient, 8, attemptsLeft: 0, null).Step);

    [Fact]
    public void Gives_up_at_once_when_the_request_itself_is_wrong() =>
        Assert.Equal(NextStep.GiveUp, Policy(0).Decide(FailureKind.Permanent, 1, attemptsLeft: 7, null).Step);

    [Fact]
    public void Throttling_waits_as_told_and_does_not_use_up_an_attempt()
    {
        var decision = Policy(random: 0).Decide(FailureKind.Throttled, 8, attemptsLeft: 0, TimeSpan.FromSeconds(30));

        Assert.Equal(NextStep.RetryWithoutCounting, decision.Step);
        Assert.Equal(TimeSpan.FromSeconds(30), decision.Delay);
    }

    [Fact]
    public void Retry_after_wins_over_a_shorter_backoff() =>
        Assert.Equal(TimeSpan.FromSeconds(60), Policy(0).Decide(FailureKind.Transient, 1, 1, TimeSpan.FromSeconds(60)).Delay);
}
